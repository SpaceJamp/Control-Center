using System.Windows;
using Forms = System.Windows.Forms;

namespace ControlCenter;

public partial class App : Application
{
    Mutex? _single;
    Controller? _controller;
    Forms.NotifyIcon? _tray;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var tray = e.Args.Contains(StartWithWindows.TrayArgument);
        _single = new Mutex(true, @"Global\ControlCenterNative", out var first);
        if (!first) { Fail("Control Center is already running. Look for it in the tray."); return; }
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

        var window = new MainWindow(_controller);
        void Open() { window.Show(); window.WindowState = WindowState.Normal; window.Activate(); }
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open", null, (_, _) => Open());
        menu.Items.Add("Exit", null, (_, _) => Shutdown());
        _tray = new() { Icon = System.Drawing.SystemIcons.Application, Text = "Control Center", Visible = true, ContextMenuStrip = menu };
        _tray.DoubleClick += (_, _) => Open();
        if (!tray) window.Show();
        if (!_controller.IsDemo) SetUpStartup(_controller.Folder);
    }

    /// <summary>Turns startup on the first time the app runs on a real laptop, and keeps the startup copy current. The checkbox decides the rest.</summary>
    async void SetUpStartup(string folder)
    {
        var marker = Path.Combine(folder, "startup-set");
        var first = !File.Exists(marker);
        try
        {
            File.WriteAllText(marker, ""); // Before trying, so a failure isn't repeated at every start.
            var changed = await Task.Run(() =>
            {
                if (!first && (StartWithWindows.IsInstalledCopy || !StartWithWindows.IsOn)) return false;
                StartWithWindows.TurnOn();
                return true;
            });
            if (!changed) return;
            _tray?.ShowBalloonTip(5000, "Control Center", first ? "It will now start with Windows. You can turn that off on the Dashboard." : "The copy that starts with Windows is now this version.", Forms.ToolTipIcon.Info);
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
        DisplayProfile.Reset();
        try { _controller?.Release(); }
        catch (Exception error) { MessageBox.Show($"The fans may not be back in automatic mode. Restart the laptop to be sure.\n\n{error.Message}", "Control Center"); }
        _controller?.Dispose();
        base.OnExit(e);
    }
}
