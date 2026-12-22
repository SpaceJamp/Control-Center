using System.Windows;
using System.Windows.Threading;

namespace ControlCenter;

public partial class MainWindow
{
    readonly DispatcherTimer _updateTimer = new() { Interval = TimeSpan.FromSeconds(20) };
    Update? _update;

    /// <summary>Raised once for each new build, so the tray can mention it.</summary>
    public event Action<int>? UpdateFound;

    void SetUpUpdates()
    {
        _updateTimer.Tick += async (_, _) => { _updateTimer.Interval = TimeSpan.FromHours(24); await CheckForUpdate(quiet: true); };
        if (!_controller.IsDemo) _updateTimer.Start();
    }

    async Task CheckForUpdate(bool quiet)
    {
        try
        {
            var found = await Updater.Check();
            var isNew = found is not null && found.Build != _update?.Build;
            _update = found;
            UpdateButton.Content = found is null ? "Check for updates" : $"Install build {found.Build}";
            if (!quiet) Status.Text = found is null ? "You have the latest build." : $"Build {found.Build} is ready to install.";
            if (isNew && quiet) UpdateFound?.Invoke(found!.Build);
        }
        catch (Exception e) { if (!quiet) Status.Text = $"Couldn't check for updates. {e.Message}"; } // Often just offline.
    }

    async void CheckOrInstallUpdate(object sender, RoutedEventArgs e)
    {
        UpdateButton.IsEnabled = false;
        try
        {
            if (_update is null) { Status.Text = "Checking for updates..."; await CheckForUpdate(quiet: false); return; }
            var build = _update.Build;
            await Updater.Install(_update, tray: !IsVisible, new Progress<int>(p => Status.Text = $"Downloading build {build}: {p}%"));
            Status.Text = $"Installing build {build}. The app will close and open again.";
        }
        catch (Exception problem) { Status.Text = $"The update wasn't installed. {problem.Message}"; }
        finally { UpdateButton.IsEnabled = true; }
    }
}
