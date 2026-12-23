using System.Security.Cryptography;
using System.Text.Json;
using ControlCenter;

// Run with: dotnet run --project tests [path to the vendor's UserFanTables folder] [path to dist]
var failed = 0;
void Test(string name, Action body)
{
    try { body(); Console.WriteLine($"ok    {name}"); }
    catch (Exception e) { failed++; Console.WriteLine($"FAIL  {name}: {e.Message}"); }
}
void True(bool condition, string what) { if (!condition) throw new Exception(what); }
void Throws(Action action, string expected)
{
    try { action(); } catch (Exception e) { True(e.Message.Contains(expected), $"wrong error: {e.Message}"); return; }
    throw new Exception($"expected an error containing \"{expected}\"");
}

var root = Directory.CreateTempSubdirectory("cc-tests").FullName;
var next = 0;
string? vendor = null;
Controller Make(SimulatedEc ec, string? folder = null) => new(ec, folder ?? Path.Combine(root, $"{next++}"), () => vendor);
Change Flip(ushort address, byte mask) => new(address, 0, mask, DateTime.Now);
Controller Unlocked(SimulatedEc ec, string? folder = null)
{
    var c = Make(ec, folder);
    foreach (var f in Feature.All) c.Confirm(f, [Flip(f.Proof[0].Address, f.Proof[0].Mask)]);
    return c;
}

