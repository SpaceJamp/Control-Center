using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;

namespace ControlCenter;

public partial class MainWindow : Window
{
    public const int HistoryLength = 180;

    readonly Controller _controller;
    readonly List<Sample> _history = [];
    readonly List<Change> _allChanges = [];
    readonly Dictionary<ushort, byte> _seen = [];
    readonly (Feature Feature, TextBlock Lock, FrameworkElement Panel)[] _features;
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly Lighting _lighting;
    CancellationTokenSource? _recording;
    bool _sampling, _readingRegisters, _checking;

    public MainWindow(Controller controller, Lighting lighting)
    {
        InitializeComponent();
        // At 150% scaling, a 1080p screen is only 720 units tall.
        (Width, Height) = (Math.Min(Width, SystemParameters.WorkArea.Width), Math.Min(Height, SystemParameters.WorkArea.Height));
        (_controller, _lighting) = (controller, lighting);
        Build.Text = $"Build {Updater.CurrentBuild}";
        _features =
        [
            (Feature.Mode, ModeLock, ModePanel), (Feature.Boost, BoostLock, BoostPanel), (Feature.Power, PowerLock, PowerPanel),
            (Feature.Curve, CurveLock, CurvePanel), (Feature.ChargeProfile, ProfileLock, ProfilePanel), (Feature.ChargeLimit, LimitLock, LimitPanel),
            (Feature.Keyboard, KeyboardLock, KeyboardPanel), (Feature.Lightbar, LightbarLock, LightbarPanel),
        ];
        Profiles.ItemsSource = DisplayProfile.All;
        Profiles.SelectedIndex = 0;
        SetUpLighting();
        SetUpUpdates();
        FakeButton.Visibility = controller.IsDemo ? Visibility.Visible : Visibility.Collapsed;
        ModelNow.Text = $"Model: {controller.ProjectName ?? "not recognised"} (0x{controller.ProjectId:X2}), board {controller.Board}";
        SetUpFans();
        StartupBox.IsEnabled = false;
        Closing += (_, e) => { e.Cancel = true; Hide(); };
        Loaded += async (_, _) => { await RefreshLocks(); await RefreshControls(); await RefreshGpu(); await RefreshStartup(); await LookForKeyboard(); };
        // Reads the hardware only while the window is open, to save battery.
        IsVisibleChanged += async (_, _) =>
        {
            if (!IsVisible) { _timer.Stop(); _history.Clear(); return; }
            _timer.Start();
            await Sample();
        };
        _timer.Tick += async (_, _) => await Sample();
    }

    async Task Sample()
    {
        if (_sampling) return; // A slow controller must not pile up reads.
        _sampling = true;
        try
        {
            var (s, vendor, battery) = await Task.Run(() => (ControlCenter.Sample.Read(_controller), _controller.VendorProcess, Battery.Describe()));
            _history.Add(s);
            if (_history.Count > HistoryLength) _history.RemoveAt(0);
            CpuNow.Text = $"{s.CpuTemp} °C";
            GpuNow.Text = s.GpuTemp == 0 ? "asleep" : $"{s.GpuTemp} °C";
            Fan1Now.Text = $"{s.Fan1Rpm} rpm";
            Fan2Now.Text = $"{s.Fan2Rpm} rpm";
            ModeNow.Text = $"Mode: {((s.Mode & 0x10) != 0 ? "Overboost" : (s.Mode & 0xA0) == 0xA0 ? "Balanced" : (s.Mode & 0xB0) == 0 ? "Enthusiast" : $"other (0x{s.Mode:X2})")}{((s.Mode & 0x40) != 0 ? ", fan boost on" : "")}";
            BatteryNow.Text = $"Battery: {battery}";
            TempChart.Show([.. _history.Select(h => new double[] { h.CpuTemp, h.GpuTemp })]);
            FanChart.Show([.. _history.Select(h => new double[] { h.Fan1Rpm, h.Fan2Rpm })]);
            if ((s.Mode & 0x40) == 0) { _cpuSeen.Add((s.CpuTemp, s.Fan1Percent)); _gpuSeen.Add((s.GpuTemp, s.Fan2Percent)); } // Boost isn't part of the curve.
            ShowFanNow();
            BannerText.Text = _controller.IsDemo ? "Demo mode: the laptop's driver wasn't found, so every reading here is simulated."
                : vendor is not null ? $"The original Control Center is running ({vendor}). This app won't change anything until it's closed." : "";
            Banner.Visibility = BannerText.Text == "" ? Visibility.Collapsed : Visibility.Visible;
            if (LogTab.IsSelected && LogGrid.Items.Count != _controller.Log.Length) LogGrid.ItemsSource = _controller.Log.Reverse();
            if (LiveRegisters.IsChecked == true) await ShowRegisters();
        }
        catch (Exception e) { Status.Text = $"Couldn't read the controller: {e.Message}"; }
        finally { _sampling = false; }
    }

