using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;
using nMIDI.Model;
using System;
using System.IO;
using System.Linq;
using Xunit;

namespace nMIDI.Tests
{
    public class SysExTests
    {
        private static readonly byte[] GmReset = { 0x7E, 0x7F, 0x09, 0x01, 0xF7 };
        private static readonly byte[] GsReset = { 0x41, 0x10, 0x42, 0x12, 0x40, 0x00, 0x7F, 0x00, 0x41, 0xF7 };
        private static readonly byte[] Reverb = { 0x41, 0x10, 0x42, 0x12, 0x40, 0x01, 0x30, 0x04, 0x0B, 0xF7 };

        private static TrackChunk Chunk(params (long Delta, MidiEvent Event)[] events)
        {
            var chunk = new TrackChunk();
            foreach (var (delta, e) in events)
            {
                e.DeltaTime = delta;
                chunk.Events.Add(e);
            }
            return chunk;
        }

        /// <summary>Conductor with a GM reset at 0, a piano track with a GS message at beat 2 and an escape packet.</summary>
        private static Song LoadSample()
        {
            var conductor = Chunk(
                (0, new SetTempoEvent(500_000)),
                (0, new NormalSysExEvent(GmReset)));
            var piano = Chunk(
                (0, new SequenceTrackNameEvent("Piano")),
                (0, new NormalSysExEvent(GsReset)),
                (0, new NoteOnEvent((SevenBitNumber)60, (SevenBitNumber)90)),
                (480, new NoteOffEvent((SevenBitNumber)60, (SevenBitNumber)0)),
                (480, new NormalSysExEvent(Reverb)),
                (0, new EscapeSysExEvent(new byte[] { 0xF8 })));
            var file = new MidiFile(conductor, piano) { TimeDivision = new TicksPerQuarterNoteTimeDivision(480) };
            string path = Path.Combine(Path.GetTempPath(), $"nmidi-sysex-{Guid.NewGuid():N}.mid");
            try
            {
                file.Write(path);
                return Song.Load(path);
            }
            finally { File.Delete(path); }
        }

        [Fact]
        public void PlaybackHasTheSysExOfTheConductorAndTheTracksInTimeOrder()
        {
            var song = LoadSample();
            var cues = song.Playback.SysEx;

            Assert.Equal(3, cues.Length);
            Assert.Equal((0L, -1), (cues[0].Tick, cues[0].Track));
            Assert.Equal(GmReset, cues[0].Event.Data);
            Assert.Equal((0L, 0), (cues[1].Tick, cues[1].Track));
            Assert.Equal(GsReset, cues[1].Event.Data);
            Assert.Equal((960L, 0), (cues[2].Tick, cues[2].Track));
            Assert.Equal(1_000_000, cues[2].Time, 3);   // two beats at 120 BPM
        }

        [Fact]
        public void EscapePacketsAreKeptButNotPlayed()
        {
            var song = LoadSample();
            Assert.Contains(song.Tracks[0].Meta, m => m.Event is EscapeSysExEvent);
            Assert.DoesNotContain(song.Playback.SysEx, c => c.Event.Data!.Length == 1);
            Assert.False(Song.IsPlayableSysEx(new EscapeSysExEvent(new byte[] { 0xF8 })));
            Assert.False(Song.IsPlayableSysEx(new NormalSysExEvent(Array.Empty<byte>())));
        }

        [Fact]
        public void SysExSurvivesSavingAndLoading()
        {
            var song = LoadSample();
            string path = Path.Combine(Path.GetTempPath(), $"nmidi-sysex-{Guid.NewGuid():N}.mid");
            try
            {
                song.Save(path);
                var again = Song.Load(path);
                Assert.Equal(song.Playback.SysEx.Select(c => (c.Tick, c.Track, Convert.ToHexString(c.Event.Data!))),
                             again.Playback.SysEx.Select(c => (c.Tick, c.Track, Convert.ToHexString(c.Event.Data!))));
            }
            finally { File.Delete(path); }
        }

        [Fact]
        public void RecordedSysExInTrackMetaIsPlayedAfterRebuild()
        {
            var song = Song.CreateEmpty();
            Assert.Empty(song.Playback.SysEx);
            song.Tracks[0].Meta = new[] { new SongMeta(240, new NormalSysExEvent(Reverb)) };
            song.Rebuild();
            var cue = Assert.Single(song.Playback.SysEx);
            Assert.Equal((240L, 0), (cue.Tick, cue.Track));
            Assert.Equal(480, song.Playback.TicksPerQuarter);
        }
    }

    public class MidiClockTests
    {
        [Theory]
        [InlineData(0, 0)]
        [InlineData(1, 1)]        // just after the top: wait for the next sixteenth
        [InlineData(120, 1)]      // exactly one sixteenth at 480 PPQ
        [InlineData(121, 2)]
        [InlineData(1920, 16)]    // one 4/4 bar
        public void StartBeatIsTheNextSixteenth(double tick, int beat) => Assert.Equal(beat, ClockSync.StartBeat(tick, 480));

        [Fact]
        public void StartBeatIsCappedAtTheLargestPointer() => Assert.Equal(16383, ClockSync.StartBeat(480.0 * 100_000, 480));

        [Fact]
        public void TwentyFourPulsesMakeAQuarterNote()
        {
            Assert.Equal(480, ClockSync.PulseTick(24, 480));
            Assert.Equal(120, ClockSync.PulseTick(6, 480));   // one Song Position Pointer step
        }
    }
}
