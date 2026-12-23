using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;

namespace ControlCenter;

public partial class MainWindow
{
    List<FanPoint> _cpuCurve = FanCurve.Default, _gpuCurve = FanCurve.Default;
    bool _showingFans;
    FanProfile? _shownLearned;
    // Where the fans have been since the current mode took over.
    readonly HashSet<(int Temperature, int Percent)> _cpuSeen = [], _gpuSeen = [];
    (bool Curves, bool Learning)? _fanMode;

    void SetUpFans()
    {
        FanNames.ItemsSource = _controller.FanProfileNames;
        ShowFans(_controller.SavedFans ?? FanProfile.Presets[FanProfile.Balanced]);
        var learned = _controller.Learned;
        if (learned.On) _shownLearned = _controller.SavedFans;
        LearnTarget.ValueChanged += (_, _) => LearnText.Text = $"Aim for {LearnTarget.Value:0} °C or less";
        LearnTarget.Value = learned.Fans?.Target ?? 75;
        FanGraph.Changed += () =>
        {
            List<FanPoint> points = [.. FanGraph.Points];
            if (GpuFan.IsChecked != true || SameCurve.IsChecked == true) _cpuCurve = points;
            if (GpuFan.IsChecked == true || SameCurve.IsChecked == true) _gpuCurve = points;
            DrawFans();
        };
        FanGraph.Picked += DrawFans;
        CpuFan.Checked += (_, _) => DrawFans();
        GpuFan.Checked += (_, _) => DrawFans();
        SameCurve.Checked += (_, _) => { if (_showingFans) return; if (GpuFan.IsChecked == true) _cpuCurve = _gpuCurve; else _gpuCurve = _cpuCurve; DrawFans(); };
        FanGap.ValueChanged += (_, _) => DrawFans();
        foreach (var box in new[] { PointTemperature, PointSpeed })
        {
            box.LostKeyboardFocus += (_, _) => TypePoint();
            box.KeyDown += (_, e) => { if (e.Key == Key.Enter) TypePoint(); };
        }
    }

    FanProfile EditedFans => new(_cpuCurve, _gpuCurve, (int)FanGap.Value);

    void ShowFans(FanProfile profile)
    {
        _showingFans = true;
        (_cpuCurve, _gpuCurve, FanGap.Value) = (profile.Cpu, profile.Gpu, profile.Gap);
        SameCurve.IsChecked = profile.Cpu.Select(p => (p.Temperature, p.Percent)).SequenceEqual(profile.Gpu.Select(p => (p.Temperature, p.Percent)));
        _showingFans = false;
        DrawFans();
    }

    void DrawFans()
    {
        var gpu = GpuFan.IsChecked == true;
        FanGraph.Show(gpu ? 1 : 0, gpu ? _gpuCurve : _cpuCurve, gpu ? _cpuCurve : _gpuCurve, _fanMode is { Curves: true }, _shownLearned is null ? null : FanLearner.Start.Cpu);
        ShowFanNow();
        var point = FanGraph.Points[FanGraph.Selected];
        (PointTemperature.Text, PointSpeed.Text) = ($"{point.Temperature}", $"{point.Percent}");
        PointTemperature.IsEnabled = RemovePointButton.IsEnabled = FanGraph.Selected > 0; // The first point always starts at 0 °C.
        AddPointButton.IsEnabled = FanGraph.Points.Count < FanCurve.MaxPoints;
        GapText.Text = FanGap.Value == 0 ? "Slow down as soon as it cools" : $"Slow down after cooling by {FanGap.Value:0} °C";
        FanProblem.Text = EditedFans.Problem ?? "";
        FanProblem.Visibility = FanProblem.Text == "" ? Visibility.Collapsed : Visibility.Visible;
        ApplyCurvesButton.IsEnabled = FanProblem.Text == "";
    }

    void ShowFanNow()
    {
        if (_history.Count == 0) return;
        var now = _history[^1];
        if (GpuFan.IsChecked == true) FanGraph.ShowNow(now.GpuTemp, now.Fan2Percent, _gpuSeen); else FanGraph.ShowNow(now.CpuTemp, now.Fan1Percent, _cpuSeen);
    }

