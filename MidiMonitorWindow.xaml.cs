using Melanchall.DryWetMidi.Core;
using nMIDI.Controls.Skinning;
using System;
using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace nMIDI
{
    /// <summary>
    /// MIDI activity: every channel of the MIDI output (the song, the mixer, clicked keys and the thru of the input)
    /// with a note LED, a control LED, a live note map and the last control message, and the MIDI input as a row of
    /// LEDs, plus a line for each side with SysEx, clock tempo, transport and song position. The monitors take
    /// messages from any thread and draw them once per frame (the system lines a few times a second).
    /// </summary>
    public partial class MidiMonitorWindow : Window
    {
        private readonly MainWindow _main;
        private readonly SystemActivity _systemOut = new();
        private readonly SystemActivity _systemIn = new();
        private readonly DispatcherTimer _systemTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };

        public MidiMonitorWindow(MainWindow main)
        {
            _main = main;
            InitializeComponent();
            Owner = main;
            ApplyTheme();
            ThemeManager.Changed += ApplyTheme;
            _systemTimer.Tick += (_, _) => ShowSystemLines();
            _systemTimer.Start();
            ShowSystemLines();
            Closed += (_, _) =>
            {
                ThemeManager.Changed -= ApplyTheme;
                _systemTimer.Stop();
            };
            PreviewKeyDown += (s, e) => _main.OnPreviewKeyDown(s, e);
            UpdatePorts();
        }

        private static readonly (object SkinKey, string ThemeKey)[] ThemedSkin =
        {
            (DawSkinKeys.PanelBackground, "Bg1"),
            (DawSkinKeys.PanelRaised, "Bg2"),
            (DawSkinKeys.PanelBorder, "Line"),
            (DawSkinKeys.Text, "Text"),
            (DawSkinKeys.ScaleText, "TextDim"),
            (DawSkinKeys.Accent, "Accent"),
            (DawSkinKeys.LcdBackground, "LcdBg"),
            (DawSkinKeys.LcdText, "LcdText"),
        };

        private void ApplyTheme()
        {
            foreach (var (skinKey, themeKey) in ThemedSkin)
                if (Application.Current.TryFindResource(themeKey) is { } brush) Resources[skinKey] = brush;
        }

        /// <summary>Show the port names (called when ports change).</summary>
        public void UpdatePorts()
        {
            txtOutPorts.Text = string.Join(", ", _main.OpenOutputNames);
            txtInPort.Text = _main.InputName ?? "No MIDI input – choose one in the track bar";
        }

        /// <summary>A message went out (any thread).</summary>
        public void ShowOut(ChannelEvent e) => Feed(monitorOut, e);

        /// <summary>A message came in on the MIDI input (any thread).</summary>
        public void ShowIn(ChannelEvent e) => Feed(monitorIn, e);

        /// <summary>A SysEx, clock, transport or song position message went out (any thread).</summary>
        public void ShowSystemOut(MidiEvent e) => _systemOut.Add(e);

        /// <summary>A SysEx or system message came in on the MIDI input (any thread).</summary>
        public void ShowSystemIn(MidiEvent e) => _systemIn.Add(e);

        private void ShowSystemLines()
        {
            txtOutSystem.Text = "SYSTEM  " + _systemOut.Describe();
            txtInSystem.Text = "SYSTEM  " + _systemIn.Describe();
        }

        private static void Feed(nMIDI.Controls.MidiActivityMonitor monitor, ChannelEvent e)
        {
            int ch = e.Channel;
            switch (e)
            {
                case NoteOnEvent on when on.Velocity > 0: monitor.NoteOn(ch, on.NoteNumber, on.Velocity); break;
                case NoteOnEvent on: monitor.NoteOff(ch, on.NoteNumber); break;
                case NoteOffEvent off: monitor.NoteOff(ch, off.NoteNumber); break;
                case ControlChangeEvent cc when (int)cc.ControlNumber is 120 or 123: monitor.AllNotesOff(ch); break;
                case ControlChangeEvent cc: monitor.ControlChange(ch, cc.ControlNumber, cc.ControlValue); break;
                case PitchBendEvent pb: monitor.PitchBend(ch, pb.PitchValue - 8192); break;
                case ProgramChangeEvent pc: monitor.ProgramChange(ch, pc.ProgramNumber); break;
                case ChannelAftertouchEvent at: monitor.ChannelPressure(ch, at.AftertouchValue); break;
                case NoteAftertouchEvent poly: monitor.PolyPressure(ch, poly.NoteNumber, poly.AftertouchValue); break;
            }
        }

        private void OnOptionChanged(object sender, RoutedEventArgs e)
        {
            monitorOut.ShowNoteMap = tglNoteMap.IsChecked == true;
            monitorOut.ShowControlText = tglControl.IsChecked == true;
        }

        private void OnClear(object sender, RoutedEventArgs e)
        {
            monitorOut.Reset();
            monitorIn.Reset();
            _systemOut.Reset();
            _systemIn.Reset();
            ShowSystemLines();
        }
    }

    /// <summary>
    /// What the system messages of one side say: the last SysEx, the clock tempo, the transport state and the last
    /// song position. Fed from any thread, read by the UI.
    /// </summary>
    internal sealed class SystemActivity
    {
        private readonly object _gate = new();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private string? _lastSysEx;
        private int _sysExCount;
        private string _transport = "";
        private int? _songPosition;
        private double _lastPulse = -1, _pulseInterval;   // seconds
        private double _lastSensing = -1;
        private int _resets;

        public void Add(MidiEvent e)
        {
            double now = _clock.Elapsed.TotalSeconds;
            lock (_gate)
            {
                switch (e)
                {
                    case NormalSysExEvent s:
                        _sysExCount++;
                        _lastSysEx = Hex(s.Data);
                        break;
                    case SysExEvent:
                        _sysExCount++;
                        _lastSysEx = "(SysEx packet)";
                        break;
                    case TimingClockEvent:
                        if (_lastPulse >= 0)
                        {
                            double interval = now - _lastPulse;
                            // Smooth the jitter of the port; a gap (stopped clock) starts the average again.
                            _pulseInterval = _pulseInterval <= 0 || interval > 0.25 ? interval : _pulseInterval * 0.9 + interval * 0.1;
                        }
                        _lastPulse = now;
                        break;
                    case StartEvent: _transport = "Start"; break;
                    case ContinueEvent: _transport = "Continue"; break;
                    case StopEvent: _transport = "Stop"; break;
                    case SongPositionPointerEvent spp: _songPosition = spp.PointerValue; break;
                    case ActiveSensingEvent: _lastSensing = now; break;
                    case ResetEvent: _resets++; break;
                }
            }
        }

        public void Reset()
        {
            lock (_gate)
            {
                _lastSysEx = null;
                _sysExCount = 0;
                _transport = "";
                _songPosition = null;
                _lastPulse = -1;
                _pulseInterval = 0;
                _lastSensing = -1;
                _resets = 0;
            }
        }

        public string Describe()
        {
            double now = _clock.Elapsed.TotalSeconds;
            var parts = new System.Collections.Generic.List<string>();
            lock (_gate)
            {
                bool clockOn = _lastPulse >= 0 && now - _lastPulse < 0.5 && _pulseInterval > 0;
                parts.Add(clockOn ? $"Clock {60.0 / (_pulseInterval * 24):0.0} BPM" : "Clock –");
                if (_transport.Length > 0) parts.Add(_transport);
                if (_songPosition is int beat) parts.Add($"Position {beat / 16 + 1}.{beat / 4 % 4 + 1}.{beat % 4 + 1}");
                if (_lastSensing >= 0 && now - _lastSensing < 1) parts.Add("Active sensing");
                if (_resets > 0) parts.Add($"Reset ×{_resets}");
                parts.Add(_sysExCount > 0 ? $"SysEx ×{_sysExCount}: {_lastSysEx}" : "SysEx –");
            }
            return string.Join("  ·  ", parts);
        }

        /// <summary>F0 + data in hex, cut after 24 bytes.</summary>
        internal static string Hex(byte[]? data)
        {
            data ??= Array.Empty<byte>();
            var sb = new StringBuilder("F0");
            int shown = Math.Min(data.Length, 24);
            for (int i = 0; i < shown; i++) sb.Append(' ').Append(data[i].ToString("X2"));
            if (data.Length > shown) sb.Append(" …");
            sb.Append($" ({data.Length + 1} bytes)");
            return sb.ToString();
        }
    }
}