    public async Task RefreshLocks()
    {
        await Try(null, () =>
        {
            var reasons = _features.Select(f => _controller.WhyLocked(f.Feature)).ToArray();
            int? cap1 = _controller.PowerCap(Reg.Pl1Default), cap2 = _controller.PowerCap(Reg.Pl2Default);
            var (curves, learned, learnStatus) = (_controller.CurveActive, _controller.Learned, _controller.LearnStatus);
            var (fast, heat) = (_controller.FastFans, _controller.HeatCause);
            byte pl1 = _controller.Read(Reg.Pl1), pl2 = _controller.Read(Reg.Pl2);
            Dispatcher.Invoke(() =>
            {
                foreach (var ((_, text, panel), reason) in _features.Zip(reasons))
                {
                    text.Text = reason is null ? "" : $"Locked: {reason}";
                    text.Visibility = reason is null ? Visibility.Collapsed : Visibility.Visible;
                    panel.IsEnabled = reason is null;
                }
                PowerInfo.Text = cap1 is null || cap2 is null ? "The controller doesn't report a safe maximum." : $"Now {Watts(pl1)} sustained, {Watts(pl2)} short-term. The most allowed is {cap1} W and {cap2} W.";
                if (Pl1Box.Text == "") (Pl1Box.Text, Pl2Box.Text) = ($"{(pl1 > 0 ? pl1 : cap1)}", $"{(pl2 > 0 ? pl2 : cap2)}");
                ShowFanControl(curves, learned, learnStatus);
                FastFansBox.IsChecked = fast;
                HeatNow.Text = $"The {heat} heated up suddenly, so the fans are at full speed.";
                HeatNow.Visibility = heat is null ? Visibility.Collapsed : Visibility.Visible;
                RestoreButton.IsEnabled = _controller.HasOriginals;
            });
        });
    }

    // The controller holds 0 until something sets a limit.
    static string Watts(byte limit) => limit == 0 ? "the laptop's default" : $"{limit} W";

    /// <summary>Runs controller work off the UI thread and shows how it went.</summary>
    async Task<bool> Try(string? done, Action work)
    {
        try
        {
            await Task.Run(work);
            if (done is not null) Status.Text = done;
            return true;
        }
        catch (Exception e) { Status.Text = e.Message; return false; }
    }

    async void Change(string done, Action work)
    {
        Status.Text = "Working...";
        await Try(done, work);
        await RefreshLocks();
    }

    async Task RefreshGpu()
    {
        try
        {
            var (current, hybrid, dgpu) = await Task.Run(_controller.GpuState);
            GpuInfo.Text = $"Set to {(current is GpuMode.Hybrid ? "hybrid: the built-in screen uses the integrated GPU, and the NVIDIA GPU helps when needed" : current is GpuMode.DGpu ? "dGPU only: the NVIDIA GPU drives the built-in screen" : "a mode this app doesn't know")}. A change takes effect when you restart.";
            GpuLock.Text = (current is GpuMode.Hybrid ? dgpu : hybrid) is { } reason ? $"Locked: {reason}" : "";
            HybridButton.IsEnabled = hybrid is null && current is not GpuMode.Hybrid;
            DGpuButton.IsEnabled = dgpu is null && current is not GpuMode.DGpu;
        }
        catch (Exception e)
        {
            (GpuInfo.Text, GpuLock.Text) = ("", $"Locked: {e.Message}");
            HybridButton.IsEnabled = DGpuButton.IsEnabled = false;
        }
        GpuLock.Visibility = GpuLock.Text == "" ? Visibility.Collapsed : Visibility.Visible;
    }