    void TypePoint()
    {
        var point = FanGraph.Points[FanGraph.Selected];
        if (!int.TryParse(PointTemperature.Text, out var temperature) || !int.TryParse(PointSpeed.Text, out var speed)) { DrawFans(); Status.Text = "Enter whole numbers."; }
        else if (temperature != point.Temperature || speed != point.Percent) FanGraph.MoveSelected(temperature, speed);
    }

    void AddPoint(object sender, RoutedEventArgs e) => FanGraph.AddPoint();
    void RemovePoint(object sender, RoutedEventArgs e) => FanGraph.RemoveSelected();

    void ShowFanControl(bool curves, (LearnedFans? Fans, bool On) learned, string learnStatus)
    {
        if (_fanMode != (curves, learned.On)) { _fanMode = (curves, learned.On); _cpuSeen.Clear(); _gpuSeen.Clear(); DrawFans(); }
        CurveNow.Text = !curves ? "Now: the laptop controls the fans. The dots on the graph show what it does. The faint curve isn't in use."
            : learned.On ? $"Now: learning auto controls the fans. It has adjusted itself {learned.Fans!.Changes} {(learned.Fans.Changes == 1 ? "time" : "times")}, and comes back after a restart or sleep.\n{learnStatus}\nThe dashed line on the graph is where it started."
            : "Now: your curves control the fans. They come back after a restart or sleep.";
        if (!curves || !learned.On) { _shownLearned = null; return; }
        // Follow what it learns in the graph, unless the user is editing a curve there.
        if (_shownLearned is { } shown && (!ReferenceEquals(shown.Cpu, _cpuCurve) || !ReferenceEquals(shown.Gpu, _gpuCurve))) return;
        if (_shownLearned != learned.Fans!.Fans) ShowFans(_shownLearned = learned.Fans.Fans);
    }

    void UseLearning(object sender, RoutedEventArgs e) => StartLearning("Learning auto is on.", startOver: false);
    void RestartLearning(object sender, RoutedEventArgs e) => StartLearning("Learning auto has started over.", startOver: true);
    void StartLearning(string done, bool startOver) { var target = (int)LearnTarget.Value; _shownLearned = null; Change(done, () => _controller.StartLearning(target, startOver)); }

    void SetCurve(object sender, RoutedEventArgs e) { var fans = EditedFans; Change("Fan curves applied.", () => _controller.ApplyFanCurves(fans)); }
    void AutoFans(object sender, RoutedEventArgs e) => Change("The laptop controls the fans again.", _controller.AutomaticFans);

    async void LoadFans(object sender, RoutedEventArgs e)
    {
        var name = FanNames.Text.Trim();
        FanProfile? profile = null;
        if (await Try($"Loaded \"{name}\". Nothing changes until you press Apply curves.", () => profile = _controller.FanProfileNamed(name))) ShowFans(profile!);
    }

    void SaveFans(object sender, RoutedEventArgs e) { var fans = EditedFans; ChangeProfiles("Saved", name => _controller.SaveFanProfile(name, fans)); }
    void DeleteFans(object sender, RoutedEventArgs e) => ChangeProfiles("Deleted", _controller.DeleteFanProfile);

    async void ChangeProfiles(string done, Action<string> work)
    {
        var name = FanNames.Text.Trim();
        string[] names = [];
        if (!await Try($"{done} \"{name}\".", () => { work(name); names = _controller.FanProfileNames; })) return;
        FanNames.ItemsSource = names;
        FanNames.Text = names.Contains(name) ? name : "";
    }

    async void ImportCurve(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "Vendor fan table|*.json", Title = "Open a file from the UserFanTables folder" };
        if (dialog.ShowDialog(this) != true) return;
        (List<FanPoint> Cpu, List<FanPoint> Gpu) curves = ([], []);
        if (!await Try(null, () => curves = FanCurve.Import(File.ReadAllText(dialog.FileName)))) return;
        if (curves.Cpu.Count == 0) { Status.Text = "That file has no CPU fan curve."; return; }
        // Laptops without a second heat source ship an empty GPU table.
        var gpu = FanCurve.Problem(curves.Gpu) is null ? curves.Gpu : curves.Cpu;
        ShowFans(new(curves.Cpu, gpu, (int)FanGap.Value));
        Status.Text = gpu == curves.Cpu ? "Loaded. The file has no usable GPU curve, so both fans follow the CPU one." : "Loaded. Nothing changes until you press Apply curves.";
    }
}
