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
        if (_controller.IsDemo) return;
        Task.Run(Updater.CleanUp);
        RestoreLighting();
        SystemEvents.PowerModeChanged += (_, change) => { if (change.Mode == PowerModes.Resume) RestoreLighting(); };
        if (StartWithWindows.IsInstalledCopy) SetUpStartup(_controller.Folder);
    }

    static System.Drawing.Icon TrayIcon()
    {
        using var stream = GetResourceStream(new Uri("icon.ico", UriKind.Relative)).Stream;
        return new(stream, Forms.SystemInformation.SmallIconSize);
    }

    /// <summary>The USB keyboard can take a few seconds to appear after signing in or waking.</summary>
    void RestoreLighting() => Task.Run(async () =>
    {
        for (var i = 0; i < 4; i++)
        {
            await Task.Delay(3000);
            try { _lighting!.Reapply(); return; }
            catch (Exception) { } // The Lighting page shows any problem.
        }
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