    async void CheckGpu(object sender, RoutedEventArgs e) => await RefreshGpu();
    void SetHybrid(object sender, RoutedEventArgs e) => SetGpu(GpuMode.Hybrid, "hybrid");
    void SetDGpu(object sender, RoutedEventArgs e) => SetGpu(GpuMode.DGpu, "dGPU only");

    async void SetGpu(GpuMode mode, string name)
    {
        var answer = MessageBox.Show(this, $"Switch to {name} at the next restart?\n\nThis changes a firmware setting, so turning the laptop off won't undo it. If the screen stays black afterwards, change the graphics mode back in the BIOS.\n\nIf the drive uses BitLocker, have its recovery key to hand.",
            "Graphics mode", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
        if (answer != MessageBoxResult.OK) return;
        await Try($"Graphics mode set to {name}. Save your work, then restart Windows.", () => _controller.SetGpuMode(mode));
        await RefreshGpu();
    }

    async Task RefreshStartup()
    {
        var on = false;
        await Try(null, () => on = StartWithWindows.IsOn);
        StartupBox.IsChecked = on;
        StartupBox.IsEnabled = on || !_controller.IsDemo && StartWithWindows.IsInstalledCopy;
    }

    async void SetStartup(object sender, RoutedEventArgs e)
    {
        var on = StartupBox.IsChecked == true;
        StartupBox.IsEnabled = false;
        await Try(on ? "Control Center will start with Windows, in the tray." : "Control Center won't start with Windows.", on ? StartWithWindows.TurnOn : StartWithWindows.TurnOff);
        await RefreshStartup();
    }

    static byte TagOf(object sender) => byte.Parse((string)((FrameworkElement)sender).Tag);

    void SetMode(object sender, RoutedEventArgs e) { var v = TagOf(sender); Change("Performance mode changed.", () => _controller.Apply(Feature.Mode, w => w.Set(Reg.FanMode, v, 0xB0))); }
    void SetBoost(object sender, RoutedEventArgs e) { var v = TagOf(sender); Change(v == 0 ? "Fan boost is off." : "Fans are at full speed.", () => _controller.SetFanBoost(v != 0)); }
    void SetFastFans(object sender, RoutedEventArgs e) { var on = FastFansBox.IsChecked == true; Change(on ? "The fans will answer sudden heat at once." : "The fans will speed up gradually.", () => _controller.FastFans = on); }
    void SetProfile(object sender, RoutedEventArgs e) { var v = TagOf(sender); Change("Charging profile changed.", () => _controller.Apply(Feature.ChargeProfile, w => w.Set(Reg.ChargeProfile, v, 0x30))); }
    void SetLimit(object sender, RoutedEventArgs e) { var v = (byte)LimitSlider.Value; Change($"Charging will stop at {v}%.", () => _controller.Apply(Feature.ChargeLimit, w => w.Set(Reg.ChargeLimit, v, 0x7F))); }

    void SetPower(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(Pl1Box.Text, out var pl1) || !int.TryParse(Pl2Box.Text, out var pl2)) { Status.Text = "Enter whole numbers of watts."; return; }
        Change("Power limits changed.", () => _controller.SetPowerLimits(pl1, pl2));
    }

    void OriginalPower(object sender, RoutedEventArgs e) { (Pl1Box.Text, Pl2Box.Text) = ("", ""); Change("The original power limits are back.", _controller.OriginalPowerLimits); }

