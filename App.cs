// DualEcho window: view-models bound to Ui.xaml, the per-frame visuals, tray icon and settings.
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace DualEcho
{
    class Notifier : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;
        protected void Raise(string name)
        {
            PropertyChangedEventHandler h = PropertyChanged;
            if (h != null) h(this, new PropertyChangedEventArgs(name));
        }
    }

    class RelayCommand : ICommand
    {
        readonly Action action;
        public RelayCommand(Action action) { this.action = action; }
        public event EventHandler CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object p) { return true; }
        public void Execute(object p) { action(); }
    }

    class SourceVM
    {
        public string Id;
        public string Name { get; set; }
        public override string ToString() { return Name; }
    }

    class SpeakerVM : Notifier
    {
        readonly Controller owner;
        public DeviceInfo Device;
        public Output Live;
        public double Smoothed;
        public bool IsEcho;

        public string Name { get; private set; }
        public string Model { get; private set; }
        public string Kind { get; private set; }
        public ICommand NudgeUp { get; private set; }
        public ICommand NudgeDown { get; private set; }

        public SpeakerVM(Controller owner, DeviceInfo device)
        {
            this.owner = owner;
            Device = device;
            string n = device.Name;
            // "Speakers (Echo Dot-ABC)" -> "Echo Dot-ABC"; "Headset - Game (Virtual Device)" -> "Headset - Game"
            int open = n.IndexOf('(');
            if (open > 0 && n.EndsWith(")"))
            {
                string before = n.Substring(0, open).Trim();
                bool generic = before == "Speakers" || before == "Headphones" || before == "Headset" || before == "Headset Earphone";
                n = generic ? n.Substring(open + 1, n.Length - open - 2) : before;
            }
            Name = n;
            string lower = device.Name.ToLowerInvariant();
            IsEcho = lower.Contains("echo");
            if (lower.Contains("echo") && lower.Contains("max")) { Kind = "max"; Model = "ECHO DOT MAX  ·  GRAPHITE"; }
            else if (lower.Contains("echo")) { Kind = "dot"; Model = "ECHO DOT 5TH GEN  ·  GRAPHITE"; }
            else { Kind = "generic"; Model = "SPEAKER"; }
            NudgeUp = new RelayCommand(delegate { Delay = Math.Round(Delay) + 5; });
            NudgeDown = new RelayCommand(delegate { Delay = Math.Round(Delay) - 5; });
        }

        // Developer aid for pictures of the window: "Echo Dot-ABC" is shown as "Echo Dot" (the ending is part
        // of that one speaker's serial number).
        public void HideSerial()
        {
            int dash = Name.LastIndexOf('-');
            if (IsEcho && dash > 0) { Name = Name.Substring(0, dash); Raise("Name"); }
        }

        bool enabled;
        public bool Enabled
        {
            get { return enabled; }
            set { if (enabled == value) return; enabled = value; Raise("Enabled"); owner.OnEnabledChanged(); }
        }
        public void SetEnabledQuiet(bool value) { enabled = value; }

        double delay;
        public double Delay
        {
            get { return delay; }
            set
            {
                // Auto-sync sets this to a hundredth of a millisecond; by hand it moves in whole ones.
                value = Math.Round(Math.Max(0, Math.Min(1000, value)) * 100) / 100;
                if (delay == value) return;
                delay = value;
                Output o = Live;
                if (o != null) o.DelayMs = delay;
                Raise("Delay"); Raise("DelayText");
            }
        }
        public string DelayText { get { return delay.ToString("0.#", CultureInfo.InvariantCulture) + " ms"; } }

        // How long this speaker takes to play what it is sent (its Bluetooth lag), once Auto-sync has measured it.
        double lag;
        public double Lag { get { return lag; } set { lag = value; Raise("LagText"); } }
        public string LagText { get { return lag > 0 ? Name + " takes " + (int)Math.Round(lag) + " ms to play what it is sent" : ""; } }

        // Volume is the speaker's own volume, not a software gain, so it matches the buttons on the Echo.
        public DeviceVolume Hardware;
        double volume = 100;
        public double Volume
        {
            get { return volume; }
            set
            {
                value = Math.Round(Math.Max(0, Math.Min(100, value)));
                if (volume == value) return;
                volume = value;
                if (Hardware != null) { Hardware.Set(volume); LastPush = DateTime.UtcNow; }
                Raise("Volume"); Raise("VolumeText");
                owner.OnVolumeMoved(this);
            }
        }
        public void SetVolumeQuiet(double value, bool push)
        {
            value = Math.Round(Math.Max(0, Math.Min(100, value)));
            if (volume == value) return;
            volume = value;
            if (push && Hardware != null) { Hardware.Set(volume); LastPush = DateTime.UtcNow; }
            Raise("Volume"); Raise("VolumeText");
        }
        public DateTime LastPush = DateTime.MinValue;   // when the app last set this speaker's volume
        public DeviceMeter Meter;

        // 0 = full stereo, 1 = left channel only, 2 = right channel only
        int channel;
        public int Channel
        {
            get { return channel; }
            set
            {
                if (channel == value) return;
                channel = value;
                Output o = Live;
                if (o != null) o.Channel = value;
                Raise("Channel"); Raise("IsLeft"); Raise("IsBoth"); Raise("IsRight");
                owner.OnChannelChanged();
            }
        }
        public bool IsLeft { get { return channel == 1; } set { if (value) Channel = 1; } }
        public bool IsBoth { get { return channel == 0; } set { if (value) Channel = 0; } }
        public bool IsRight { get { return channel == 2; } set { if (value) Channel = 2; } }

        public ImageSource Photo { get; set; }
        public bool HasPhoto { get { return Photo != null; } }
        public string VolumeText { get { return (int)volume + "%"; } }

        string status = "Off";
        public string Status { get { return status; } set { if (status != value) { status = value; Raise("Status"); } } }

        Color ringColor = Color.FromRgb(0x5A, 0x61, 0x6B);
        public Color RingColor { get { return ringColor; } set { if (ringColor != value) { ringColor = value; Raise("RingColor"); } } }

        double ringOpacity = 0.5;
        public double RingOpacity { get { return ringOpacity; } set { if (Math.Abs(ringOpacity - value) > 0.004) { ringOpacity = value; Raise("RingOpacity"); } } }

        double pulse = 1;
        public double Pulse { get { return pulse; } set { if (Math.Abs(pulse - value) > 0.0004) { pulse = value; Raise("Pulse"); } } }
    }

    class MainVM : Notifier
    {
        readonly Controller owner;
        public MainVM(Controller owner)
        {
            this.owner = owner;
            Cards = new ObservableCollection<SpeakerVM>();
            Others = new ObservableCollection<SpeakerVM>();
            Sources = new ObservableCollection<SourceVM>();
        }

        public ObservableCollection<SpeakerVM> Cards { get; private set; }
        public ObservableCollection<SpeakerVM> Others { get; private set; }
        public ObservableCollection<SourceVM> Sources { get; private set; }

        SourceVM selectedSource;
        public SourceVM SelectedSource
        {
            get { return selectedSource; }
            set { if (selectedSource == value) return; selectedSource = value; Raise("SelectedSource"); owner.OnSourceChanged(); }
        }
        public void SetSourceQuiet(SourceVM s) { selectedSource = s; Raise("SelectedSource"); }

        // True while the window is on screen: animations that never end only run then.
        bool shown;
        public bool Shown { get { return shown; } set { if (shown != value) { shown = value; Raise("Shown"); } } }

        bool isRunning;
        public bool IsRunning
        {
            get { return isRunning; }
            set
            {
                if (isRunning == value) return;
                isRunning = value ? owner.StartEngine() : owner.StopEngine();
                Raise("IsRunning");
            }
        }
        public void SetRunningQuiet(bool value) { isRunning = value; Raise("IsRunning"); }

        // ---- tray menu
        ICommand open, exit;
        public ICommand Open { get { if (open == null) open = new RelayCommand(delegate { owner.OpenWindow(); }); return open; } }
        public ICommand Exit { get { if (exit == null) exit = new RelayCommand(delegate { owner.Exit(); }); return exit; } }
        public double MasterVolume
        {
            get { return owner.MasterVolume; }
            set { owner.MasterVolume = value; Raise("MasterVolume"); Raise("MasterVolumeText"); }
        }
        public string MasterVolumeText { get { return (int)owner.MasterVolume + "%"; } }

        bool syncAssist;
        public bool SyncAssist
        {
            get { return syncAssist; }
            set { if (syncAssist == value) return; syncAssist = value; Raise("SyncAssist"); owner.OnSyncAssistChanged(); }
        }

        public bool StereoPair
        {
            get { return owner.IsStereoPair(); }
            set { owner.SetStereoPair(value); Raise("StereoPair"); }
        }
        public void RaiseStereo() { Raise("StereoPair"); }

        bool linkVolumes;
        public bool LinkVolumes
        {
            get { return linkVolumes; }
            set { if (linkVolumes == value) return; linkVolumes = value; Raise("LinkVolumes"); owner.OnLinkChanged(); }
        }
        public void SetLinkQuiet(bool value) { linkVolumes = value; Raise("LinkVolumes"); }

        ICommand autoSync;
        public ICommand AutoSync
        {
            get { if (autoSync == null) autoSync = new RelayCommand(delegate { owner.AutoSync(); }); return autoSync; }
        }

        // ---- lip-sync panel
        string lipValue = "—", lipDetail = "Press Auto-sync once and the app measures how far the sound trails the picture.";
        public string LipValue { get { return lipValue; } set { if (lipValue != value) { lipValue = value; Raise("LipValue"); } } }
        public string LipDetail { get { return lipDetail; } set { if (lipDetail != value) { lipDetail = value; Raise("LipDetail"); } } }
        string lipVlc = "", lipMpc = "", lipMpv = "";
        public string LipVlc { get { return lipVlc; } set { if (lipVlc != value) { lipVlc = value; Raise("LipVlc"); } } }
        public string LipMpc { get { return lipMpc; } set { if (lipMpc != value) { lipMpc = value; Raise("LipMpc"); } } }
        public string LipMpv { get { return lipMpv; } set { if (lipMpv != value) { lipMpv = value; Raise("LipMpv"); } } }

        // ---- settings menu
        bool muteOutput = true, volumeKeys = true, autoResync = true, autoPlay = true, steadyLip = true, startWithWindows;
        public bool SteadyLip
        {
            get { return steadyLip; }
            set { if (steadyLip == value) return; steadyLip = value; Raise("SteadyLip"); owner.OnSteadyChanged(); }
        }
        public bool MuteOutput
        {
            get { return muteOutput; }
            set { if (muteOutput == value) return; muteOutput = value; Raise("MuteOutput"); owner.OnOptionChanged(); }
        }
        public bool VolumeKeys
        {
            get { return volumeKeys; }
            set { if (volumeKeys == value) return; volumeKeys = value; Raise("VolumeKeys"); owner.OnOptionChanged(); }
        }
        public bool AutoResync
        {
            get { return autoResync; }
            set { if (autoResync == value) return; autoResync = value; Raise("AutoResync"); owner.OnOptionChanged(); }
        }
        public bool AutoPlay
        {
            get { return autoPlay; }
            set { if (autoPlay == value) return; autoPlay = value; Raise("AutoPlay"); owner.OnOptionChanged(); }
        }
        public bool StartWithWindows
        {
            get { return startWithWindows; }
            set { if (startWithWindows == value) return; startWithWindows = owner.SetStartWithWindows(value); Raise("StartWithWindows"); }
        }
        public void SetOptionQuiet(string name, bool value)
        {
            if (name == "mute") muteOutput = value;
            else if (name == "keys") volumeKeys = value;
            else if (name == "resync") autoResync = value;
            else if (name == "autoplay") autoPlay = value;
            else if (name == "steady") steadyLip = value;
            else if (name == "startup") startWithWindows = value;
        }

        string statusText = "Ready";
        public string StatusText { get { return statusText; } set { if (statusText != value) { statusText = value; Raise("StatusText"); } } }
        string subText = "";
        public string SubText { get { return subText; } set { if (subText != value) { subText = value; Raise("SubText"); } } }
    }

    class SavedOutput
    {
        public bool Enabled;
        public double Delay;
        public int Volume;
        public int Channel;
    }

    class Controller
    {
        const int Bars = 30;          // per side of the power button
        const int FftSize = 2048;

        static readonly Color Cyan = Color.FromRgb(0x35, 0xD6, 0xFF);
        static readonly Color Soft = Color.FromRgb(0x8F, 0xA3, 0xC8);
        static readonly Color Amber = Color.FromRgb(0xFF, 0xB0, 0x20);
        static readonly Color Violet = Color.FromRgb(0x8E, 0x7B, 0xFF);
        static readonly Color Grey = Color.FromRgb(0x5A, 0x61, 0x6B);

        readonly Window win;
        readonly MainVM vm;
        readonly List<SpeakerVM> all = new List<SpeakerVM>();
        readonly Dictionary<string, SavedOutput> saved = new Dictionary<string, SavedOutput>();
        readonly Rectangle[] barsL = new Rectangle[Bars];
        readonly Rectangle[] barsR = new Rectangle[Bars];
        readonly double[] bandValue = new double[Bars];
        readonly double[] re = new double[FftSize];
        readonly double[] im = new double[FftSize];
        readonly double[] window = new double[FftSize];
        readonly DateTime started = DateTime.UtcNow;
        string savedSource = "";
        bool hasSettings, loading, exiting, toldAboutTray, busy, busyManual;
        string notice = "";
        DateTime noticeUntil = DateTime.MinValue;
        Engine engine;
        System.Windows.Forms.NotifyIcon tray;

        // "mute my normal output": devices this app muted and must un-mute again
        readonly List<string> mutedByUs = new List<string>();
        readonly Dictionary<string, DateTime> dontMute = new Dictionary<string, DateTime>();
        string trialId;
        DateTime trialAt, engineStarted;
        double lipMs, lastLag;

        // The pair of speakers that was last lined up, and which start of their streams that was for:
        // a Bluetooth speaker's lag is different every time its stream starts, so each start needs a new line-up.
        string linedA, linedB;
        int linedGenA = -1, linedGenB = -1, lineUpTries;
        DateTime lineUpAt = DateTime.MinValue, linedAt = DateTime.MinValue, topUpAt = DateTime.MinValue;
        bool linedOk;                   // the pair was really measured (not just given up on)
        double soundSince;              // seconds of actual sound since the last line-up

        // Two speakers' own clocks never run at exactly the same speed, so a lined-up pair drifts apart at a
        // slow, steady rate (about 4 ms an hour for the two Echos this was built with). The rate is learned
        // whenever the same pair is measured twice without restarting, and cancelled out from then on.
        string driftA, driftB;          // the pair the rates belong to
        double driftPpm;                // how fast the second speaker falls behind the first, in millionths
        double creepPpm;                // how fast the pair as a whole falls behind the picture, in millionths
        double driftDue;                // correction owed but too small to apply yet, ms
        long driftClock;
        double linedOwnA, linedOwnB;    // each speaker's own lag when the pair was last lined up

        // Lip-sync. A Bluetooth speaker's lag is a little different every time it starts, so the figure a video
        // player would have to be given keeps changing. To hold it still, both speakers are padded out to a
        // round figure that stays the same from one day to the next.
        double padMs;                   // that padding: an extra wait on every speaker alike
        double trueLipMs;               // how far the pair trails the picture with no padding (0 = not measured yet)
        string lipNote;                 // set when the figure being held has just had to change

        // What the microphone and the capture add to a measured lag: taken off before it is shown as lip-sync.
        const double MeasuringMs = 15;
        const double MicMs = 5;       // the microphone's own share of that
        IntPtr hook = IntPtr.Zero;
        HookProc hookProc;

        delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, uint thread);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool UnhookWindowsHookEx(IntPtr hook);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        static extern IntPtr GetModuleHandle(string name);

        static string SettingsPath
        {
            get { return System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "DualEcho.settings.txt"); }
        }

        public Controller(Window win, bool withTray)
        {
            this.win = win;
            vm = new MainVM(this);
            for (int i = 0; i < FftSize; i++) window[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (FftSize - 1));

            LoadSettings();
            LoadDevices();
            UpdateLip();
            win.DataContext = vm;

            ((UIElement)win.FindName("TitleBar")).MouseLeftButtonDown += delegate { try { win.DragMove(); } catch { } };
            ((Button)win.FindName("BtnMin")).Click += delegate { win.WindowState = WindowState.Minimized; };
            ((Button)win.FindName("BtnClose")).Click += delegate { CloseOrHide(); };
            ((Button)win.FindName("BtnRefresh")).Click += delegate
            {
                bool was = engine != null;
                StopEngine();
                Remember();
                LoadDevices();
                if (was) vm.SetRunningQuiet(StartEngine()); else vm.SetRunningQuiet(false);
            };

            BuildSpectrum((Canvas)win.FindName("Spectrum"));
            // The moving parts are drawn 60 times a second at most (a fast monitor would otherwise ask for three
            // times that), and not at all while the window is out of sight: then a slow timer keeps the status
            // text and volumes fresh for the tray menu.
            // (Driven by an animation clock rather than by "every frame the monitor shows", so that these and
            // the animations in the XAML all move on the same 60 ticks a second.)
            beat = new System.Windows.Media.Animation.ParallelTimeline();
            beat.Duration = new Duration(TimeSpan.FromSeconds(1));
            beat.RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever;
            frameTick = delegate
            {
                perfTicks++;
                if (!drawing) return;
                long ticks = Stopwatch.GetTimestamp();
                if (ticks - lastFrame < Stopwatch.Frequency / 70) return;
                lastFrame = ticks;
                Frame();
            };
            glows = new TranslateTransform[3];
            string[] glowNames = { "blobA", "blobB", "blobC" };
            for (int i = 0; i < 3; i++) glows[i] = (TranslateTransform)((UIElement)win.FindName(glowNames[i])).RenderTransform;
            idle = new DispatcherTimer();
            idle.Interval = TimeSpan.FromMilliseconds(250);
            idle.Tick += delegate { long t0 = Stopwatch.GetTimestamp(); Frame(); perfIdle += Stopwatch.GetTimestamp() - t0; perfIdleCalls++; };
            idle.Start();
            win.IsVisibleChanged += delegate { WatchWindow(); };
            win.StateChanged += delegate { WatchWindow(); };
            WatchWindow();
            WatchPerf();

            win.Closing += delegate { Shutdown(); };
            if (withTray)
            {
                BuildTray();
                InstallVolumeKeys();
                DispatcherTimer follow = new DispatcherTimer();
                follow.Interval = TimeSpan.FromMilliseconds(300);
                follow.Tick += delegate { long t0 = Stopwatch.GetTimestamp(); FollowTick(); perfFollow += Stopwatch.GetTimestamp() - t0; perfFollowCalls++; };
                follow.Start();
            }
        }

        // Developer aid: where the window's own thread spends its time (written out on exit when DUALECHO_PERF names a file).
        long perfFollow, perfIdle;
        int perfFollowCalls, perfIdleCalls;

        int perfOps, perfHookCalls;
        readonly Dictionary<int, int> perfMessages = new Dictionary<int, int>();

        void WatchPerf()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DUALECHO_PERF"))) return;
            win.Dispatcher.Hooks.OperationCompleted += delegate { perfOps++; };
            ComponentDispatcher.ThreadFilterMessage += delegate(ref MSG msg, ref bool handled)
            {
                int n;
                perfMessages.TryGetValue(msg.message, out n);
                perfMessages[msg.message] = n + 1;
            };
        }

        void WritePerf()
        {
            string path = Environment.GetEnvironmentVariable("DUALECHO_PERF");
            if (string.IsNullOrEmpty(path)) return;
            try
            {
                double ms = 1000.0 / Stopwatch.Frequency, ran = (DateTime.UtcNow - started).TotalSeconds;
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("ran " + ran.ToString("0.0") + " s; follow " + perfFollowCalls + " calls, " + (perfFollow * ms).ToString("0") + " ms; idle frames " +
                    perfIdleCalls + " calls, " + (perfIdle * ms).ToString("0") + " ms; dispatcher operations " + perfOps + "; key hook calls " + perfHookCalls + "; animation ticks " + perfTicks);
                List<KeyValuePair<int, int>> list = new List<KeyValuePair<int, int>>(perfMessages);
                list.Sort(delegate(KeyValuePair<int, int> x, KeyValuePair<int, int> y) { return y.Value.CompareTo(x.Value); });
                foreach (KeyValuePair<int, int> kv in list) sb.AppendLine("message 0x" + kv.Key.ToString("X4") + ": " + kv.Value);
                File.WriteAllText(path, sb.ToString());
            }
            catch { }
        }

        System.Windows.Media.Animation.ParallelTimeline beat;
        System.Windows.Media.Animation.Clock frameClock;
        EventHandler frameTick;
        int perfTicks;
        TranslateTransform[] glows;                                 // the drifting colour glows behind everything
        readonly Stopwatch driftShown = new Stopwatch();            // how long they have drifted on screen so far
        double lastGlow = -1;

        // The glows wander out for 14 s and back for 14 s. Moved in small steps eight times a second: they are so
        // soft and slow (under 20 pixels a second) that the steps cannot be seen, while moving them every frame
        // would have the whole window redrawn every frame - measured at half of everything the window costs.
        static readonly double[] GlowReach = { 220, 90, -260, -70, 160, -120 };

        void DriftGlows()
        {
            double t = driftShown.Elapsed.TotalSeconds;
            if (lastGlow >= 0 && t - lastGlow < 0.125) return;
            lastGlow = t;
            double f = (t % 28) / 14;
            if (f > 1) f = 2 - f;
            for (int i = 0; i < glows.Length; i++)
            {
                glows[i].X = GlowReach[2 * i] * f;
                glows[i].Y = GlowReach[2 * i + 1] * f;
            }
        }
        DispatcherTimer idle;
        bool drawing;                   // the window is on screen, so its animations are worth drawing
        long lastFrame;
        double lastVolumeLook;

        void WatchWindow()
        {
            bool show = win.IsVisible && win.WindowState != WindowState.Minimized;
            if (show == drawing) return;
            drawing = show;
            vm.Shown = show;            // the power button's rings follow this
            if (show)
            {
                driftShown.Start();
                // The clock exists only while the window can be seen: an animation that is merely paused was
                // measured to keep the animation system ticking some sixty times a second (about a tenth of a
                // processor core) while the window is hidden, so this one is taken away altogether instead.
                frameClock = beat.CreateClock();
                frameClock.CurrentTimeInvalidated += frameTick;
                idle.Stop();
            }
            else
            {
                driftShown.Stop();
                if (frameClock != null)
                {
                    frameClock.CurrentTimeInvalidated -= frameTick;
                    frameClock.Controller.Remove();
                    frameClock = null;
                }
                idle.Start();
            }
        }

        // Developer aid: what the app is doing right now, in words.
        public string Report()
        {
            StringBuilder sb = new StringBuilder();
            Engine e = engine;
            if (e == null) return "engine not running";
            SpeakerVM src = Find(e.ActiveSourceId);
            sb.AppendLine("source: " + (src == null ? "?" : src.Name) + ", " + e.CaptureStatus + ", last signal " + e.SecondsSinceSignal().ToString("0.00") + " s ago");
            foreach (SpeakerVM s in vm.Cards)
                sb.AppendLine("card " + s.Name + ": " + s.Status + ", level " + (s.Live == null ? 0 : s.Live.Level).ToString("0.000") + ", volume " + s.Volume);
            foreach (SpeakerVM s in all)
                if (!s.Enabled && (s.Hardware.GetMute() || s.Meter.Peak() > 0.001f))
                    sb.AppendLine("other " + s.Name + ": muted " + s.Hardware.GetMute() + ", by us " + mutedByUs.Contains(s.Device.Id) + ", meter " + s.Meter.Peak().ToString("0.000"));
            sb.Append(trace.ToString());
            return sb.ToString();
        }

        public bool AutoPlay { get { return vm.AutoPlay; } }
        public void Play() { vm.IsRunning = true; }

        // ------------------------------------------------------------ follow the sound, mute the rest

        readonly StringBuilder trace = new StringBuilder();
        void Trace(string s) { if (trace.Length < 4000) trace.AppendLine((DateTime.UtcNow - started).TotalSeconds.ToString("0.0") + " " + s); }
        string NameOf(string id) { SpeakerVM s = id == null ? null : Find(id); return s == null ? "(none)" : s.Device.Name; }

        SpeakerVM Find(string id)
        {
            foreach (SpeakerVM s in all) if (s.Device.Id == id) return s;
            return null;
        }

        void UnmuteAll()
        {
            if (trialId != null) { SpeakerVM t = Find(trialId); if (t != null) t.Hardware.SetMute(false); trialId = null; }
            foreach (string id in mutedByUs) { SpeakerVM s = Find(id); if (s != null) s.Hardware.SetMute(false); }
            mutedByUs.Clear();
        }

        void FollowTick()
        {
            Engine e = engine;
            if (e == null) return;
            DateTime now = DateTime.UtcNow;
            double quiet = e.SecondsSinceSignal();

            if (busy) return;

            // A Bluetooth speaker's lag is different every time its stream starts, so whenever the pair has
            // started (or come back) since it was last lined up, it is lined up again.
            SpeakerVM pa, pb;
            if (PickPair(out pa, out pb))
            {
                Output oa = pa.Live, ob = pb.Live;
                bool lined = pa.Device.Id == linedA && pb.Device.Id == linedB && oa.Generation == linedGenA && ob.Generation == linedGenB;
                if (!lined)
                {
                    if (vm.AutoResync && now >= lineUpAt && oa.ReadyMs > 1500 && ob.ReadyMs > 1500) { StartSync(false); return; }
                }
                else
                {
                    DriftStep(pa, pb, quiet < 0.5);
                    // Top-up: after a good stretch of playing, the first pause is used to check the line-up again
                    // (and to learn how fast this pair drifts). Never while sound is playing, never when idle,
                    // and less often once the drift is known.
                    bool known = driftPpm != 0 && pa.Device.Id == driftA && pb.Device.Id == driftB;
                    if (vm.AutoResync && linedOk && now >= topUpAt && (now - linedAt).TotalMinutes >= (known ? 20 : 10) &&
                        soundSince >= 120 && quiet >= 5 && quiet < 15) { StartSync(false, true); return; }
                }
            }

            // Nothing is arriving from the device we listen to: look for the one that is actually playing
            // (an app can be sending its sound somewhere other than the Windows default).
            SpeakerVM listening = Find(e.ActiveSourceId);
            bool sourceIdle = listening == null || listening.Meter == null || listening.Meter.Peak() < 0.003f;
            if (e.SourceId == null && quiet > 1.5 && sourceIdle)
            {
                string cur = e.ActiveSourceId, def = null, pick = null;
                try { IMMDeviceEnumerator en = Devices.NewEnumerator(); def = Devices.DefaultRenderId(en); Native.Release(en); } catch { }
                foreach (SpeakerVM s in all)
                {
                    string id = s.Device.Id;
                    if (s.Enabled || id == cur || id == trialId || mutedByUs.Contains(id) || s.Meter == null) continue;
                    if (s.Meter.Peak() < 0.003f) continue;
                    if (id == def) { pick = id; break; }
                    bool isVirtual = s.Device.Name.IndexOf("virtual", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (pick == null || isVirtual) pick = id;
                }
                if (pick != null) { Trace("switch source: cur=" + NameOf(cur) + " quiet=" + quiet.ToString("0.0") + " pick=" + NameOf(pick)); e.AutoSourceId = pick == def ? null : pick; }
            }

            if (!vm.MuteOutput) { if (mutedByUs.Count > 0 || trialId != null) { UnmuteAll(); SaveSettings(); } return; }

            // Muting is done on trial: if the sound we capture dies when a device is muted, that device
            // was feeding us, so it is un-muted and left alone.
            if (trialId != null)
            {
                if ((now - trialAt).TotalSeconds < 0.8) return;
                SpeakerVM t = Find(trialId);
                Trace("trial " + NameOf(trialId) + " quiet=" + quiet.ToString("0.00"));
                if (quiet < 0.4) { mutedByUs.Add(trialId); SaveSettings(); }
                else { if (t != null) t.Hardware.SetMute(false); dontMute[trialId] = DateTime.MaxValue; }
                trialId = null;
                return;
            }
            if (quiet > 0.3) return;
            foreach (SpeakerVM s in all)
            {
                string id = s.Device.Id;
                if (s.Enabled || id == e.ActiveSourceId || mutedByUs.Contains(id) || s.Meter == null || !s.Hardware.Ok) continue;
                DateTime until;
                if (dontMute.TryGetValue(id, out until) && now < until) continue;
                if (s.Meter.Peak() < 0.003f || s.Hardware.GetMute()) continue;
                s.Hardware.SetMute(true);
                trialId = id;
                trialAt = now;
                break;
            }
        }

        // ------------------------------------------------------------ volume keys

        void InstallVolumeKeys()
        {
            hookProc = KeyHook;
            hook = SetWindowsHookEx(13, hookProc, GetModuleHandle(null), 0);
        }

        // While playing, the keyboard's volume keys drive the speakers instead of the (muted) PC output.
        IntPtr KeyHook(int code, IntPtr wParam, IntPtr lParam)
        {
            perfHookCalls++;
            if (code >= 0 && engine != null && vm.VolumeKeys)
            {
                int vk = System.Runtime.InteropServices.Marshal.ReadInt32(lParam);
                if (vk == 0xAF || vk == 0xAE || vk == 0xAD)
                {
                    int msg = wParam.ToInt32();
                    if (msg == 0x100 || msg == 0x104)
                    {
                        if (vk == 0xAD)
                        {
                            bool mute = false;
                            foreach (SpeakerVM s in vm.Cards) if (s.Enabled && !s.Hardware.GetMute()) mute = true;
                            foreach (SpeakerVM s in vm.Cards) if (s.Enabled) s.Hardware.SetMute(mute);
                            Notice(mute ? "Speakers muted" : "Speakers un-muted", 3);
                        }
                        else
                        {
                            double step = vk == 0xAF ? 4 : -4;
                            if (vm.LinkVolumes && vm.Cards.Count > 0)
                            {
                                SpeakerVM first = null;
                                foreach (SpeakerVM s in vm.Cards) if (s.Enabled) { first = s; break; }
                                if (first != null) first.Volume = first.Volume + step;
                            }
                            else foreach (SpeakerVM s in vm.Cards) if (s.Enabled) s.SetVolumeQuiet(s.Volume + step, true);
                        }
                    }
                    return (IntPtr)1;
                }
            }
            return CallNextHookEx(hook, code, wParam, lParam);
        }

        // ------------------------------------------------------------ options

        public void OnOptionChanged()
        {
            if (loading) return;
            if (!vm.MuteOutput) UnmuteAll();
            SaveSettings();
        }

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        static bool ReadStartWithWindows()
        {
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey))
                    return k != null && k.GetValue("DualEcho") != null;
            }
            catch { return false; }
        }

        public bool SetStartWithWindows(bool on)
        {
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (on) k.SetValue("DualEcho", "\"" + Assembly.GetExecutingAssembly().Location + "\" --autostart");
                    else k.DeleteValue("DualEcho", false);
                }
                return on;
            }
            catch { Notice("Windows wouldn't let me change the start-up list.", 6); return !on; }
        }

        // ------------------------------------------------------------ devices and settings

        void LoadDevices()
        {
            loading = true;
            string defaultId;
            List<DeviceInfo> devices = Devices.ListRender(out defaultId);

            vm.Sources.Clear();
            SourceVM def = new SourceVM();
            def.Id = null;
            def.Name = "Automatic (follows the sound)";
            vm.Sources.Add(def);
            SourceVM pick = def;
            all.Clear();
            vm.Others.Clear();
            foreach (DeviceInfo d in devices)
            {
                SpeakerVM s = new SpeakerVM(this, d);
                SourceVM src = new SourceVM();
                src.Id = d.Id;
                src.Name = s.Name;
                vm.Sources.Add(src);
                if (d.Id == savedSource) pick = src;

                SavedOutput so;
                if (saved.TryGetValue(d.Id, out so))
                {
                    s.SetEnabledQuiet(so.Enabled);
                    s.Delay = so.Delay;
                    s.Channel = so.Channel;
                }
                else s.SetEnabledQuiet(!hasSettings && s.IsEcho);
                s.Hardware = new DeviceVolume(d.Id);
                s.Meter = new DeviceMeter(d.Id);
                if (s.Hardware.Ok) { double v = s.Hardware.Get(); if (v >= 0) s.SetVolumeQuiet(v, false); }
                // Left muted by a previous run that didn't exit cleanly
                if (staleMuted.Contains(d.Id)) s.Hardware.SetMute(false);
                if (s.Kind == "max") s.Photo = LoadPhoto("echo-dot-max");
                else if (s.Kind == "dot") s.Photo = LoadPhoto("echo-dot");
                all.Add(s);
                if (!s.IsEcho) vm.Others.Add(s);
            }
            staleMuted.Clear();
            vm.SetOptionQuiet("startup", ReadStartWithWindows());
            vm.SetSourceQuiet(pick);
            vm.Cards.Clear();
            SyncCards();
            loading = false;
        }

        readonly List<string> staleMuted = new List<string>();

        // Echo speakers always get a card; anything else gets one while it is switched on.
        void SyncCards()
        {
            for (int i = vm.Cards.Count - 1; i >= 0; i--)
            {
                SpeakerVM c = vm.Cards[i];
                if (!c.IsEcho && !c.Enabled) vm.Cards.RemoveAt(i);
            }
            foreach (SpeakerVM s in all)
            {
                if (!(s.IsEcho && s.Kind == "max") || vm.Cards.Contains(s)) continue;
                vm.Cards.Insert(0, s);
            }
            foreach (SpeakerVM s in all)
                if ((s.IsEcho || s.Enabled) && !vm.Cards.Contains(s)) vm.Cards.Add(s);
        }

        void Remember()
        {
            foreach (SpeakerVM s in all)
            {
                SavedOutput so = new SavedOutput();
                so.Enabled = s.Enabled;
                so.Delay = s.Delay;
                so.Volume = (int)s.Volume;
                so.Channel = s.Channel;
                saved[s.Device.Id] = so;
            }
            savedSource = vm.SelectedSource == null || vm.SelectedSource.Id == null ? "" : vm.SelectedSource.Id;
            hasSettings = true;
        }

        void LoadSettings()
        {
            try
            {
                if (!File.Exists(SettingsPath)) return;
                foreach (string line in File.ReadAllLines(SettingsPath))
                {
                    string[] p = line.Split('|');
                    if (p[0] == "source" && p.Length == 2) savedSource = p[1];
                    if (p[0] == "link" && p.Length == 2) vm.SetLinkQuiet(p[1] == "1");
                    if (p[0] == "opt" && p.Length == 3) vm.SetOptionQuiet(p[1], p[2] == "1");
                    // ("lip" from older versions is ignored: it was measured through a microphone that added its own delay)
                    if (p[0] == "lip2" && p.Length == 2) lipMs = double.Parse(p[1], CultureInfo.InvariantCulture);
                    if (p[0] == "muted" && p.Length == 2) staleMuted.Add(p[1]);
                    if (p[0] == "pad" && p.Length == 2) padMs = Math.Max(0, Math.Min(300, double.Parse(p[1], CultureInfo.InvariantCulture)));
                    if (p[0] == "drift" && p.Length >= 4)
                    {
                        driftA = p[1];
                        driftB = p[2];
                        driftPpm = double.Parse(p[3], CultureInfo.InvariantCulture);
                        creepPpm = p.Length > 4 ? double.Parse(p[4], CultureInfo.InvariantCulture) : 0;
                    }
                    if (p[0] == "out" && p.Length >= 5)
                    {
                        SavedOutput so = new SavedOutput();
                        so.Enabled = p[2] == "1";
                        so.Delay = double.Parse(p[3], CultureInfo.InvariantCulture);
                        so.Volume = int.Parse(p[4]);
                        if (p.Length > 5) so.Channel = int.Parse(p[5]);
                        saved[p[1]] = so;
                    }
                }
                hasSettings = true;
            }
            catch { }
        }

        void SaveSettings()
        {
            try
            {
                Remember();
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("source|" + savedSource);
                sb.AppendLine("link|" + (vm.LinkVolumes ? "1" : "0"));
                sb.AppendLine("opt|mute|" + (vm.MuteOutput ? "1" : "0"));
                sb.AppendLine("opt|keys|" + (vm.VolumeKeys ? "1" : "0"));
                sb.AppendLine("opt|resync|" + (vm.AutoResync ? "1" : "0"));
                sb.AppendLine("opt|autoplay|" + (vm.AutoPlay ? "1" : "0"));
                sb.AppendLine("opt|steady|" + (vm.SteadyLip ? "1" : "0"));
                sb.AppendLine("lip2|" + (int)lipMs);
                sb.AppendLine("pad|" + padMs.ToString("0.##", CultureInfo.InvariantCulture));
                if (driftA != null && (driftPpm != 0 || creepPpm != 0))
                    sb.AppendLine("drift|" + driftA + "|" + driftB + "|" + driftPpm.ToString("0.###", CultureInfo.InvariantCulture) + "|" + creepPpm.ToString("0.###", CultureInfo.InvariantCulture));
                foreach (string id in mutedByUs) sb.AppendLine("muted|" + id);
                foreach (KeyValuePair<string, SavedOutput> kv in saved)
                    sb.AppendLine("out|" + kv.Key + "|" + (kv.Value.Enabled ? "1" : "0") + "|" + kv.Value.Delay.ToString("0.##", CultureInfo.InvariantCulture) + "|" + kv.Value.Volume + "|" + kv.Value.Channel);
                File.WriteAllText(SettingsPath, sb.ToString());
            }
            catch { }
        }

        // ------------------------------------------------------------ engine

        public bool StartEngine()
        {
            Engine e = new Engine();
            e.SourceId = vm.SelectedSource == null ? null : vm.SelectedSource.Id;
            e.ClickMode = vm.SyncAssist;
            // Until the speakers have been measured, last time's padding is the best guess.
            if (!vm.SteadyLip) padMs = 0;
            e.PadUs = (int)Math.Round(padMs * 1000);
            trueLipMs = 0;
            foreach (SpeakerVM s in all)
            {
                s.Live = null;
                if (!s.Enabled) continue;
                Output o = new Output(e);
                o.Id = s.Device.Id;
                o.Name = s.Name;
                o.DelayMs = s.Delay;
                o.Channel = s.Channel;
                s.Live = o;
                e.Outputs.Add(o);
            }
            if (e.Outputs.Count == 0) return false;
            dontMute.Clear();
            engineStarted = DateTime.UtcNow;
            linedA = null;
            linedB = null;
            lineUpTries = 0;
            lineUpAt = DateTime.MinValue;
            engine = e;
            e.Start();
            if (vm.LinkVolumes) OnLinkChanged();   // synced volumes start out equal
            SaveSettings();
            return true;
        }

        public bool StopEngine()
        {
            Engine e = engine;
            engine = null;
            foreach (SpeakerVM s in all) s.Live = null;
            if (e != null) e.Stop();
            if (mutedByUs.Count > 0 || trialId != null) { UnmuteAll(); SaveSettings(); }
            return false;
        }

        void RestartIfRunning()
        {
            if (engine == null) return;
            StopEngine();
            vm.SetRunningQuiet(StartEngine());
        }

        public void OnEnabledChanged()
        {
            if (loading) return;
            SyncCards();
            RestartIfRunning();
            SaveSettings();
        }

        // The engine switches what it listens to on the fly; the speakers keep playing, so they stay lined up.
        public void OnSourceChanged()
        {
            if (loading) return;
            Engine e = engine;
            if (e != null)
            {
                e.AutoSourceId = null;
                e.SourceId = vm.SelectedSource == null ? null : vm.SelectedSource.Id;
            }
            SaveSettings();
        }

        // ------------------------------------------------------------ stereo, volume link, auto-sync

        public bool IsStereoPair()
        {
            foreach (SpeakerVM s in vm.Cards) if (s.Channel != 0) return true;
            return false;
        }

        // On: the Echo Dot Max (or the first card) takes the left channel and the next speaker the right.
        public void SetStereoPair(bool on)
        {
            if (!on)
            {
                foreach (SpeakerVM s in all) s.Channel = 0;
                return;
            }
            if (vm.Cards.Count < 2) return;
            SpeakerVM left = vm.Cards[0];
            foreach (SpeakerVM s in vm.Cards) if (s.Kind == "max") { left = s; break; }
            SpeakerVM right = null;
            foreach (SpeakerVM s in vm.Cards) if (s != left && s.Enabled) { right = s; break; }
            if (right == null) right = vm.Cards[0] == left ? vm.Cards[1] : vm.Cards[0];
            foreach (SpeakerVM s in all) s.Channel = s == left ? 1 : (s == right ? 2 : 0);
        }

        public void OnChannelChanged()
        {
            if (loading) return;
            vm.RaiseStereo();
            SaveSettings();
        }

        // Switching sync on brings every speaker to the same volume straight away (they meet in the middle).
        public void OnLinkChanged()
        {
            if (loading) return;
            if (vm.LinkVolumes)
            {
                double sum = 0;
                int count = 0;
                foreach (SpeakerVM s in vm.Cards) if (s.Enabled) { sum += s.Volume; count++; }
                if (count > 0) foreach (SpeakerVM s in vm.Cards) if (s.Enabled) s.SetVolumeQuiet(sum / count, true);
            }
            SaveSettings();
        }

        // With volumes synced, every speaker is kept at the same volume as the one that just changed,
        // whether it was changed here, with the keyboard, on the speaker itself or by Alexa.
        public void OnVolumeMoved(SpeakerVM source)
        {
            if (loading || !vm.LinkVolumes) return;
            foreach (SpeakerVM s in vm.Cards)
                if (s != source && s.Enabled) s.SetVolumeQuiet(source.Volume, true);
        }

        void Notice(string text, double seconds)
        {
            notice = text;
            noticeUntil = DateTime.UtcNow.AddSeconds(seconds);
        }

        bool PickPair(out SpeakerVM a, out SpeakerVM b)
        {
            a = null; b = null;
            int count = 0;
            Engine e = engine;
            if (e == null) return false;
            foreach (SpeakerVM s in vm.Cards)
            {
                if (s.Live == null || s.Live.Id == e.ActiveSourceId) continue;
                if (count == 0) a = s; else if (count == 1) b = s;
                count++;
            }
            return count == 2;
        }

        public void AutoSync() { StartSync(true); }

        // Measures how far apart the two speakers are heard and makes the earlier one wait for the other.
        // manual = the Auto-sync button: it gets louder if it has to and checks its own work afterwards.
        // Otherwise it is the automatic line-up after the speakers start: quiet, and it gives up easily.
        void StartSync(bool manual) { StartSync(manual, false); }

        // topUp = the check made in a pause, long after the speakers were lined up: it keeps the line-up it
        // has if anything goes wrong, and gives way the moment the sound comes back.
        void StartSync(bool manual, bool topUp)
        {
            if (busy) return;
            if (engine == null)
            {
                if (!manual) return;
                vm.IsRunning = true;
            }
            SpeakerVM a, b;
            if (!PickPair(out a, out b))
            {
                if (manual) Notice("Auto-sync needs exactly two speakers switched on.", 6);
                return;
            }
            busy = true;
            busyManual = manual;
            Engine e = engine;
            Output oa = a.Live, ob = b.Live;
            double volA = a.Volume, volB = b.Volume, hint = lastLag;
            Thread t = new Thread(delegate()
            {
                float[] amps = manual ? new float[] { 0.04f, 0.15f, 0.6f } : new float[] { 0.03f, 0.12f };
                string err = null;
                SyncReading first = null, check = null;
                int genA = 0, genB = 0;
                double delayA = 0, delayB = 0, padWas = 0;
                bool raised = false;
                float amp = 0;
                int again = 0;
                for (int i = 0; i < amps.Length; )
                {
                    amp = amps[i];
                    if (manual && i == amps.Length - 1 && !raised && (volA < 45 || volB < 45))
                    {
                        // Last resort: the microphone still can't make them out, so quiet speakers are turned up for a moment.
                        raised = true;
                        win.Dispatcher.Invoke(new Action(delegate { a.SetVolumeQuiet(Math.Max(volA, 45), true); b.SetVolumeQuiet(Math.Max(volB, 45), true); }));
                        Thread.Sleep(700);
                    }
                    genA = oa.Generation;
                    genB = ob.Generation;
                    delayA = oa.DelayMs;
                    delayB = ob.DelayMs;
                    padWas = e.PadUs / 1000.0;
                    err = Calibrator.Measure(e, oa, ob, amp, hint, topUp, out first);
                    // Heard, but a speaker hadn't settled: the same again in a moment, no louder.
                    if (err == Calibrator.Unsteady && again++ < 2) { Thread.Sleep(2500); continue; }
                    if (err != Calibrator.Unheard && err != Calibrator.Unsteady) break;
                    i++;
                }
                bool adopted = false;
                if (err == null)
                {
                    win.Dispatcher.Invoke(new Action(delegate
                    {
                        if (engine != e) return;
                        Adopt(a, b, first, delayA, delayB, padWas, genA, genB, !topUp);
                        adopted = true;
                    }));
                    if (adopted && (manual || first.SpreadA > 0.15 || first.SpreadB > 0.15))
                    {
                        // Measure again to prove it, and take out whatever fraction of a millisecond is left.
                        // (The automatic line-up only does this when its first reading was unsteady.)
                        Thread.Sleep(300);
                        if (Calibrator.Measure(e, oa, ob, amp, lastLag, topUp, out check) == null)
                        {
                            double rest = check.LateMs;
                            if (Math.Abs(rest) < 5) win.Dispatcher.Invoke(new Action(delegate { if (engine == e) ApplySync(a, b, rest); }));
                        }
                        else check = null;
                    }
                }
                win.Dispatcher.BeginInvoke(new Action(delegate
                {
                    busy = false;
                    if (raised) { a.SetVolumeQuiet(volA, true); b.SetVolumeQuiet(volB, true); }
                    if (engine != e) return;
                    if (err != null)
                    {
                        if (manual) { Notice(err, 12); return; }
                        // A top-up that didn't work out changes nothing: the pair keeps the line-up it has, and
                        // another pause gets used later (soon if the sound simply came back, otherwise not for a while).
                        if (topUp) { topUpAt = DateTime.UtcNow.AddSeconds(err == Calibrator.Interrupted ? 45 : 600); return; }
                        // The automatic line-up tries again if a speaker dropped out part-way; if the microphone simply
                        // can't hear the speakers it doesn't keep interrupting the sound, and leaves it to the Auto-sync button.
                        bool hopeless = err == Calibrator.Unheard || err.StartsWith("No microphone");
                        if (!hopeless && ++lineUpTries < 3) { lineUpAt = DateTime.UtcNow.AddSeconds(4); return; }
                        lineUpTries = 0;
                        MarkLined(a, b, oa.Generation, ob.Generation, false);
                        if (err == Calibrator.Unheard) Notice("Couldn't hear the speakers well enough to line them up — press Auto-sync when the room is quiet", 10);
                        else Notice("Couldn't line the speakers up just now — press Auto-sync to try again", 10);
                        return;
                    }
                    SpeakerVM waits = a.Delay > 0 ? a : b;
                    string tail = waits.Delay > 0 ? " — " + waits.Name + " waits " + waits.Delay.ToString("0.0", CultureInfo.InvariantCulture) + " ms for the other" : "";
                    double was = Math.Abs(first.LateMs);
                    if (lipNote != null) { Notice(lipNote, 15); lipNote = null; }
                    else if (topUp) Notice(was < 0.1 ? "Line-up checked — still spot on" : "Line-up checked — the speakers had drifted " + Ms(was) + " apart, now corrected", 7);
                    else if (!manual) Notice("Speakers lined up" + tail, 7);
                    else if (check == null) Notice("Lined up (they were " + Ms(was) + " apart)" + tail, 12);
                    else if (Math.Abs(check.LateMs) < 5) Notice("Lined up to within " + Ms(Math.Max(0.1, Math.Abs(check.LateMs))) + " (they were " + Ms(was) + " apart)" + tail, 12);
                    else Notice("The two readings disagreed by " + Ms(Math.Abs(check.LateMs)) + " — press Auto-sync again in a moment", 12);
                }));
            });
            t.IsBackground = true;
            t.Start();
        }

        static string Ms(double ms)
        {
            return (ms < 10 ? ms.ToString("0.0", CultureInfo.InvariantCulture) : Math.Round(ms).ToString("0")) + " ms";
        }

        // lateMs > 0: b is heard later than a, so a has to wait for it (and the other way round).
        void ApplySync(SpeakerVM a, SpeakerVM b, double lateMs)
        {
            Shift(a, b, lateMs);
            SaveSettings();
        }

        void Shift(SpeakerVM a, SpeakerVM b, double lateMs)
        {
            double da = a.Delay, db = b.Delay;
            if (lateMs > 0) da += lateMs; else db -= lateMs;
            double min = Math.Min(da, db);
            a.Delay = da - min;
            b.Delay = db - min;
        }

        // Called a few times a second while a lined-up pair plays: cancels the drift that has built up since
        // the last call, a hundredth of a millisecond at a time, far too gently to hear.
        void DriftStep(SpeakerVM a, SpeakerVM b, bool sounding)
        {
            long ticks = Stopwatch.GetTimestamp();
            double dt = (ticks - driftClock) / (double)Stopwatch.Frequency;
            driftClock = ticks;
            if (dt <= 0 || dt > 5) return;
            if (sounding) soundSince += dt;
            if (a.Device.Id != driftA || b.Device.Id != driftB) return;
            // The pair as a whole slipping further behind the picture comes out of the padding, while there is some.
            if (creepPpm != 0 && padMs > 0) SetPad(padMs - creepPpm * 0.001 * dt);
            if (driftPpm == 0) return;
            driftDue += driftPpm * 0.001 * dt;
            if (Math.Abs(driftDue) < 0.02) return;
            double now = Math.Round(driftDue * 100) / 100;      // delays are kept to a hundredth of a millisecond
            Shift(a, b, now);
            driftDue -= now;
        }

        // The same pair measured twice with nothing restarted in between: how far its lags moved in that time
        // is its drift, which is cancelled from then on as it happens (see DriftStep). ownA and ownB are the
        // speakers' own lags, with every wait of ours taken off, so what was being cancelled doesn't come into it.
        void Learn(SpeakerVM a, SpeakerVM b, double ownA, double ownB, double seconds)
        {
            if (seconds < 180) return;                                                              // too soon to tell
            double apart = ((ownB - ownA) - (linedOwnB - linedOwnA)) / seconds * 1000;              // b falling behind a
            double creep = (Math.Max(ownA, ownB) - Math.Max(linedOwnA, linedOwnB)) / seconds * 1000;    // both falling behind the picture
            if (Math.Abs(apart) > 8 || Math.Abs(creep) > 40) return;                                // a jump, not a drift
            bool known = a.Device.Id == driftA && b.Device.Id == driftB;
            driftPpm = known && driftPpm != 0 ? 0.5 * driftPpm + 0.5 * apart : apart;
            creepPpm = known && creepPpm != 0 ? 0.5 * creepPpm + 0.5 * creep : creep;
            driftA = a.Device.Id;
            driftB = b.Device.Id;
        }

        // A good reading has just been taken, with these delays and this padding in force. Lines the pair up
        // on it, learns how the pair drifts from it, and pads both speakers out to the lip-sync figure being held.
        // mayMove: that figure may change if it has to (never in the middle of a film).
        void Adopt(SpeakerVM a, SpeakerVM b, SyncReading r, double delayA, double delayB, double padWas, int genA, int genB, bool mayMove)
        {
            Engine e = engine;
            // Each speaker's lag as the microphone heard it, with our own waits taken off.
            double ownA = r.LagA - delayA - padWas, ownB = r.LagB - delayB - padWas;
            if (linedOk && a.Device.Id == linedA && b.Device.Id == linedB && genA == linedGenA && genB == linedGenB && r.SpreadA < 0.2 && r.SpreadB < 0.2)
                Learn(a, b, ownA, ownB, (DateTime.UtcNow - linedAt).TotalSeconds);

            // The quicker speaker waits for the slower one.
            a.Delay = Math.Max(0, ownB - ownA);
            b.Delay = Math.Max(0, ownA - ownB);
            MarkLined(a, b, genA, genB, true);
            linedOwnA = ownA;
            linedOwnB = ownB;
            lineUpTries = 0;

            double slowest = Math.Max(ownA, ownB);
            a.Lag = ownA - e.BaseMs - MicMs;
            b.Lag = ownB - e.BaseMs - MicMs;
            double before = lipMs;
            HoldLip(slowest - MeasuringMs, mayMove);
            if (vm.SteadyLip && before > 0 && before % 50 == 0 && lipMs != before)
                lipNote = "The sound now trails the picture by " + (int)lipMs + " ms (it was " + (int)before + ") — a video player set for the old figure needs setting again";
            lastLag = slowest + padMs;
            UpdateLip();
            SaveSettings();
        }

        void SetPad(double ms)
        {
            padMs = Math.Max(0, Math.Min(300, ms));
            Engine e = engine;
            if (e != null) e.PadUs = (int)Math.Round(padMs * 1000);
        }

        // trueMs: how far the lined-up pair trails the picture with no padding at all.
        void HoldLip(double trueMs, bool mayMove)
        {
            trueLipMs = trueMs;
            if (!vm.SteadyLip)
            {
                SetPad(0);
                lipMs = Math.Round(trueMs / 10) * 10;
                return;
            }
            // Keep to the figure already in use while the speakers fit under it, give or take a hair, and it isn't
            // absurdly high; otherwise take the nearest round figure the speakers can manage. (A dozen
            // milliseconds over can't be seen, and it stops the figure flipping when the speakers sit right on it.)
            const double Slack = 12;
            double target = lipMs;
            bool fits = target > 0 && target % 50 == 0 && trueMs <= target + Slack && target - trueMs <= 100;
            if (!fits && mayMove) { target = Math.Max(50, Math.Ceiling((trueMs - Slack) / 50) * 50); fits = true; }
            SetPad(fits ? Math.Max(0, target - trueMs) : 0);
            lipMs = fits ? target : Math.Round(trueMs / 10) * 10;
        }

        public void OnSteadyChanged()
        {
            if (loading) return;
            if (trueLipMs > 0)
            {
                HoldLip(trueLipMs, true);
                lastLag = trueLipMs + MeasuringMs + padMs;
            }
            else if (!vm.SteadyLip) SetPad(0);
            UpdateLip();
            SaveSettings();
        }

        // A line-up has just been applied to this pair (measured = it really was; otherwise it was given up on).
        void MarkLined(SpeakerVM a, SpeakerVM b, int genA, int genB, bool measured)
        {
            linedOk = measured;
            linedA = a.Device.Id;
            linedB = b.Device.Id;
            linedGenA = genA;
            linedGenB = genB;
            linedAt = DateTime.UtcNow;
            soundSince = 0;
            driftDue = 0;
            driftClock = Stopwatch.GetTimestamp();
        }

        // The lip-sync panel: how late the sound is, why, and what to type into a video player.
        void UpdateLip()
        {
            if (lipMs <= 0)
            {
                vm.LipValue = "—";
                vm.LipDetail = "Press Auto-sync once and the app measures how far the sound trails the picture.";
                vm.LipVlc = vm.LipMpc = vm.LipMpv = "";
                return;
            }
            int ms = (int)lipMs;
            string sec = (ms / 1000.0).ToString("0.000", CultureInfo.InvariantCulture);
            SpeakerVM slow = null;
            foreach (SpeakerVM s in vm.Cards) if (s.Lag > 0 && (slow == null || s.Lag > slow.Lag)) slow = s;
            vm.LipValue = ms + " ms";
            vm.LipDetail = "That is how far the sound trails the picture." +
                (slow == null ? "" : " Most of it (" + (int)Math.Round(slow.Lag) + " ms) is the " + slow.Name + "'s own Bluetooth buffering, which nothing on the PC can remove.") +
                (vm.SteadyLip && ms % 50 == 0
                    ? " The speakers' own delay changes a little every time they start, so DualEcho pads it out to this same round figure every time. A video player then only has to be set once, to play the sound that much earlier:"
                    : " A video player can make up for it by playing the sound that much earlier:");
            int vlcPresses = (int)Math.Round(ms / 50.0), mpvPresses = (int)Math.Round(ms / 100.0);
            vm.LipVlc = "press J " + vlcPresses + " times (it should read −" + vlcPresses * 50 + " ms), or set Tools → Track Synchronization → Audio track synchronization to −" + sec + " s";
            vm.LipMpc = "hold Numpad − until the audio delay reads −" + ms + " ms";
            vm.LipMpv = "start it with  --audio-delay=-" + sec + "   (or press Ctrl and − " + mpvPresses + " times while playing)";
        }

        // Developer aid: line the speakers up, then keep measuring (without touching anything) to see how
        // well they stay there. Every reading after the first should be close to zero.
        public void CalibrateTest(string path, int rounds, int pauseSeconds, float amp)
        {
            vm.IsRunning = true;
            SpeakerVM a, b;
            if (!PickPair(out a, out b)) { File.WriteAllText(path, "no pair"); win.Close(); return; }
            Engine e = engine;
            Output oa = a.Live, ob = b.Live;
            DispatcherTimer drift = new DispatcherTimer();
            drift.Interval = TimeSpan.FromMilliseconds(300);
            drift.Tick += delegate { if (linedA != null) DriftStep(a, b, false); };
            drift.Start();
            Thread t = new Thread(delegate()
            {
                StringBuilder log = new StringBuilder();
                bool known = a.Device.Id == driftA && b.Device.Id == driftB;
                log.AppendLine("in use: drift " + (known ? driftPpm : 0).ToString("0.###") + " ppm, creep " + (known ? creepPpm : 0).ToString("0.###") + " ppm; holding " +
                    (vm.SteadyLip ? lipMs + " ms" : "nothing") + "; pad " + padMs.ToString("0.00") + " ms");
                Stopwatch sw = Stopwatch.StartNew();
                double hint = 0, lastOwnA = 0, lastOwnB = 0;
                bool applied = false, more = false;
                for (int pass = 1; pass <= rounds; pass++)
                {
                    SyncReading r;
                    double delayA = oa.DelayMs, delayB = ob.DelayMs, pad = e.PadUs / 1000.0;
                    int genA = oa.Generation, genB = ob.Generation;
                    string err = Calibrator.Measure(e, oa, ob, amp, hint, out r);
                    string at = (sw.ElapsedMilliseconds / 1000.0).ToString("0") + " s: ";
                    if (err != null)
                    {
                        log.AppendLine(at + err + (r == null ? "" : " " + r.Detail) + "; jumps " + oa.Jumps + "/" + ob.Jumps + "; stumbles " + oa.Underruns + "/" + ob.Underruns);
                        // Like the app itself: not settled yet means the same again in a moment.
                        if (err == Calibrator.Unsteady && !applied) { File.WriteAllText(path, log.ToString()); Thread.Sleep(2500); continue; }
                    }
                    else
                    {
                        hint = Math.Max(r.LagA, r.LagB);
                        log.AppendLine(at + b.Name + " late by " + r.LateMs.ToString("0.00") + " ms; behind the picture " + (hint - MeasuringMs).ToString("0.00") +
                            " ms; lag " + r.LagA.ToString("0.00") + " / " + r.LagB.ToString("0.00") +
                            "; delays " + delayA.ToString("0.00") + " / " + delayB.ToString("0.00") + "; pad " + pad.ToString("0.00") + "; base " + e.BaseMs + "; late packets " + e.LateEvents +
                            "; jumps " + oa.Jumps + "/" + ob.Jumps + "; stumbles " + oa.Underruns + "/" + ob.Underruns + "; mic " + r.Mic + " " + r.Detail);
                        if (!applied)
                        {
                            // The first good reading is used exactly as the app uses it.
                            applied = true;
                            win.Dispatcher.Invoke(new Action(delegate { Adopt(a, b, r, delayA, delayB, pad, genA, genB, true); }));
                            hint = lastLag;
                            Thread.Sleep(300);
                        }
                        else
                        {
                            more = true;
                            lastOwnA = r.LagA - delayA - pad;
                            lastOwnB = r.LagB - delayB - pad;
                        }
                    }
                    File.WriteAllText(path, log.ToString());
                    for (int i = 0; i < pauseSeconds * 10 && pass < rounds; i++) Thread.Sleep(100);
                }
                // How the lags moved between the first reading and the last teaches the app this pair's drift.
                if (more)
                {
                    win.Dispatcher.Invoke(new Action(delegate { Learn(a, b, lastOwnA, lastOwnB, (DateTime.UtcNow - linedAt).TotalSeconds); SaveSettings(); }));
                    log.AppendLine("learned: drift " + driftPpm.ToString("0.###") + " ppm, creep " + creepPpm.ToString("0.###") + " ppm; holding " + lipMs + " ms; pad " + padMs.ToString("0.00") + " ms");
                    File.WriteAllText(path, log.ToString());
                }
                win.Dispatcher.BeginInvoke(new Action(delegate { win.Close(); }));
            });
            t.IsBackground = true;
            t.Start();
        }

        // Developer aid: check that each speaker is being sent an exact copy of the source (see SelfTest).
        public void IntegrityTest(string path)
        {
            vm.IsRunning = true;
            Engine e = engine;
            Thread t = new Thread(delegate()
            {
                StringBuilder log = new StringBuilder();
                try { SelfTest.Integrity(e, log); }
                catch (Exception ex) { log.AppendLine("FAILED " + ex); }
                File.WriteAllText(path, log.ToString());
                win.Dispatcher.BeginInvoke(new Action(delegate { win.Close(); }));
            });
            t.IsBackground = true;
            t.Start();
        }

        // ------------------------------------------------------------ tray menu helpers

        public void OpenWindow() { ShowWindow(); }

        public void Exit()
        {
            exiting = true;
            win.Close();
        }

        // One slider for all the speakers: each moves by the same amount, so their balance is kept.
        public double MasterVolume
        {
            get
            {
                double sum = 0;
                int count = 0;
                foreach (SpeakerVM s in vm.Cards) if (s.Enabled) { sum += s.Volume; count++; }
                return count == 0 ? 0 : Math.Round(sum / count);
            }
            set
            {
                double step = value - MasterVolume;
                if (Math.Abs(step) < 1) return;
                foreach (SpeakerVM s in vm.Cards) if (s.Enabled) s.SetVolumeQuiet(s.Volume + step, true);
            }
        }

        // ------------------------------------------------------------ speaker photos

        static readonly Dictionary<string, ImageSource> photos = new Dictionary<string, ImageSource>();

        // images\<name>.png / .jpg next to the exe. A plain white background is made transparent.
        static ImageSource LoadPhoto(string name)
        {
            ImageSource cached;
            if (photos.TryGetValue(name, out cached)) return cached;
            ImageSource result = null;
            try
            {
                string dir = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "images");
                foreach (string ext in new string[] { ".png", ".jpg", ".jpeg" })
                {
                    string file = System.IO.Path.Combine(dir, name + ext);
                    if (!File.Exists(file)) continue;
                    BitmapImage bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.DecodePixelWidth = 640;
                    bmp.UriSource = new Uri(file);
                    bmp.EndInit();
                    result = RemoveWhiteBackground(bmp);
                    break;
                }
            }
            catch { result = null; }
            photos[name] = result;
            return result;
        }

        static ImageSource RemoveWhiteBackground(BitmapSource source)
        {
            FormatConvertedBitmap conv = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            int w = conv.PixelWidth, h = conv.PixelHeight, stride = w * 4;
            byte[] px = new byte[stride * h];
            conv.CopyPixels(px, stride, 0);

            int whiteCorners = 0;
            int[] corners = { 0, w - 1, (h - 1) * w, h * w - 1 };
            foreach (int c in corners)
                if (px[c * 4 + 3] == 255 && Math.Min(px[c * 4], Math.Min(px[c * 4 + 1], px[c * 4 + 2])) >= 236) whiteCorners++;

            if (whiteCorners >= 3)
            {
                // Flood in from the edges through light pixels; the lighter a pixel, the more see-through
                // it becomes, which keeps soft shadows and glows instead of leaving a white fringe.
                const int Limit = 170;
                bool[] seen = new bool[w * h];
                Stack<int> stack = new Stack<int>();
                for (int x = 0; x < w; x++) { stack.Push(x); stack.Push((h - 1) * w + x); }
                for (int y = 0; y < h; y++) { stack.Push(y * w); stack.Push(y * w + w - 1); }
                while (stack.Count > 0)
                {
                    int p = stack.Pop();
                    if (seen[p]) continue;
                    int i = p * 4;
                    int m = Math.Min(px[i], Math.Min(px[i + 1], px[i + 2]));
                    if (m < Limit) continue;
                    seen[p] = true;
                    double a = Math.Min(1.0, (255 - m) / (255.0 - Limit));
                    if (a <= 0.02) { px[i + 3] = 0; }
                    else
                    {
                        for (int c = 0; c < 3; c++)
                        {
                            double v = (px[i + c] - 255 * (1 - a)) / a;
                            px[i + c] = (byte)Math.Max(0, Math.Min(255, v));
                        }
                        px[i + 3] = (byte)(a * 255);
                    }
                    int px0 = p % w, py0 = p / w;
                    if (px0 > 0) stack.Push(p - 1);
                    if (px0 < w - 1) stack.Push(p + 1);
                    if (py0 > 0) stack.Push(p - w);
                    if (py0 < h - 1) stack.Push(p + w);
                }
            }
            BitmapSource result = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, stride);
            result.Freeze();
            return result;
        }

        public void OnSyncAssistChanged()
        {
            Engine e = engine;
            if (e != null) e.ClickMode = vm.SyncAssist;
        }

        // ------------------------------------------------------------ per-frame visuals

        void BuildSpectrum(Canvas canvas)
        {
            LinearGradientBrush fill = new LinearGradientBrush();
            fill.StartPoint = new Point(0, 0);
            fill.EndPoint = new Point(0, 1);
            fill.GradientStops.Add(new GradientStop(Color.FromRgb(0x6A, 0x7B, 0xFF), 0));
            fill.GradientStops.Add(new GradientStop(Cyan, 0.5));
            fill.GradientStops.Add(new GradientStop(Color.FromRgb(0x6A, 0x7B, 0xFF), 1));
            fill.Freeze();
            for (int i = 0; i < Bars; i++)
            {
                barsL[i] = NewBar(fill, i);
                barsR[i] = NewBar(fill, i);
                canvas.Children.Add(barsL[i]);
                canvas.Children.Add(barsR[i]);
                double offset = 86 + i * 12;
                Canvas.SetLeft(barsR[i], 490 + offset);
                Canvas.SetLeft(barsL[i], 490 - offset - 6);
            }
        }

        static Rectangle NewBar(Brush fill, int i)
        {
            Rectangle r = new Rectangle();
            r.Width = 6;
            r.RadiusX = 3;
            r.RadiusY = 3;
            r.Fill = fill;
            r.Opacity = 0.95 - 0.75 * i / Bars;
            return r;
        }

        void Frame()
        {
            Engine e = engine;
            double t = (DateTime.UtcNow - started).TotalSeconds;

            int playing = 0, waiting = 0, missing = 0;
            foreach (SpeakerVM s in vm.Cards)
            {
                Output o = e == null ? null : s.Live;
                double level = 0;
                if (o == null)
                {
                    s.Status = s.Enabled ? "Ready" : "Off";
                    s.RingColor = Grey;
                    s.RingOpacity = 0.55;
                }
                else
                {
                    string st = o.Status;
                    if (st == "Playing")
                    {
                        playing++;
                        level = Math.Min(1, o.Level * 1.6);
                        s.Status = "Playing";
                        s.RingColor = Cyan;
                    }
                    else if (st.StartsWith("Connected"))
                    {
                        waiting++;
                        s.Status = "Connected";
                        s.RingColor = Soft;
                    }
                    else if (st.StartsWith("This is the source"))
                    {
                        playing++;
                        s.Status = "Source · plays directly";
                        s.RingColor = Violet;
                    }
                    else
                    {
                        missing++;
                        s.Status = st.Length == 0 ? "Connecting…" : "Reconnecting…";
                        s.RingColor = Amber;
                    }
                    s.Smoothed = Math.Max(level, s.Smoothed * 0.88);
                    // Idle rings breathe; a playing ring follows the music.
                    double breathe = 0.6 + 0.25 * Math.Sin(t * 2.4);
                    s.RingOpacity = st == "Playing" ? 0.5 + 0.5 * s.Smoothed : breathe;
                }
                if (o == null) s.Smoothed *= 0.88;
                s.Pulse = 1 + 0.03 * s.Smoothed;
            }

            if (e == null)
            {
                vm.StatusText = "Ready";
                vm.SubText = "Press the power button to play on every speaker that is switched on";
            }
            else
            {
                if (playing > 0) vm.StatusText = "Playing on " + playing + (playing == 1 ? " speaker" : " speakers");
                else if (missing > 0 && waiting == 0) vm.StatusText = "Looking for your speakers…";
                else vm.StatusText = "Waiting for sound";
                if (vm.SyncAssist)
                    vm.SubText = "Clicking once a second — raise the delay on the speaker you hear first";
                else if (lipMs > 0)
                    vm.SubText = "The sound trails the picture by about " + (int)lipMs + " ms — Lip-sync shows how to fix that in your video player";
                else
                    vm.SubText = "Press Auto-sync once to line the speakers up and measure the lip-sync delay";
            }

            // These speakers are close to silent below about a quarter volume, which looks like "not working".
            if (e != null && playing > 0)
            {
                double lowest = 101;
                foreach (SpeakerVM s in vm.Cards) if (s.Live != null && s.Volume < lowest) lowest = s.Volume;
                if (lowest < 25) vm.SubText = "Speaker volume is only " + (int)lowest + "% — turn it up with the slider or your volume keys";
            }

            if (busy)
            {
                vm.StatusText = busyManual ? "Listening…" : "Lining the speakers up…";
                vm.SubText = "A few quiet chirps on each speaker — keep the room quiet for a moment";
            }
            else if (DateTime.UtcNow < noticeUntil) vm.SubText = notice;

            // Pick up volume changes made on the speakers themselves (or by Alexa), a couple of times a second.
            if (t - lastVolumeLook >= 0.5 && Mouse.LeftButton != MouseButtonState.Pressed)
            {
                lastVolumeLook = t;
                foreach (SpeakerVM s in vm.Cards)
                {
                    if (s.Hardware == null || !s.Hardware.Ok) continue;
                    if ((DateTime.UtcNow - s.LastPush).TotalSeconds < 1.5) continue;
                    double v = s.Hardware.Get();
                    if (v < 0 || Math.Abs(v - s.Volume) < 1) continue;
                    // A small difference is just the speaker rounding what we sent; a bigger one is a real
                    // change made on the speaker, which the others follow when volumes are synced.
                    bool real = Math.Abs(v - s.Volume) > 3;
                    s.SetVolumeQuiet(v, false);
                    if (real) OnVolumeMoved(s);
                }
            }

            if (drawing) { DrawSpectrum(e, t); DriftGlows(); }
        }

        void DrawSpectrum(Engine e, double t)
        {
            bool live = e != null && e.SampleRate > 0;
            if (live)
            {
                int pos = e.MonoPos;
                for (int i = 0; i < FftSize; i++)
                {
                    re[i] = e.Mono[(pos - FftSize + i) & 4095] * window[i];
                    im[i] = 0;
                }
                Fft(re, im);
            }
            double rate = live ? e.SampleRate : 48000;
            for (int b = 0; b < Bars; b++)
            {
                double target;
                if (live)
                {
                    double f0 = 45 * Math.Pow(14000.0 / 45, (double)b / Bars);
                    double f1 = 45 * Math.Pow(14000.0 / 45, (double)(b + 1) / Bars);
                    int k0 = Math.Max(1, (int)(f0 * FftSize / rate));
                    int k1 = Math.Max(k0 + 1, (int)(f1 * FftSize / rate));
                    double peak = 0;
                    for (int k = k0; k < k1 && k < FftSize / 2; k++)
                    {
                        double m = Math.Sqrt(re[k] * re[k] + im[k] * im[k]);
                        if (m > peak) peak = m;
                    }
                    double db = 20 * Math.Log10(peak / (FftSize / 4.0) + 1e-9) + b * 0.45;
                    target = Math.Max(0, Math.Min(1, (db + 66) / 54));
                }
                else
                {
                    target = 0.05 + 0.035 * Math.Sin(t * 1.8 - b * 0.42);
                }
                double v = bandValue[b];
                v = target > v ? v + (target - v) * 0.55 : Math.Max(target, v - 0.035);
                bandValue[b] = v;
                double h = 5 + v * 112;
                barsL[b].Height = h;
                barsR[b].Height = h;
                Canvas.SetTop(barsL[b], 62 - h / 2);
                Canvas.SetTop(barsR[b], 62 - h / 2);
            }
        }

        static void Fft(double[] re, double[] im)
        {
            int n = re.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j)
                {
                    double tr = re[i]; re[i] = re[j]; re[j] = tr;
                    double ti = im[i]; im[i] = im[j]; im[j] = ti;
                }
            }
            for (int len = 2; len <= n; len <<= 1)
            {
                double ang = -2 * Math.PI / len;
                double wr = Math.Cos(ang), wi = Math.Sin(ang);
                for (int i = 0; i < n; i += len)
                {
                    double cr = 1, ci = 0;
                    for (int k = 0; k < len / 2; k++)
                    {
                        int a = i + k, b = i + k + len / 2;
                        double xr = re[b] * cr - im[b] * ci;
                        double xi = re[b] * ci + im[b] * cr;
                        re[b] = re[a] - xr; im[b] = im[a] - xi;
                        re[a] += xr; im[a] += xi;
                        double ncr = cr * wr - ci * wi;
                        ci = cr * wi + ci * wr;
                        cr = ncr;
                    }
                }
            }
        }

        // ------------------------------------------------------------ tray and lifetime

        // The logo: two linked rings on a dark disc, drawn at any size.
        static System.Drawing.Bitmap Logo(int size)
        {
            float k = size / 32f;
            System.Drawing.Bitmap bmp = new System.Drawing.Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (System.Drawing.Graphics g = System.Drawing.Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                g.Clear(System.Drawing.Color.Transparent);
                using (System.Drawing.Brush b = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(0x15, 0x18, 0x1D)))
                    g.FillEllipse(b, 0, 0, 31 * k, 31 * k);
                using (System.Drawing.Pen p = new System.Drawing.Pen(System.Drawing.Color.FromArgb(0x35, 0xD6, 0xFF), 3f * k))
                    g.DrawEllipse(p, 5 * k, 9 * k, 14 * k, 14 * k);
                using (System.Drawing.Pen p = new System.Drawing.Pen(System.Drawing.Color.FromArgb(0x6A, 0x7B, 0xFF), 3f * k))
                    g.DrawEllipse(p, 13 * k, 9 * k, 14 * k, 14 * k);
            }
            return bmp;
        }

        // Developer aid: "--icon DualEcho.ico" writes the logo as an icon file, which build.ps1 puts into the exe.
        public static void WriteIcon(string path)
        {
            int[] sizes = { 16, 24, 32, 48, 64, 256 };
            List<byte[]> pictures = new List<byte[]>();
            foreach (int size in sizes)
                using (System.Drawing.Bitmap bmp = Logo(size))
                using (MemoryStream ms = new MemoryStream())
                {
                    bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                    pictures.Add(ms.ToArray());
                }
            using (BinaryWriter w = new BinaryWriter(File.Create(path)))
            {
                w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
                int at = 6 + 16 * sizes.Length;
                for (int i = 0; i < sizes.Length; i++)
                {
                    w.Write((byte)(sizes[i] == 256 ? 0 : sizes[i])); w.Write((byte)(sizes[i] == 256 ? 0 : sizes[i]));
                    w.Write((byte)0); w.Write((byte)0); w.Write((short)1); w.Write((short)32);
                    w.Write(pictures[i].Length); w.Write(at);
                    at += pictures[i].Length;
                }
                foreach (byte[] p in pictures) w.Write(p);
            }
        }

        void BuildTray()
        {
            System.Drawing.Bitmap bmp = Logo(32);
            IntPtr hicon = bmp.GetHicon();
            win.Icon = Imaging.CreateBitmapSourceFromHIcon(hicon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());

            tray = new System.Windows.Forms.NotifyIcon();
            tray.Icon = System.Drawing.Icon.FromHandle(hicon);
            tray.Text = "DualEcho";
            tray.Visible = true;
            tray.MouseUp += delegate(object s, System.Windows.Forms.MouseEventArgs a)
            {
                if (a.Button == System.Windows.Forms.MouseButtons.Left) ShowWindow();
                else if (a.Button == System.Windows.Forms.MouseButtons.Right) ShowTrayMenu();
            };
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool SetForegroundWindow(IntPtr hwnd);

        Window trayMenu;

        // The tray icon's right-click menu: a small dark window of our own (Tray.xaml) rather than the
        // plain white Windows one. It opens above the pointer and closes as soon as it loses focus.
        void ShowTrayMenu()
        {
            if (trayMenu != null) { try { trayMenu.Close(); } catch { } trayMenu = null; }
            Window menu;
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("DualEcho.Tray.xaml"))
                menu = (Window)XamlReader.Load(s);
            menu.DataContext = vm;
            trayMenu = menu;

            // Screen pixels to WPF units.
            double scale = 1;
            using (System.Drawing.Graphics g = System.Drawing.Graphics.FromHwnd(IntPtr.Zero)) scale = g.DpiX / 96.0;
            System.Drawing.Point cursor = System.Windows.Forms.Cursor.Position;
            System.Drawing.Rectangle area = System.Windows.Forms.Screen.FromPoint(cursor).WorkingArea;

            FrameworkElement root = (FrameworkElement)menu.Content;
            root.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double w = root.DesiredSize.Width, h = root.DesiredSize.Height, pad = root.Margin.Left;
            double x = cursor.X / scale - w + pad + 6, y = cursor.Y / scale - h + pad - 4;
            x = Math.Max(area.Left / scale - pad + 4, Math.Min(area.Right / scale - w + pad - 4, x));
            y = Math.Max(area.Top / scale - pad + 4, Math.Min(area.Bottom / scale - h + pad - 4, y));
            menu.Left = x;
            menu.Top = y;

            bool closed = false;
            Action close = delegate
            {
                if (closed) return;
                closed = true;
                if (trayMenu == menu) trayMenu = null;
                try { menu.Close(); } catch { }
            };
            menu.Deactivated += delegate { close(); };
            menu.KeyDown += delegate(object s, KeyEventArgs k) { if (k.Key == Key.Escape) close(); };
            // Any button in the menu does its job and then the menu goes away (the volume slider keeps it open).
            menu.AddHandler(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, new RoutedEventHandler(delegate(object s, RoutedEventArgs a)
            {
                if (a.OriginalSource is System.Windows.Controls.Primitives.RepeatButton) return;
                menu.Dispatcher.BeginInvoke(close);
            }));
            menu.Show();
            menu.Activate();
            SetForegroundWindow(new WindowInteropHelper(menu).Handle);
        }

        public void ShowWindow()
        {
            if (exiting) return;
            win.Show();
            win.WindowState = WindowState.Normal;
            win.Activate();
        }

        // Closing the window while music is playing keeps it going in the tray.
        void CloseOrHide()
        {
            // The X always tucks the app into the tray, playing or not; Exit is in the tray icon's menu.
            if (tray != null && !exiting)
            {
                win.Hide();
                if (!toldAboutTray)
                {
                    toldAboutTray = true;
                    tray.ShowBalloonTip(3000, "DualEcho is still running", "Click the tray icon to open it again, or right-click it to exit.", System.Windows.Forms.ToolTipIcon.None);
                }
                return;
            }
            win.Close();
        }

        void Shutdown()
        {
            WritePerf();
            if (trayMenu != null) { try { trayMenu.Close(); } catch { } trayMenu = null; }
            StopEngine();
            UnmuteAll();
            SaveSettings();
            if (hook != IntPtr.Zero) { UnhookWindowsHookEx(hook); hook = IntPtr.Zero; }
            if (tray != null) { tray.Visible = false; tray.Dispose(); tray = null; }
        }

        public void StartForScreenshot() { foreach (SpeakerVM s in vm.Cards) s.HideSerial(); vm.IsRunning = true; }

        // Developer aid: pictures of the lip-sync panel and the tray menu, drawn without putting them on screen.
        public void ShotExtras(string path)
        {
            try
            {
                System.Windows.Controls.Primitives.Popup lip = (System.Windows.Controls.Primitives.Popup)win.FindName("LipPopup");
                SavePng((FrameworkElement)lip.Child, path + ".lip.png");
                System.Windows.Controls.Primitives.Popup settings = (System.Windows.Controls.Primitives.Popup)win.FindName("SettingsPopup");
                SavePng((FrameworkElement)settings.Child, path + ".settings.png");
                ToolTip tip = new ToolTip();
                tip.Style = (Style)win.FindResource(typeof(ToolTip));
                tip.Content = "The speakers' own delay is a little different every time they start. With this on, DualEcho pads it out to the same round figure every time (see Lip-sync), so a video player only has to be set once.";
                SavePng(tip, path + ".tip.png");
                Window menu;
                using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("DualEcho.Tray.xaml"))
                    menu = (Window)XamlReader.Load(s);
                menu.DataContext = vm;
                FrameworkElement root = (FrameworkElement)menu.Content;
                root.DataContext = vm;
                root.Opacity = 1;
                SavePng(root, path + ".tray.png");
                menu.Close();
            }
            catch (Exception ex) { File.WriteAllText(path + ".extras.txt", ex.ToString()); }
        }

        public static void SavePng(FrameworkElement el, string path)
        {
            if (el.ActualWidth < 1)
            {
                el.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                el.Arrange(new Rect(el.DesiredSize));
                el.UpdateLayout();
            }
            int w = (int)Math.Ceiling(el.ActualWidth + el.Margin.Left + el.Margin.Right);
            int h = (int)Math.Ceiling(el.ActualHeight + el.Margin.Top + el.Margin.Bottom);
            RenderTargetBitmap bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(el);
            PngBitmapEncoder enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using (FileStream fs = File.Create(path)) enc.Save(fs);
        }

        // Developer aid: open the real tray menu where the pointer is, note where it landed, close it again.
        public void MenuTest(string path)
        {
            ShowTrayMenu();
            Window menu = trayMenu;
            DispatcherTimer timer = new DispatcherTimer();
            timer.Interval = TimeSpan.FromMilliseconds(900);
            timer.Tick += delegate
            {
                timer.Stop();
                System.Drawing.Point c = System.Windows.Forms.Cursor.Position;
                System.Drawing.Rectangle area = System.Windows.Forms.Screen.FromPoint(c).WorkingArea;
                File.WriteAllText(path, "pointer " + c.X + "," + c.Y + "; work area " + area + "; menu at " + menu.Left.ToString("0") + "," + menu.Top.ToString("0") +
                    " size " + menu.ActualWidth.ToString("0") + "x" + menu.ActualHeight.ToString("0") + "; visible " + menu.IsVisible + "; active " + menu.IsActive +
                    "; still open " + (trayMenu == menu));
                try { SavePng((FrameworkElement)menu.Content, path + ".png"); } catch { }
                exiting = true;
                win.Close();
            };
            timer.Start();
        }
    }

    static class Program
    {
        const string QuitSignal = "DualEcho.Quit", ShowSignal = "DualEcho.Show";

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool AllowSetForegroundWindow(int processId);

        [STAThread]
        static void Main(string[] args)
        {
            try
            {
                if (args.Length == 2 && args[0] == "--probe") { RunProbe(args[1]); return; }
                if (args.Length == 2 && args[0] == "--status") { RunStatus(args[1]); return; }
                if (args.Length == 2 && args[0] == "--icon") { Controller.WriteIcon(args[1]); return; }
                if (args.Length == 1 && args[0] == "--quit")
                {
                    // Asks the copy that is already running to close, the same way its Exit does.
                    EventWaitHandle running;
                    if (EventWaitHandle.TryOpenExisting(QuitSignal, out running)) { running.Set(); running.Dispose(); }
                    return;
                }
                // Short pauses for tidying up memory, so they can't be heard.
                System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.SustainedLowLatency;
                // Animations run at 60 frames a second, not at whatever a fast monitor asks for (180 here):
                // the window is see-through at its corners, which makes every extra frame expensive.
                System.Windows.Media.Animation.Timeline.DesiredFrameRateProperty.OverrideMetadata(
                    typeof(System.Windows.Media.Animation.Timeline), new FrameworkPropertyMetadata(60));
                string shot = args.Length == 2 && args[0] == "--shot" ? args[1] : null;
                bool first;
                using (Mutex m = new Mutex(true, "DualEcho.SingleInstance", out first))
                {
                    if (!first)
                    {
                        // Already running, most likely tucked away in the tray: opening the app again brings
                        // that copy's window back up instead of doing nothing.
                        if (args.Length == 0)
                        {
                            EventWaitHandle running;
                            if (EventWaitHandle.TryOpenExisting(ShowSignal, out running))
                            {
                                AllowSetForegroundWindow(-1);       // let the running copy come to the front
                                running.Set();
                                running.Dispose();
                            }
                        }
                        return;
                    }
                    Application app = new Application();
                    Window win;
                    using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("DualEcho.Ui.xaml"))
                        win = (Window)XamlReader.Load(s);
                    // Developer aid: "--calibrate log.txt [rounds] [seconds between] [loudness]"
                    string cal = args.Length >= 2 && args[0] == "--calibrate" ? args[1] : null;
                    bool menuTest = args.Length == 2 && args[0] == "--menutest", integrity = args.Length == 2 && args[0] == "--integrity";
                    if (menuTest || integrity) cal = args[1];
                    Controller c = new Controller(win, shot == null && cal == null);
                    if (shot != null) ScheduleShot(win, c, shot);
                    if (menuTest) { string mt = cal; win.Loaded += delegate { c.MenuTest(mt); }; }
                    else if (integrity) { string it = cal; win.Loaded += delegate { c.IntegrityTest(it); }; }
                    else
                    if (cal != null)
                    {
                        int rounds = args.Length > 2 ? int.Parse(args[2]) : 3;
                        int pause = args.Length > 3 ? int.Parse(args[3]) : 0;
                        float amp = args.Length > 4 ? float.Parse(args[4], CultureInfo.InvariantCulture) : 0.06f;
                        win.Loaded += delegate { c.CalibrateTest(cal, rounds, pause, amp); };
                    }
                    else if (shot == null)
                    {
                        EventWaitHandle quit = new EventWaitHandle(false, EventResetMode.AutoReset, QuitSignal);
                        Thread waiter = new Thread(delegate()
                        {
                            quit.WaitOne();
                            win.Dispatcher.BeginInvoke(new Action(delegate { c.Exit(); }));
                        });
                        waiter.IsBackground = true;
                        waiter.Start();
                        EventWaitHandle show = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSignal);
                        Thread shower = new Thread(delegate()
                        {
                            while (true)
                            {
                                show.WaitOne();
                                win.Dispatcher.BeginInvoke(new Action(delegate { c.ShowWindow(); }));
                            }
                        });
                        shower.IsBackground = true;
                        shower.Start();
                    }
                    if (args.Length == 2 && args[0] == "--playtest")
                    {
                        // Developer aid: play a Windows sound for a few seconds and log what the app did with it.
                        string playLog = args[1];
                        win.Loaded += delegate
                        {
                            c.Play();
                            System.Media.SoundPlayer player = new System.Media.SoundPlayer(@"C:\Windows\Media\Alarm01.wav");
                            player.PlayLooping();
                            DispatcherTimer timer = new DispatcherTimer();
                            timer.Interval = TimeSpan.FromSeconds(8);
                            timer.Tick += delegate
                            {
                                timer.Stop();
                                File.WriteAllText(playLog, c.Report());
                                player.Stop();
                                win.Close();
                            };
                            timer.Start();
                        };
                    }
                    else if (shot == null && cal == null)
                    {
                        // Started by Windows at sign-in: stay in the tray. Either way, start playing if asked to.
                        bool auto = args.Length > 0 && args[0] == "--autostart";
                        win.Loaded += delegate
                        {
                            if (auto) win.Hide();
                            if (c.AutoPlay || auto) c.Play();
                        };
                    }
                    app.Run(win);
                }
            }
            catch (Exception ex)
            {
                try { File.WriteAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "DualEcho.error.log"), ex.ToString()); } catch { }
                MessageBox.Show(ex.Message, "DualEcho could not start");
            }
        }

        // Developer aid: what every output device is doing right now (plays nothing itself).
        static void RunStatus(string path)
        {
            StringBuilder log = new StringBuilder();
            try
            {
                string def;
                List<DeviceInfo> devices = Devices.ListRender(out def);
                List<DeviceMeter> meters = new List<DeviceMeter>();
                float[] peaks = new float[devices.Count];
                foreach (DeviceInfo d in devices) meters.Add(new DeviceMeter(d.Id));
                for (int t = 0; t < 40; t++)
                {
                    for (int i = 0; i < devices.Count; i++) peaks[i] = Math.Max(peaks[i], meters[i].Peak());
                    Thread.Sleep(50);
                }
                for (int i = 0; i < devices.Count; i++)
                {
                    DeviceVolume v = new DeviceVolume(devices[i].Id);
                    log.AppendLine((devices[i].Id == def ? "* " : "  ") + devices[i].Name + ": meter " + peaks[i].ToString("0.000") + ", volume " + v.Get().ToString("0") + ", muted " + v.GetMute());
                }
            }
            catch (Exception ex) { log.AppendLine("FAILED " + ex); }
            File.WriteAllText(path, log.ToString());
        }

        // Developer aid: plays a Windows sound on the default output and reports what every device sees.
        static void RunProbe(string path)
        {
            StringBuilder log = new StringBuilder();
            try
            {
                string def;
                List<DeviceInfo> devices = Devices.ListRender(out def);
                System.Media.SoundPlayer player = new System.Media.SoundPlayer(@"C:\Windows\Media\Alarm01.wav");
                player.PlayLooping();
                Thread.Sleep(600);
                List<DeviceMeter> meters = new List<DeviceMeter>();
                float[] peaks = new float[devices.Count];
                foreach (DeviceInfo d in devices) meters.Add(new DeviceMeter(d.Id));
                for (int t = 0; t < 30; t++)
                {
                    for (int i = 0; i < devices.Count; i++) peaks[i] = Math.Max(peaks[i], meters[i].Peak());
                    Thread.Sleep(50);
                }
                for (int i = 0; i < devices.Count; i++)
                {
                    DeviceVolume v = new DeviceVolume(devices[i].Id);
                    log.AppendLine((devices[i].Id == def ? "* " : "  ") + devices[i].Name + ": meter " + peaks[i].ToString("0.000") + ", volume " + v.Get().ToString("0") + ", muted " + v.GetMute());
                }
                foreach (DeviceInfo d in devices)
                    if (peaks[devices.IndexOf(d)] > 0.001f) log.AppendLine("loopback " + d.Name + ": " + Probe.Loopback(d.Id, 1.2));
                DeviceVolume dv = new DeviceVolume(def);
                bool was = dv.GetMute();
                dv.SetMute(true);
                Thread.Sleep(300);
                foreach (DeviceInfo d in devices)
                    if (peaks[devices.IndexOf(d)] > 0.001f) log.AppendLine("default muted, loopback " + d.Name + ": " + Probe.Loopback(d.Id, 1.2));
                dv.SetMute(was);
                player.Stop();
                foreach (DeviceInfo d in devices)
                {
                    if (d.Name.IndexOf("Echo", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    DeviceVolume v = new DeviceVolume(d.Id);
                    double before = v.Get();
                    double target = before > 50 ? before - 7 : before + 7;
                    v.Set(target);
                    Thread.Sleep(400);
                    double after = v.Get();
                    v.Set(before);
                    Thread.Sleep(200);
                    log.AppendLine("volume " + d.Name + ": was " + before.ToString("0.0") + ", set " + target.ToString("0.0") + ", read " + after.ToString("0.0") + ", restored " + v.Get().ToString("0.0"));
                }
            }
            catch (Exception ex) { log.AppendLine("FAILED " + ex); }
            File.WriteAllText(path, log.ToString());
        }

        // Developer aid: "--shot file.png" starts playing, saves a picture of the window, then exits.
        static void ScheduleShot(Window win, Controller c, string path)
        {
            win.Loaded += delegate
            {
                c.StartForScreenshot();
                DispatcherTimer timer = new DispatcherTimer();
                timer.Interval = TimeSpan.FromSeconds(4);
                timer.Tick += delegate
                {
                    timer.Stop();
                    FrameworkElement root = (FrameworkElement)win.Content;
                    RenderTargetBitmap bmp = new RenderTargetBitmap((int)win.ActualWidth, (int)win.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                    bmp.Render(root);
                    PngBitmapEncoder enc = new PngBitmapEncoder();
                    enc.Frames.Add(BitmapFrame.Create(bmp));
                    using (FileStream fs = File.Create(path)) enc.Save(fs);
                    c.ShotExtras(path);
                    win.Close();
                };
                timer.Start();
            };
        }
    }
}
