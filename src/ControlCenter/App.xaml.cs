using System.Windows;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace ControlCenter;

public partial class App : Application
{
    Mutex? _single;
    Controller? _controller;
    Lighting? _lighting;
    Forms.NotifyIcon? _tray;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var tray = e.Args.Contains(StartWithWindows.TrayArgument);
        _single = new Mutex(true, @"Global\ControlCenterNative", out var first);
        // The first copy listens on these: one opens its window, the other is how the installer closes it.
        var open = new EventWaitHandle(false, EventResetMode.AutoReset, @"Global\ControlCenterNative.Open");
        if (!first) { if (!tray) open.Set(); Shutdown(); return; }
        var exit = new EventWaitHandle(false, EventResetMode.AutoReset, @"Global\ControlCenterNative.Exit");
        try
        {
            var demo = e.Args.Contains("--demo");
            IEc? driver = demo ? null : DriverEc.TryOpen();
            // At sign-in the driver may not have loaded yet.
            for (var i = 0; driver is null && !demo && tray && i < 30; i++)
            {
                Thread.Sleep(1000);
                driver = DriverEc.TryOpen();
            }
            _controller = new Controller(driver ?? new SimulatedEc());
        }
        catch (Exception error) { Fail($"Control Center couldn't talk to the laptop's controller.\n\n{error.Message}"); return; }

        // Notes which graphics modes this laptop uses, even when only the tray icon is shown.
        Task.Run(() => { try { _controller.GpuState(); } catch (Exception) { } }); // The Performance page shows any problem.

        _lighting = new(_controller);
        var window = new MainWindow(_controller, _lighting);
        void Open() { window.Show(); window.WindowState = WindowState.Normal; window.Activate(); }
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open", null, (_, _) => Open());
        menu.Items.Add("Exit", null, (_, _) => Shutdown());
        _tray = new() { Icon = TrayIcon(), Text = "Control Center", Visible = true, ContextMenuStrip = menu };
        _tray.DoubleClick += (_, _) => Open();
        window.UpdateFound += build => _tray.ShowBalloonTip(5000, "Control Center", $"Build {build} is available. Open Control Center to install it.", Forms.ToolTipIcon.Info);
        _tray.BalloonTipClicked += (_, _) => Open();
        ThreadPool.RegisterWaitForSingleObject(open, (_, _) => Dispatcher.BeginInvoke(Open), null, Timeout.Infinite, executeOnlyOnce: false);
        ThreadPool.RegisterWaitForSingleObject(exit, (_, _) => Dispatcher.BeginInvoke(() => Shutdown()), null, Timeout.Infinite, executeOnlyOnce: true);
        if (!tray) window.Show();
        void RestoreSettings()
        {
            Restore(_lighting.Reapply); // The Lighting page shows any problem.
            Restore(_controller.ReapplyPerformance, error => _tray.ShowBalloonTip(5000, "Control Center", $"Your fan curves or power limits couldn't be put back. {error}", Forms.ToolTipIcon.Warning), () => window.RefreshLocks());
        }
        RestoreSettings();
        WatchFans(window);
        SystemEvents.PowerModeChanged += (_, change) => { if (change.Mode == PowerModes.Resume) RestoreSettings(); };
        if (_controller.IsDemo) return;
        Task.Run(Updater.CleanUp);
        if (StartWithWindows.IsInstalledCopy) SetUpStartup(_controller.Folder);
    }

    static System.Drawing.Icon TrayIcon()
    {
        using var stream = GetResourceStream(new Uri("icon.ico", UriKind.Relative)).Stream;
        return new(stream, Forms.SystemInformation.SmallIconSize);
    }

    /// <summary>Runs in the tray too, so the fans answer sudden heat and learning auto keeps learning.</summary>
    void WatchFans(MainWindow window) => Task.Run(async () =>
    {
        var status = ("", (string?)null);
        for (var second = 0; ; second++)
        {
            await Task.Delay(1000);
            var changed = false;
            try { _controller!.RespondToHeat(); }
            catch (Exception) { } // Tried again a second later.
            try { if (second % 2 == 1) changed = _controller!.Learn(); }
            catch (Exception) { changed = true; } // The Performance page shows who controls the fans now.
            if ((_controller!.LearnStatus, _controller.HeatCause) is var now && now != status) (status, changed) = (now, true);
            if (changed) _ = Dispatcher.BeginInvoke(() => window.RefreshLocks());
        }
    });

    /// <summary>Puts saved settings back. The hardware can take a few seconds to be ready after signing in or waking.</summary>
    void Restore(Action work, Action<string>? failed = null, Func<Task>? then = null) => Task.Run(async () =>
    {
        for (var i = 1; i <= 4; i++)
        {
            await Task.Delay(3000);
            try { work(); break; }
            catch (Exception error) { if (i == 4) _ = Dispatcher.BeginInvoke(() => failed?.Invoke(error.Message)); }
        }
        if (then is not null) _ = Dispatcher.BeginInvoke(then);
    });

    /// <summary>Turns startup on the first time the installed app runs. The checkbox decides the rest.</summary>
    async void SetUpStartup(string folder)
    {
        var marker = Path.Combine(folder, "startup-set");
        if (File.Exists(marker)) return;
        try
        {
            File.WriteAllText(marker, ""); // Before trying, so a failure isn't repeated at every start.
            await Task.Run(StartWithWindows.TurnOn);
            _tray?.ShowBalloonTip(5000, "Control Center", "It will now start with Windows. You can turn that off on the Dashboard.", Forms.ToolTipIcon.Info);
            if (MainWindow is MainWindow window) window.StartupBox.IsChecked = true;
        }
        catch (Exception error) { MessageBox.Show($"Control Center couldn't set itself to start with Windows. You can try again on the Dashboard.\n\n{error.Message}", "Control Center"); }
    }

    void Fail(string message)
    {
        MessageBox.Show(message, "Control Center", MessageBoxButton.OK, MessageBoxImage.Warning);
        Shutdown(1);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        if (_controller is not null) DisplayProfile.Reset(); // Not when this is a second copy that is closing.
        try { _controller?.Release(); }
        catch (Exception error) { MessageBox.Show($"The fans may not be back in automatic mode. Restart the laptop to be sure.\n\n{error.Message}", "Control Center"); }
        _lighting?.Dispose();
        _controller?.Dispose();
        base.OnExit(e);
    }
}