    void SetKeyboard(object sender, RoutedEventArgs e)
    {
        // The controller treats all-zero as "restore the default colour", so the darkest colour is 1,1,1.
        byte Level(int shift) => (byte)((KeyboardColor.Color >> shift & 0xFF) * 50 / 255);
        byte r = Level(16), g = Level(8), b = Level(0);
        if ((r | g | b) == 0) r = g = b = 1;
        var level = (byte)((int)KeyboardBrightness.Value << 5 | 0x10);
        Change("Keyboard changed.", () => _controller.Apply(Feature.Keyboard, w =>
        {
            w.Set(Reg.KeyboardRed, r); w.Set(Reg.KeyboardGreen, g); w.Set(Reg.KeyboardBlue, b);
            w.Set(Reg.Trigger, 0x20, 0x20, readBack: false);
            w.Set(Reg.KeyboardStatus, level, 0xF2, readBack: false);
        }));
    }

    void SetDisplay(object sender, RoutedEventArgs e) { var p = (DisplayProfile)Profiles.SelectedItem; Change($"{p.Name} colours are on.", p.Apply); }
    void ResetDisplay(object sender, RoutedEventArgs e) => Change("Colours are back to normal.", DisplayProfile.Reset);

    async void RunChecks(object sender, RoutedEventArgs e)
    {
        Status.Text = "Checking...";
        Sample[] history = [.. _history];
        List<Check> checks = [];
        if (!await Try(null, () => checks = Diagnostics.Run(_controller, history, _lighting.KeyboardStatus()))) return;
        Checks.ItemsSource = checks.OrderByDescending(c => c.Result);
        int faults = checks.Count(c => c.Result == Result.Fault), warnings = checks.Count(c => c.Result == Result.Warning);
        Status.Text = $"{faults} {(faults == 1 ? "fault" : "faults")}, {warnings} {(warnings == 1 ? "warning" : "warnings")}.";
    }