Test("every control starts locked", () =>
{
    var c = Make(new());
    True(Feature.All.All(f => c.WhyLocked(f) is not null), "something was unlocked");
    Throws(() => c.Apply(Feature.Boost, w => w.Set(Reg.FanMode, 0x40, 0x40)), "Not confirmed");
    True(c.Log.Length == 0, "wrote something");
});
Test("confirming needs the feature's own bits to change", () =>
{
    var c = Make(new());
    Throws(() => c.Confirm(Feature.Boost, [Flip(Reg.CpuTemp, 0xFF)]), "stays locked");
    Throws(() => c.Confirm(Feature.Boost, [Flip(Reg.FanMode, 0x10)]), "stays locked");
    c.Confirm(Feature.Boost, [Flip(Reg.FanMode, 0x40)]);
    True(c.WhyLocked(Feature.Boost) is null, "still locked");
    True(c.WhyLocked(Feature.Mode) is not null, "unlocked its neighbour");
});
Test("unknown models and unsupported features stay locked", () =>
{
    var unknown = new SimulatedEc(); unknown.Write(Reg.ProjectId, 0x77);
    True(Unlocked(unknown).WhyLocked(Feature.Mode)!.Contains("isn't recognised"), "unknown model unlocked");
    var noCurve = new SimulatedEc(); noCurve.Write(Reg.Support6, 0);
    True(Unlocked(noCurve).WhyLocked(Feature.Curve)!.Contains("support"), "unsupported curve unlocked");
});
Test("nothing is written while the original app runs", () =>
{
    var c = Unlocked(new());
    vendor = "GCUService";
    try { Throws(() => c.Apply(Feature.Boost, w => w.Set(Reg.FanMode, 0x40, 0x40)), "original Control Center is running"); Throws(c.RestoreOriginals, "original Control Center is running"); }
    finally { vendor = null; }
    True(c.Read(Reg.FanMode) == 0, "wrote anyway");
});
Test("a feature can't write another feature's bits", () =>
{
    var c = Unlocked(new());
    Throws(() => c.Apply(Feature.Boost, w => w.Set(Reg.FanMode, 0x10, 0x10)), "isn't allowed");
    Throws(() => c.Apply(Feature.Boost, w => w.Set(0x782, 1)), "isn't allowed");
});
Test("a write the controller ignores is reported", () =>
{
    var ec = new SimulatedEc(); var c = Unlocked(ec); ec.IgnoreWrites = true;
    Throws(() => c.Apply(Feature.Boost, w => w.Set(Reg.FanMode, 0x40, 0x40)), "didn't accept");
});
Test("originals survive a restart and are restored exactly", () =>
{
    var ec = new SimulatedEc(); var folder = Path.Combine(root, "restore");
    ec.Write(Reg.ChargeProfile, 0x4F); ec.Write(Reg.CpuTable + 3, 77); ec.Write(Reg.FanTableEnable, 0x05);
    var before = Reg.Scannable.Where(a => a is not (Reg.CpuTemp or Reg.GpuTemp or Reg.Fan1Duty or Reg.Fan2Duty or Reg.Trigger or (>= 0x464 and <= 0x46D))).ToDictionary(a => a, ec.Read);
    var c = Unlocked(ec, folder);
    c.Apply(Feature.ChargeProfile, w => w.Set(Reg.ChargeProfile, 0x20, 0x30));
    True(ec.Read(Reg.ChargeProfile) == 0x6F, "touched bits outside the mask");
    c.ApplyFanCurves(FanProfile.Presets["Balanced"]);
    c.SetPowerLimits(20, 30);
    var restarted = Make(ec, folder);
    True(restarted.HasOriginals, "originals were lost");
    restarted.RestoreOriginals();
    foreach (var (address, value) in before) True(ec.Read(address) == value, $"0x{address:X3} is {ec.Read(address):X2}, was {value:X2}");
});
Test("restoring the keyboard sends the apply bit", () =>
{
    var ec = new SimulatedEc(); ec.Write(Reg.KeyboardStatus, 0x60); var c = Unlocked(ec);
    c.Apply(Feature.Keyboard, w => w.Set(Reg.KeyboardStatus, 0x30, 0xF2, readBack: false));
    c.RestoreOriginals();
    True(ec.Read(Reg.KeyboardStatus) == 0x70, $"wrote {ec.Read(Reg.KeyboardStatus):X2}");
});
Test("a damaged settings file locks everything instead of stopping the app", () =>
{
    var folder = Path.Combine(root, "damaged");
    Unlocked(new(), folder);
    File.WriteAllText(Directory.GetFiles(folder, "*.json").Single(), "{\"Confirmed\": [");
    True(Feature.All.All(f => Make(new(), folder).WhyLocked(f) is not null), "something stayed unlocked");
    True(Directory.GetFiles(folder, "*.damaged").Length == 1, "didn't keep the damaged file");
});
Test("power limits stay within the controller's defaults", () =>
{
    var c = Unlocked(new());
    Throws(() => c.SetPowerLimits(46, 60), "Use 5-45"); Throws(() => c.SetPowerLimits(30, 61), "Use 5-45"); Throws(() => c.SetPowerLimits(40, 30), "Use 5-45");
    c.SetPowerLimits(45, 60);
    var none = new SimulatedEc(); none.Write(Reg.Pl1Default, 0);
    Throws(() => Unlocked(none).SetPowerLimits(20, 30), "no safe maximum");
});
Test("unsafe fan curves are refused", () =>
{
    List<FanPoint> P(params int[] v) => [.. v.Chunk(2).Select(x => new FanPoint { Temperature = x[0], Percent = x[1] })];
    True(FanCurve.Problem(FanCurve.Default) is null, "default refused");
    foreach (var bad in new[] { P(), P(0, 0), P(10, 50), P(0, 20, 60, 10, 85, 80), P(0, 0, 50, 24, 85, 60), P(0, 0, 70, 30, 85, 59), P(0, 50, 0, 60), P(0, 0, 50, 101) })
        True(FanCurve.Problem(bad) is not null, "accepted " + string.Join(" ", bad.Select(p => $"{p.Temperature}:{p.Percent}")));
});
Test("fan tables have no gaps and end at full speed", () =>
{
    foreach (var count in new[] { 1, 9, 12 })
    {
        List<FanPoint> curve = count == 9 ? FanCurve.Default : [.. Enumerable.Range(0, count).Select(i => new FanPoint { Temperature = i * 7, Percent = count == 1 ? 60 : 30 + i * 6 })];
        var t = FanCurve.ToTable(curve);
        True(t.Length == 48 && t[16] == 0, "bad start");
        for (var i = 1; i < 16; i++) { True(t[16 + i] == t[i - 1], $"gap at zone {i}"); True(t[i] > t[i - 1], $"zone {i} is empty"); True(t[32 + i] >= t[32 + i - 1], $"slows at zone {i}"); }
        var hot = Enumerable.Range(0, 16).First(i => t[i] > FanCurve.FullSpeedAt);
        True(t[32 + hot] == 200 && hot <= 12, "not flat out when hot");
        True(t[32] >= 1, "wrote a duty of 0");
    }
});
Test("built-in fan profiles are safe, and a gap only delays slowing down", () =>
{
    foreach (var (name, profile) in FanProfile.Presets)
    {
        True(profile.Problem is null, $"{name}: {profile.Problem}");
        byte[] plain = FanCurve.ToTable(profile.Cpu), gap = FanCurve.ToTable(profile.Cpu, FanProfile.MaxGap);
        for (var i = 0; i < 16; i++)
        {
            True(gap[i] == plain[i] && gap[32 + i] == plain[32 + i], "the gap changed when the fan speeds up");
            True(gap[16 + i] <= plain[16 + i] && (i == 0 || gap[16 + i] > gap[15 + i]), $"bad step-down at zone {i}");
        }
    }
    True(new FanProfile(FanCurve.Default, FanCurve.Default, 11).Problem is not null, "accepted a gap of 11");
    var steep = FanCurve.ToTable([.. Enumerable.Range(0, 12).Select(i => new FanPoint { Temperature = i, Percent = 60 })], FanProfile.MaxGap);
    for (var i = 1; i < 16; i++) True(steep[16 + i] > steep[15 + i], "step-down temperatures out of order");
});
Test("dragging a fan point always leaves an ordered curve", () =>
{
    var random = new Random(1); var curve = FanCurve.Default;
    for (var n = 0; n < 5000; n++)
    {
        curve = random.Next(4) == 0 ? FanCurve.Add(curve, random.Next(-5, 110), random.Next(101)) ?? curve : FanCurve.Move(curve, random.Next(curve.Count), random.Next(-20, 130), random.Next(-20, 130));
        if (curve.Count == FanCurve.MaxPoints && random.Next(3) == 0) curve.RemoveAt(random.Next(1, curve.Count));
        // Only being too slow when hot may be left for the user to fix.
        True(FanCurve.Problem(curve) is not { } problem || problem.StartsWith("The fan must run at"), FanCurve.Problem(curve) ?? "");
    }
});
Test("fan curves and power limits come back after a restart, until they are turned off", () =>
{
    var folder = Path.Combine(root, "remember"); var ec = new SimulatedEc(); var c = Unlocked(ec, folder);
    c.ApplyFanCurves(FanProfile.Presets["Cool"]); c.SetPowerLimits(20, 30); c.SaveFanProfile("Mine", FanProfile.Presets["Quiet"]); c.Release();

    var fresh = new SimulatedEc(); var again = Make(fresh, folder); // A restart clears the controller.
    again.ReapplyPerformance();
    True(again.CurveActive && (fresh.Read(Reg.FanTableEnable) & 4) != 0 && fresh.Read(Reg.CpuTable + 32) == 60, "curve not restored");
    True(fresh.Read(Reg.Pl1) == 20 && fresh.Read(Reg.Pl2) == 30, "limits not restored");
    True(again.FanProfileNamed("Mine").Gap == 5 && again.FanProfileNames.Length == 4, "profile lost");
    Throws(() => again.DeleteFanProfile("Quiet"), "built in"); Throws(() => again.SaveFanProfile("Cool", FanProfile.Presets["Cool"]), "built in");

    again.AutomaticFans(); again.OriginalPowerLimits();
    True(fresh.Read(Reg.Pl1) == 0 && fresh.Read(Reg.Pl2) == 0, "original limits not back");
    var last = new SimulatedEc(); var off = Make(last, folder); off.ReapplyPerformance();
    True(!off.CurveActive && last.Read(Reg.Pl1) == 0, "came back after being turned off");
});
Test("saved settings pass the same safety checks", () =>
{
    var folder = Path.Combine(root, "edited"); var c = Unlocked(new(), folder); c.ApplyFanCurves(FanProfile.Presets["Cool"]); c.SetPowerLimits(20, 30);
    var file = Directory.GetFiles(folder, "*.json").Single();
    File.WriteAllText(file, File.ReadAllText(file).Replace("\"PowerLimits\":[20,30]", "\"PowerLimits\":[200,200]").Replace("\"Percent\":100", "\"Percent\":10"));
    var ec = new SimulatedEc(); var again = Make(ec, folder);
    Throws(again.ReapplyPerformance, "can't slow down");
    True(ec.Read(Reg.Pl1) == 0 && (ec.Read(Reg.FanTableEnable) & 4) == 0, "applied an unsafe setting");
});
Test("learning auto settles near its target and stays between Quiet and Cool", () =>
{
    // A simple laptop: more power means hotter, more fan means cooler, and both change slowly.
    (double Temperature, double Fan, FanProfile Fans, int Late) Run(int target, double watts, FanProfile fans, bool learn = true)
    {
        var learner = new FanLearner(); double t = 60, fan = 40, tSum = 0, fanSum = 0; int late = 0, count = 0, zone = 0; var time = DateTime.Now;
        for (var n = 0; n < 30 * 240; n++)
        {
            var table = FanCurve.ToTable(fans.Cpu, fans.Gap);
            while (t >= table[zone]) zone++;
            while (zone > 0 && t < table[16 + zone]) zone--;
            fan += Math.Clamp(table[32 + zone] / 2.0 - fan, -3, 3);
            t += (25 + watts * 100 / (30 + fan) - t) * 0.1;
            time = time.AddSeconds(2);
            if (learner.Observe(new(time, (int)t, 0, 0, 0, (int)fan, (int)fan, 0, 0, 0), fans, target) is { } better && learn)
            {
                fans = better; if (n > 30 * 180) late++;
                True(fans.Problem is null, fans.Problem ?? "");
                foreach (var p in fans.Cpu) True(p.Percent >= FanCurve.SpeedAt(FanProfile.Presets["Quiet"].Cpu, p.Temperature) && p.Percent <= FanCurve.SpeedAt(FanProfile.Presets["Cool"].Cpu, p.Temperature), "left the safe range");
            }
            if (n > 30 * 180) { tSum += t; fanSum += fan; count++; }
        }
        return (tSum / count, fanSum / count, fans, late);
    }
    foreach (var watts in new[] { 15.0, 30, 45, 60 })
    {
        var quiet = Run(80, watts, FanLearner.Start); var cool = Run(66, watts, FanLearner.Start);
        Console.WriteLine($"      {watts} W: aim 80 -> {quiet.Temperature:0} °C at {quiet.Fan:0}% (gap {quiet.Fans.Gap}, late changes {quiet.Late}); aim 66 -> {cool.Temperature:0} °C at {cool.Fan:0}% (gap {cool.Fans.Gap}, late changes {cool.Late})");
        True(quiet.Fan <= cool.Fan + 1 && cool.Temperature <= quiet.Temperature + 1, "the target made no sense");
        True(quiet.Temperature <= 86, "ran hot"); 
        // At light load it should end up as quiet as the Quiet profile, which is the slowest it may go.
        True(watts > 30 || quiet.Fan < Run(80, watts, FanLearner.Start, learn: false).Fan - 3 && quiet.Fan < Run(80, watts, FanProfile.Presets["Quiet"], learn: false).Fan + 2, "didn't get quieter where there was room"); True(quiet.Late <= 3 && cool.Late <= 3, "never settled");
        True(quiet.Fans.Gpu.Zip(FanLearner.Start.Gpu).All(p => p.First.Percent == p.Second.Percent), "learned from a sleeping GPU");
    }
});
Test("learning auto still learns on a laptop whose temperature keeps jumping", () =>
{
    var random = new Random(2); var time = DateTime.Now;
    int Learn(int from, int to, int speed, out FanProfile fans, out string status)
    {
        var learner = new FanLearner(); fans = FanLearner.Start; var changes = 0;
        for (var n = 0; n < FanLearner.WindowLength * 5; n++)
        {
            var t = n % 10 == 0 ? 88 : random.Next(from, to + 1); // A spike every 20 seconds.
            if (learner.Observe(new(time = time.AddSeconds(2), t, 0, 0, 0, speed, speed, 0, 0, 0), fans, 80) is { } better) { fans = better; changes++; }
        }
        status = learner.Status;
        return changes;
    }
    True(Learn(56, 70, 50, out var quieter, out var why) == 5 && FanCurve.SpeedAt(quieter.Cpu, 70) == 40, $"didn't get quieter: {why}");
    True(why.Contains("CPU fan from 70 °C: 42% to 40%") && why.Contains("GPU was asleep"), why);
    True(Learn(78, 92, 75, out var faster, out why) >= 3 && FanCurve.SpeedAt(faster.Cpu, 80) > 80, $"didn't get faster: {why}");
    True(Learn(74, 79, 60, out _, out why) == 0 && why.Contains("on target"), why);
});
Test("the feature check knows about the USB keyboard", () =>
{
    var c = Make(new()); var lights = new Lighting(c);
    True(lights.KeyboardStatus()!.StartsWith("Found") && lights.CheckKeyboard() is { Works: false }, "confirmed before it was tried");
    lights.Set(new KeyboardLight("Wave"));
    True(lights.KeyboardStatus() == "Confirmed over USB. Now: Wave" && lights.CheckKeyboard() is { Works: true } && lights.Current.Keyboard!.Mode == "Wave", "not confirmed, or the light wasn't put back");
    var noSingle = new SimulatedEc(); noSingle.Write(Reg.Support2, 0);
    var report = Diagnostics.Report(Make(noSingle), [], [], lights.KeyboardStatus());
    True(report.Contains("RGB keyboard: Confirmed over USB") && !report.Contains("Single-colour"), "the report is wrong");
});
Test("learning auto is remembered, and stops when the user takes over", () =>
{
    var folder = Path.Combine(root, "learn"); var ec = new SimulatedEc { FixedTemperature = 60 }; var c = Unlocked(ec, folder);
    c.StartLearning(80);
    var time = DateTime.Now; Sample Hot() => new(time = time.AddSeconds(2), 84, 84, 3000, 3000, 75, 75, 0, 1, 0);
    var before = c.SavedFans!; var changes = 0;
    for (var i = 0; i < FanLearner.WindowLength * 2; i++) if (c.Learn(Hot())) changes++;
    True(changes == 2 && c.Learned.Fans!.Changes == 2 && FanCurve.SpeedAt(c.SavedFans!.Cpu, 80) == FanCurve.SpeedAt(before.Cpu, 80) + 8, $"learned {changes} times");
    True(ec.Read((ushort)(Reg.CpuTable + 32 + 8)) == 2 * FanCurve.SpeedAt(c.SavedFans!.Cpu, 80), "the controller didn't get it");
    for (var i = 0; i < 90; i++) True(!c.Learn(Hot() with { Mode = 0x40 }), "learned from fan boost");
    c.Release();
    var again = Make(new SimulatedEc(), folder); again.ReapplyPerformance();
    True(again.Learned is { On: true, Fans.Changes: 2 } && again.CurveActive, "forgot");
    again.ApplyFanCurves(FanProfile.Presets["Quiet"]);
    for (var i = 0; i < 90; i++) True(!again.Learn(Hot()), "changed the user's own curve");
    True(FanCurve.SpeedAt(again.SavedFans!.Cpu, 80) == 50, "the user's curve is gone");
    again.StartLearning(70); True(again.Learned.Fans is { Changes: 2, Target: 70 }, "lost what it learned");
    again.StartLearning(70, startOver: true); True(again.Learned.Fans!.Changes == 0, "didn't start over");
    again.AutomaticFans(); True(!again.Learned.On && !again.CurveActive, "still on");
});
Test("fans go to full speed at once on sudden heat, and only then", () =>
{
    DateTime start = DateTime.Now, now = start;
    var ec = new SimulatedEc { FixedTemperature = 50 }; // The simulated GPU is 8 °C cooler.
    var c = Unlocked(ec);
    bool Boosting() => (ec.Read(Reg.FanMode) & 0x40) != 0;
    void Seconds(Controller on, int count, int temperature) { ec.FixedTemperature = temperature; for (var i = 0; i < count; i++) on.RespondToHeat(now += TimeSpan.FromSeconds(1)); }

    Seconds(c, 10, 50); Seconds(c, 2, 85); Seconds(c, 10, 50);
    True(!Boosting(), "answered a two-second spike");
    for (var t = 50; t < 90; t++) Seconds(c, 3, t);
    True(!Boosting(), "answered slow warming");
    for (var i = 0; i < 240; i++) { if (i % 7 < 3) now += TimeSpan.FromSeconds(1); Seconds(c, 1, 58 + (int)(14 * Math.Sin((now - start).TotalSeconds / 9))); } // Some readings come late.
    True(!Boosting(), "answered an ordinary swing");
    Seconds(c, 20, 50); Seconds(c, 3, 75);
    True(Boosting() && c.HeatCause == "CPU", "ignored sudden heat");
    Seconds(c, 60, 80); True(Boosting(), "stopped while it was still hot");
    Seconds(c, 5, 60); Seconds(c, 2, 70); Seconds(c, 9, 60); True(Boosting(), "stopped too soon");
    Seconds(c, 1, 60); True(!Boosting() && c.HeatCause is null, "didn't stop once it was cool");

    Seconds(c, 10, 50); Seconds(c, 3, 80); c.SetFanBoost(false); Seconds(c, 30, 80);
    True(!Boosting(), "overruled the user turning it off");
    Seconds(c, 20, 50); Seconds(c, 3, 80); c.SetFanBoost(true); Seconds(c, 30, 50);
    True(Boosting(), "turned off the user's own fan boost");
    c.SetFanBoost(false);

    Seconds(c, 20, 50); ec.IgnoreWrites = true;
    try { Seconds(c, 3, 80); True(false, "hid a failed write"); } catch (EcException) { }
    ec.IgnoreWrites = false; Seconds(c, 1, 80);
    True(Boosting(), "didn't try again after a failed write");
    c.Release(); True(!Boosting(), "left the fans at full speed on exit");

    Seconds(c, 20, 50); c.FastFans = false; Seconds(c, 10, 80);
    True(!Boosting(), "ran while turned off");
    var locked = Make(ec); Seconds(locked, 10, 50); Seconds(locked, 10, 80);
    True(!Boosting(), "used fan boost before it was confirmed");
    var sleeping = Unlocked(ec); Seconds(sleeping, 10, 50); now += TimeSpan.FromHours(1); Seconds(sleeping, 10, 80);
    True(!Boosting(), "took waking up for sudden heat");

    var heat = new SuddenHeat(); string? cause = null;
    for (var i = 0; i < 20; i++) cause = heat.Observe(now += TimeSpan.FromSeconds(1), 60, i < 8 ? 0 : i < 14 ? 50 : 66);
    True(cause == "GPU", "ignored the GPU");
});
Test("a failed fan table leaves automatic cooling on", () =>
{
    var ec = new FailingEc(Reg.GpuTable + 5); var c = new Controller(ec, Path.Combine(root, "failing"), () => null);
    c.Confirm(Feature.Curve, [Flip(Reg.CpuTable, 0xFF)]);
    Throws(() => c.ApplyFanCurves(FanProfile.Presets["Balanced"]), "didn't accept");
    True((ec.Read(Reg.FanTableEnable) & 4) == 0, "custom table is on");
});
Test("leaving hands the fans back", () =>
{
    var ec = new SimulatedEc(); var c = Unlocked(ec);
    c.ApplyFanCurves(FanProfile.Presets["Balanced"]);
    True((ec.Read(Reg.FanTableEnable) & 4) != 0 && (ec.Read(Reg.ApOem) & 1) != 0, "curve not applied");
    True(ec.Read(0xF5C) != 0 && ec.Read(0xF5D) == 0 && ec.Read(0xF5E) == 0 && ec.Read(0xF5F) == 0, "wrote the control registers after the GPU table");
    Throws(() => c.Apply(Feature.Curve, w => w.Set(0xF5F, 1)), "isn't allowed");
    c.Release();
    True((ec.Read(Reg.FanTableEnable) & 4) == 0 && (ec.Read(Reg.ApOem) & 1) == 0, "still in control");
});
Test("the recorder sees the change and ignores moving sensors", () =>
{
    var ec = new SimulatedEc { FixedTemperature = 50 }; var c = Make(ec); var r = new Recorder(c);
    const ushort unlisted = 0x6F0; // Moves on its own, but isn't a sensor the recorder already knows.
    var known = r.Ignored;
    r.Baseline(1, 0); ec.FixedTemperature = 60; ec.Write(unlisted, 1); r.Baseline(1, 0); ec.Write(unlisted, 2);
    True(r.Ignored == known + 1, "didn't learn the moving register");
    ec.FixedTemperature = 70; ec.Write(Reg.FanMode, 0x10);
    var found = r.Poll();
    True(found is [{ Address: Reg.FanMode, Before: 0, After: 0x10 }], $"found {string.Join(", ", found.Select(f => f.Register))}");
    c.Confirm(Feature.Mode, r.Changes);
});
Test("one recording confirms every control that changed, and only those", () =>
{
    var ec = new SimulatedEc { FixedTemperature = 50 }; ec.Write(Reg.Support2, 0); // No keyboard colour, like the MECH-15 G3.
    var c = Make(ec); var r = new Recorder(c);
    r.Baseline(1, 0);
    ec.Write(Reg.FanMode, 0x10); ec.Write(Reg.ChargeLimit, 80); ec.Write(Reg.KeyboardRed, 1);
    var found = c.ConfirmAll(r.Poll());
    True(found.SequenceEqual([Feature.Mode, Feature.ChargeLimit]), $"confirmed {string.Join(", ", found)}");
    True(Feature.All.Count(f => c.WhyLocked(f) is null) == 2, "unlocked something else");
    ec.Write(Reg.FanMode, 0x50);
    True(c.ConfirmAll(r.Poll()).SequenceEqual([Feature.Boost]), "didn't pick up a later change");
});
Test("the automatic check confirms every control and puts everything back", () =>
{
    var ec = new SimulatedEc { FixedTemperature = 50 }; ec.Write(Reg.FanMode, 0xA0); ec.Write(Reg.ChargeProfile, 0x08);
    var before = Reg.Scannable.Where(a => a is not (Reg.Trigger or Reg.KeyboardStatus)).ToDictionary(a => a, ec.Read);
    var c = Make(ec); c.CheckPauseMs = 1;
    var results = new List<CheckResult>();
    c.AutoCheck(results.Add);
    True(results.Count == Feature.All.Length && results.All(r => r.Works), string.Join("; ", results.Where(r => !r.Works)));
    True(Feature.All.All(f => c.WhyLocked(f) is null), "something stayed locked");
    foreach (var (address, value) in before) True(ec.Read(address) == value, $"0x{address:X3} is {ec.Read(address):X2}, was {value:X2}");
    True(!c.HasOriginals, "left saved values behind");
});
Test("the fan curve check works on a warm laptop, using only faster fans", () =>
{
    foreach (var (temperature, original) in new[] { (74, 108), (82, 124) })
    {
        var ec = new SimulatedEc { FixedTemperature = temperature }; var c = Make(ec); c.CheckPauseMs = 0;
        True(ec.Read(Reg.Fan1Duty) == original, "unexpected start");
        c.AutoCheck(_ => { });
        True(c.WhyLocked(Feature.Curve) is null, $"not confirmed at {temperature} °C");
    }
});
Test("lighting is remembered, and damaged settings don't stop the app", () =>
{
    var folder = Path.Combine(root, "lights");
    var c = Unlocked(new(), folder); var l = new Lighting(c);
    var keys = new int[IteKeyboard.Rows * IteKeyboard.Columns]; keys[0] = 0x123456;
    l.Set(new KeyboardLight(KeyboardLight.Paint, Keys: keys)); l.Set(new LightbarLight(LightbarLight.OneColor, 0xFF8000, 50)); l.SaveLook("Night");
    True(c.Read(Reg.LightbarRed) == 18 && c.Read(Reg.LightbarGreen) == 9 && c.Read(Reg.LightbarBlue) == 0, "wrong lightbar colour");
    l.Set(new LightbarLight(LightbarLight.Off));
    True((c.Read(Reg.LightbarControl) & 0x84) == 4, "lightbar still on");
    var ec = new SimulatedEc(); var again = new Lighting(Unlocked(ec, folder));
    again.Reapply(); True((ec.Read(Reg.LightbarControl) & 0x84) == 4, "not put back after a restart");
    again.UseLook("Night"); True(ec.Read(Reg.LightbarRed) == 18 && again.Current.Keyboard!.Keys![0] == 0x123456, "the saved look came back wrong");
    again.ForgetLightbar(); True(new Lighting(Make(new(), folder)).Current.Lightbar is null, "still remembered");
    File.WriteAllText(Path.Combine(folder, "lighting-demo.json"), "{oops");
    True(new Lighting(Make(new(), folder)).Current.Keyboard is null, "used damaged settings");
});
Test("keyboard commands follow the ITE protocol", () =>
{
    void Same(byte[] actual, params byte[] expected) => True(actual.SequenceEqual(expected), Convert.ToHexString(actual));
    Same(IteKeyboard.Command(new("Off")), 8, 1);
    Same(IteKeyboard.Command(new("One colour", Brightness: 100)), 8, 2, 0x33, 0, 50);
    Same(IteKeyboard.Command(new("Wave", Speed: 10, Direction: 2)), 8, 2, 3, 0, 25, 0, 2); // 0 is the fastest speed.
    Same(IteKeyboard.Command(new("React to typing", Speed: 1, EffectColor: 5)), 8, 2, 4, 9, 25, 5, 1);
    Same(IteKeyboard.Command(new("One colour", Brightness: 100), store: true), 8, 2, 0x33, 0, 50, 0, 0, 1);
    Same(IteKeyboard.Command(new("Wave", Speed: 10, Direction: 2), store: true), 8, 2, 3, 0, 25, 0, 2, 1);
    Throws(() => IteKeyboard.Command(new("Off"), store: true), "Choose a light");
    True(IteKeyboard.Effects.All(e => IteKeyboard.Command(new(e.Name)) is [8, 2, _, <= 10, <= 50, <= 8, <= 4]), "an effect is out of range");
    var keys = new int[126]; keys[21] = 0x112233; // Row 1, first column.
    var row = IteKeyboard.Row(new("Paint keys", Keys: keys), 1, 65);
    True(row[2] == 0x33 && row[23] == 0x22 && row[44] == 0x11 && row.Sum(b => b) == 0x66, "a key landed in the wrong place");
});
Test("colours convert both ways", () =>
{
    True(ColorPicker.Parse("#ff8000") == 0xFF8000 && ColorPicker.Parse("12345") is null && ColorPicker.Parse("+12345") is null, "bad hex");
    True(ColorPicker.FromHue(0, 1) == 0xFF0000 && ColorPicker.FromHue(120, 1) == 0x00FF00 && ColorPicker.FromHue(240, 1) == 0x0000FF && ColorPicker.FromHue(77, 0) == 0xFFFFFF, "bad hue");
});
Test("only signed, newer and unchanged updates are accepted", () =>
{
    using var key = new ECDsaCng(256); using var stranger = new ECDsaCng(256);
    var trusted = key.Key.Export(CngKeyBlobFormat.EccPublicBlob);
    byte[] setup = [1, 2, 3, 4];
    Update Sign(ECDsa signer, Update u) => u with { Signature = Convert.ToBase64String(signer.SignData(Updater.SignedText(u), HashAlgorithmName.SHA256)) };
    var good = Sign(key, new(10, setup.Length, Convert.ToHexString(SHA256.HashData(setup)), ""));
    Update? Read(Update u, int current = 9) => Updater.Read(JsonSerializer.Serialize(u), current, trusted);

    True(Read(good) == good, "refused a good update");
    True(Read(good, 10) is null && Read(good, 11) is null, "offered an old build");
    Throws(() => Read(Sign(stranger, good)), "isn't signed");
    Throws(() => Read(good with { Build = 99 }), "isn't signed"); // An old installer relabelled as new.
    Throws(() => Read(good with { Sha256 = new string('0', 64) }), "isn't signed");
    Throws(() => Read(good with { Size = 5 }), "isn't signed");
    Throws(() => Read(good with { Signature = "" }), "isn't signed");
    Throws(() => Read(good with { Signature = "not base64!" }), "isn't signed");
    foreach (var junk in new[] { "", "null", "{}", "[]", "<html>" }) Throws(() => Updater.Read(junk, 9, trusted), "isn't signed");
    Throws(() => Updater.Read(JsonSerializer.Serialize(good), 9, Updater.PublicKey), "isn't signed");
    True(Updater.Matches(new MemoryStream(setup), good), "refused the right file");
    True(!Updater.Matches(new MemoryStream([1, 2, 3, 5]), good) && !Updater.Matches(new MemoryStream([1, 2, 3, 4, 5]), good), "accepted a changed file");
});
if (args.Length > 1) Test("the packaged installer is signed with the key the app trusts", () =>
{
    var update = Updater.Read(File.ReadAllText(Path.Combine(args[1], Updater.ManifestName)), 0, Updater.PublicKey)!;
    using var file = File.OpenRead(Path.Combine(args[1], Updater.SetupName));
    True(Updater.Matches(file, update), "the file doesn't match");
});
Test("the automatic check doesn't confirm what doesn't work", () =>
{
    var stalled = new SimulatedEc { FixedTemperature = 50, FanStalled = true }; stalled.Write(Reg.Support2, 0);
    var c = Make(stalled); c.CheckPauseMs = 0; c.AutoCheck(_ => { });
    foreach (var f in new[] { Feature.Boost, Feature.Curve, Feature.Keyboard }) True(c.WhyLocked(f) is not null, $"{f} unlocked");
    True(c.WhyLocked(Feature.ChargeLimit) is null, "one failure stopped the rest");
    True((stalled.Read(Reg.FanTableEnable) & 4) == 0 && (stalled.Read(Reg.FanMode) & 0x40) == 0, "left a fan test on");

    var ignoring = new SimulatedEc { FixedTemperature = 50, IgnoreWrites = true };
    var none = Make(ignoring); none.CheckPauseMs = 0; none.AutoCheck(_ => { });
    True(Feature.All.All(f => none.WhyLocked(f) is not null), "confirmed a write that was ignored");

    vendor = "GCUService";
    try { Throws(() => c.AutoCheck(_ => { }), "original Control Center is running"); } finally { vendor = null; }
});
Test("closing the app during the automatic check puts everything back", () =>
{
    var ec = new SimulatedEc { FixedTemperature = 50, FanStalled = true }; var c = Make(ec); c.CheckPauseMs = 20;
    var running = Task.Run(() => c.AutoCheck(_ => { }));
    while ((ec.Read(Reg.FanTableEnable) & 4) == 0) { True(!running.IsCompleted, "finished too soon"); Thread.Sleep(5); }
    c.Release();
    try { running.Wait(5000); } catch (AggregateException e) when (e.InnerException is OperationCanceledException) { }
    True(running.IsCanceled || running.IsFaulted, "wasn't stopped");
    True((ec.Read(Reg.FanTableEnable) & 4) == 0 && ec.Read(Reg.CpuTable) == 0 && (ec.Read(Reg.ApOem) & 1) == 0, "left the test curve on");
    True(c.WhyLocked(Feature.Curve) is not null, "confirmed an unfinished check");
});
Test("diagnostics find a stalled fan and a hot CPU", () =>
{
    var ec = new SimulatedEc { FixedTemperature = 70 }; var c = Make(ec);
    List<Check> Run() => Diagnostics.Run(c, [.. Enumerable.Range(0, 5).Select(_ => Sample.Read(c))]);
    True(Run().All(k => k.Result != Result.Fault), "false alarm: " + string.Join("; ", Run().Where(k => k.Result == Result.Fault)));
    ec.FanStalled = true;
    True(Run().Any(k => k is { Result: Result.Fault, Name: "Fan 1" }), "missed the stalled fan");
    ec.FixedTemperature = 97;
    True(Run().Any(k => k is { Result: Result.Warning, Name: "CPU temperature" }), "missed the hot CPU");
});
Test("graphics mode only goes to modes this laptop has used", () =>
{
    foreach (var (amd, hybrid, dgpu) in new[] { (true, (byte)0, (byte)1), (false, (byte)4, (byte)2) })
    {
        var fw = new SimulatedFirmware(); var folder = Path.Combine(root, $"gpu-{amd}");
        var original = Enumerable.Range(0, 180).Select(i => (byte)(i * 7)).ToArray(); original[0x62] = hybrid;
        fw.Write("UniWillVariable", new(original, 7));
        Controller Start() => new(new SimulatedEc(), folder, () => vendor, fw, amd);
        Throws(() => Start().SetGpuMode(GpuMode.DGpu), "hasn't been seen");
        True(fw.Read("UniWillVariable")!.Data.SequenceEqual(original), "wrote while locked");
        var switched = (byte[])original.Clone(); switched[0x62] = dgpu;
        fw.Write("UniWillVariable", new(switched, 7));
        True(Start().GpuState() == (GpuMode.DGpu, null, null), "didn't learn the second mode");
        var c = Start();
        c.SetGpuMode(GpuMode.Hybrid);
        True(fw.Read("UniWillVariable")!.Data.SequenceEqual(original), "changed another byte");
        c.SetGpuMode(GpuMode.DGpu);
        True(fw.Read("UniWillVariable")!.Data.SequenceEqual(switched), "didn't switch back");
        vendor = "GCUService";
        try { Throws(() => c.SetGpuMode(GpuMode.Hybrid), "original Control Center is running"); } finally { vendor = null; }
    }
});
Test("unfamiliar firmware is never written", () =>
{
    void Refused(string expected, Action<SimulatedFirmware> change)
    {
        var fw = new SimulatedFirmware(); change(fw);
        Throws(() => new Controller(new SimulatedEc(), Path.Combine(root, $"{next++}"), () => null, fw, true).SetGpuMode(GpuMode.DGpu), expected);
    }
    Refused("no graphics mode", f => f.Variables.Clear());
    Refused("unfamiliar layout", f => f.Write("UniWillVariable", new(new byte[178], 7)));
    Refused("unfamiliar layout", f => f.Write("UniWillVariable", new(new byte[180], 3)));
    Refused("guards", f => f.Write("OemMagicVariable", new(new byte[180], 7)));
    Refused("isn't one this app knows", f => { var d = new byte[180]; d[0x62] = 9; f.Write("UniWillVariable", new(d, 7)); });
});
Test("display profiles rise smoothly and never exceed full brightness", () =>
{
    foreach (var profile in DisplayProfile.All)
        foreach (var channel in profile.Ramp().Chunk(256))
            True(channel[0] == 0 && channel.Zip(channel.Skip(1)).All(p => p.Second > p.First), profile.Name);
});
Test("the startup task survives battery power and odd paths", () =>
{
    var xml = System.Xml.Linq.XDocument.Parse(StartWithWindows.TaskXml(@"PC\A & B", @"C:\Program Files\x & y\ControlCenter.exe"));
    string Value(string name) => xml.Descendants().First(e => e.Name.LocalName == name).Value;
    True(Value("DisallowStartIfOnBatteries") == "false" && Value("StopIfGoingOnBatteries") == "false" && Value("ExecutionTimeLimit") == "PT0S", "wrong settings");
    True(Value("Command") == @"C:\Program Files\x & y\ControlCenter.exe" && Value("Arguments") == "--tray", "wrong command");
    if (Environment.GetEnvironmentVariable("TASK_XML") is { } path) File.WriteAllText(path, StartWithWindows.TaskXml(System.Security.Principal.WindowsIdentity.GetCurrent().Name, @"C:\Program Files\Control Center Native\ControlCenter.exe"));
});
if (args.Length > 0) Test("the vendor's fan tables import", () =>
{
    int safe = 0, refused = 0;
    foreach (var file in Directory.GetFiles(args[0], "*.json", SearchOption.AllDirectories))
    {
        var cpu = FanCurve.Import(File.ReadAllText(file)).Cpu;
        True(cpu.Count > 0 && cpu[0].Temperature == 0, file);
        if (FanCurve.Problem(cpu) is null) { FanCurve.ToTable(cpu); safe++; } else refused++;
    }
    Console.WriteLine($"      {safe} usable as they are, {refused} too quiet for this app's limits");
});

Directory.Delete(root, recursive: true);
Console.WriteLine(failed == 0 ? "All passed" : $"{failed} failed");
return failed;

sealed class FailingEc(int bad) : IEc
{
    readonly SimulatedEc _inner = new();
    public string Name => "failing";
    public byte Read(ushort address) => _inner.Read(address);
    public void Write(ushort address, byte value) { if (address != bad) _inner.Write(address, value); }
    public void Dispose() { }
}