    async void SaveReport(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Filter = "Text file|*.txt", FileName = $"control-center-report-{DateTime.Now:yyyyMMdd-HHmm}.txt" };
        if (dialog.ShowDialog(this) != true) return;
        Sample[] history = [.. _history];
        Change[] changes = [.. _allChanges];
        await Try($"Report saved to {dialog.FileName}", () => File.WriteAllText(dialog.FileName, Diagnostics.Report(_controller, history, changes, _lighting.KeyboardStatus())));
    }

    void Restore(object sender, RoutedEventArgs e) => Change("Original values restored.", () => { _controller.RestoreOriginals(); _lighting.ForgetLightbar(); });

    async void AutoCheck(object sender, RoutedEventArgs e)
    {
        if (_checking) { _controller.StopCheck(); return; }
        _checking = true;
        CheckButton.Content = "Stop";
        RecordButton.IsEnabled = false;
        RecordStatus.Text = "Checking. Every value is put back as it goes...";
        int works = 0, tried = 0;
        void Show(string name, bool ok, string detail)
        {
            if (Controls.ItemsSource is not List<ControlRow> rows || !rows.Any(r => r.Name == name)) return; // Hidden, because this laptop doesn't have it.
            tried++;
            if (ok) works++;
            Controls.ItemsSource = rows.Select(r => r.Name == name ? r with { Result = detail } : r).ToList();
        }
        var error = await Task.Run(() =>
        {
            try
            {
                _controller.AutoCheck(result => Dispatcher.BeginInvoke(() => Show(result.Feature.Title, result.Works, result.Detail)));
                return null;
            }
            catch (OperationCanceledException) { return "Stopped. The old values are back."; }
            catch (InvalidOperationException problem) { return problem.Message; }
            catch (Exception problem) { return $"The check failed and a value may not be back to normal. Use Health > Restore original values. {problem.Message}"; }
        });
        if (error is null && await Task.Run(_lighting.CheckKeyboard) is { } keyboard)
        {
            Show(UsbKeyboard, keyboard.Works, keyboard.Detail);
            _controller.Note($"Automatic check, {UsbKeyboard}: {keyboard.Detail}");
        }
        _checking = false;
        CheckButton.Content = "Check automatically";
        RecordButton.IsEnabled = true;
        RecordStatus.Text = error ?? $"Done. {works} of {tried} controls confirmed, and the old values are back. You can save the report now.";
        await RefreshLocks();
    }

    sealed record ControlRow(string Name, string Change, string Result);

    const string UsbKeyboard = "RGB keyboard";

    async Task RefreshControls()
    {
        if (_checking) return; // The results are being filled in.
        List<ControlRow> rows = [];
        await Try(null, () =>
        {
            var keyboard = _lighting.KeyboardStatus();
            foreach (var f in Feature.All.Where(f => keyboard is null || f != Feature.Keyboard || _controller.IsSupported(f)))
                rows.Add(new(f.Title, char.ToUpper(f.HowToConfirm[0]) + f.HowToConfirm[1..], _controller.WhyLocked(f) is null ? (f == Feature.Lightbar && _lighting.LightbarStatus is { } now ? $"Confirmed. {now}" : "Confirmed") : _controller.IsSupported(f) ? "Not yet" : "Not on this laptop"));
            if (keyboard is not null) rows.Add(new(UsbKeyboard, "Change the keyboard on the Lighting page", keyboard));
            string gpu;
            try { var (_, hybrid, dgpu) = _controller.GpuState(); gpu = hybrid is null && dgpu is null ? "Confirmed" : "Not yet"; }
            catch (InvalidOperationException) { gpu = "Not on this laptop"; }
            rows.Add(new("Graphics mode", "Switch once in the original app or the BIOS (needs a restart)", gpu));
        });
        Controls.ItemsSource = rows;
    }

    async void Record(object sender, RoutedEventArgs e)
    {
        if (_recording is not null) { _recording.Cancel(); return; }
        var stop = _recording = new CancellationTokenSource();
        var recorder = new Recorder(_controller);
        var shown = new ObservableCollection<Change>();
        Changes.ItemsSource = shown;
        RecordButton.Content = "Stop";
        CheckButton.IsEnabled = false;
        RecordStatus.Text = "Learning which registers move on their own. Don't change anything yet...";
        var confirmed = new List<Feature>();
        await Try(null, () =>
        {
            recorder.Baseline();
            var hint = _controller.IsDemo || _controller.VendorProcess is not null ? "" : " The original Control Center isn't running, so open it first unless the laptop has keys for these.";
            Dispatcher.Invoke(() => { RecordStatus.Text = $"Ready. Make each change below, then press Stop.{hint}"; FakeButton.IsEnabled = true; });
            while (!stop.IsCancellationRequested)
            {
                var found = recorder.Poll();
                if (found.Count > 0)
                {
                    var unlocked = _controller.ConfirmAll(found);
                    confirmed.AddRange(unlocked);
                    Dispatcher.Invoke(() =>
                    {
                        _allChanges.AddRange(found);
                        foreach (var change in found) shown.Insert(0, change);
                        if (unlocked.Count > 0) _ = RefreshControls();
                    });
                }
                stop.Token.WaitHandle.WaitOne(300);
            }
        });
        _recording = null;
        RecordButton.Content = "Record instead";
        CheckButton.IsEnabled = true;
        FakeButton.IsEnabled = false;
        RecordStatus.Text = confirmed.Count == 0 ? "Stopped. Nothing new was confirmed. Save the report to see what changed." : $"Stopped. Newly confirmed: {string.Join(", ", confirmed)}. You can save the report now.";
        await RefreshControls();
        await RefreshLocks();
        await RefreshGpu();
    }

    void FakeChanges(object sender, RoutedEventArgs e) => _controller.SimulateChanges();

    async void ReadRegisters(object sender, RoutedEventArgs e) => await ShowRegisters();

    async Task ShowRegisters()
    {
        if (_readingRegisters) return;
        _readingRegisters = true;
        var named = NamedOnly.IsChecked == true;
        List<Change> rows = [];
        await Try(null, () =>
        {
            foreach (var address in Reg.Scannable.Where(a => !named || Reg.NameOf(a) != ""))
            {
                var value = _controller.Read(address);
                rows.Add(new(address, _seen.GetValueOrDefault(address, value), value, DateTime.Now));
                _seen[address] = value;
            }
        });
        Registers.ItemsSource = rows;
        _readingRegisters = false;
    }
}
