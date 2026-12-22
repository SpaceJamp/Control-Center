// Installs, updates and removes Control Center. package.ps1 builds it with the C# compiler that comes with Windows,
// so it needs nothing installed. That compiler only knows C# 5.
// With the app embedded it is ControlCenter-Setup.exe; without it, the Uninstall.exe that sits beside the app.
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Control Center Setup")]
[assembly: AssemblyProduct("Control Center")]

static class Setup
{
    const string Name = "Control Center", TaskName = "ControlCenterNative", Running = @"Global\ControlCenterNative", ExitEvent = @"Global\ControlCenterNative.Exit";
#if TEST
    // Test builds never touch the real places.
    static readonly string Root = Environment.GetEnvironmentVariable("CC_SETUP_TEST");
    static readonly string Programs = Path.Combine(Root, "Program Files"), Shortcuts = Path.Combine(Root, "Start Menu");
    static readonly RegistryKey Hive = Registry.CurrentUser;
    const string UninstallKey = @"Software\ControlCenterNativeSetupTest";
#else
    static readonly string Programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    static readonly string Shortcuts = Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms);
    static readonly RegistryKey Hive = Registry.LocalMachine;
    const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\ControlCenterNative";
#endif
    static readonly string Target = Path.Combine(Programs, "Control Center Native"), Shortcut = Path.Combine(Shortcuts, Name + ".lnk");
    static readonly int Build = Assembly.GetExecutingAssembly().GetName().Version.Build;

    [STAThread]
    static int Main(string[] args)
    {
        Application.EnableVisualStyles();
        var update = args.Contains("/update");
        var quiet = update || args.Contains("/quiet");
        var install = Assembly.GetExecutingAssembly().GetManifestResourceNames().Contains("app.zip");
        if (!quiet)
        {
            var question = install ? "Install " + Name + " build " + Build + "?\n\nIt goes in " + Target + ". If it's already installed, this replaces it and keeps your settings."
                : "Remove " + Name + " from this PC?\n\nThe laptop will control its own fans again. Your saved settings are kept.";
            if (MessageBox.Show(question, Name, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return 2;
        }
        Exception problem = null;
        using (var window = new Form { Text = Name, FormBorderStyle = FormBorderStyle.FixedDialog, ControlBox = false, StartPosition = FormStartPosition.CenterScreen, Font = SystemFonts.MessageBoxFont, Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) })
        {
            // Sizes below are for 100% scaling; this makes Windows Forms scale them.
            window.SuspendLayout();
            window.AutoScaleDimensions = new SizeF(96, 96);
            window.AutoScaleMode = AutoScaleMode.Dpi;
            window.ClientSize = new Size(360, 90);
            window.Controls.Add(new Label { Text = install ? "Installing build " + Build + "..." : "Removing...", Location = new Point(16, 16), AutoSize = true });
            window.Controls.Add(new ProgressBar { Style = ProgressBarStyle.Marquee, Bounds = new Rectangle(16, 46, 328, 20) });
            window.ResumeLayout(false);
            window.PerformLayout();
            window.Shown += delegate
            {
                Task.Run(delegate { if (install) Install(update, args.Contains("--tray")); else Uninstall(); })
                    .ContinueWith(delegate(Task t) 
                    {
                        if (t.Exception != null) problem = t.Exception.InnerException;
                        // Shown before the window closes, because closing it would take the message with it.
                        if (problem != null) MessageBox.Show(window, problem.Message, Name, MessageBoxButtons.OK, MessageBoxIcon.Error);
                        else if (!install && !quiet) MessageBox.Show(window, Name + " was removed.", Name);
                        window.Close();
                    }, TaskScheduler.FromCurrentSynchronizationContext());
            };
            Application.Run(window);
        }
        return problem == null ? 0 : 1;
    }

    static void Install(bool update, bool tray)
    {
        string fresh = Target + ".new", old = Target + ".old";
        // Unpacked in full first, so a failure here leaves the installed copy working.
        Remove(fresh);
        try { Unpack(fresh); }
        catch (InvalidDataException) { throw new InvalidOperationException("This installer is damaged. Download it again. Nothing was changed."); }
        CloseApp();
        try
        {
            Remove(old);
            if (Directory.Exists(Target)) Retry(delegate { Directory.Move(Target, old); });
            try { Retry(delegate { Directory.Move(fresh, Target); }); }
            catch { if (Directory.Exists(old)) Directory.Move(old, Target); throw; }
        }
        catch { if (update) StartApp(tray); throw; }
        try { Remove(old); } catch (IOException) { } catch (UnauthorizedAccessException) { } // The next install removes it.
        MakeShortcut();
        using (var key = Hive.CreateSubKey(UninstallKey))
        {
            key.SetValue("DisplayName", Name);
            key.SetValue("DisplayVersion", "0.1." + Build);
            key.SetValue("Publisher", "SpaceJamp");
            key.SetValue("DisplayIcon", Path.Combine(Target, "ControlCenter.exe"));
            key.SetValue("InstallLocation", Target);
            key.SetValue("UninstallString", "\"" + Path.Combine(Target, "Uninstall.exe") + "\"");
            key.SetValue("EstimatedSize", (int)(Directory.GetFiles(Target, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) / 1024), RegistryValueKind.DWord);
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }
        StartApp(tray);
    }

    static void Uninstall()
    {
        CloseApp();
#if !TEST
        Run("schtasks.exe", "/Delete /F /TN " + TaskName); // Fails harmlessly when startup is off.
#endif
        File.Delete(Shortcut);
        Hive.DeleteSubKeyTree(UninstallKey, false);
        try { Remove(Target + " Update"); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        foreach (var file in Directory.GetFiles(Target, "ControlCenter.*")) Retry(delegate { File.Delete(file); });
        // This program is inside the folder, so Windows removes the rest just after it closes.
        Process.Start(new ProcessStartInfo(SystemFile("cmd.exe"), "/d /c ping -n 4 127.0.0.1 >nul & rmdir /s /q \"" + Target + "\"") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.SystemDirectory });
    }

    static void Unpack(string folder)
    {
        var root = Path.GetFullPath(folder) + "\\";
        using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.zip"))
        using (var zip = new ZipArchive(stream))
            foreach (var entry in zip.Entries)
            {
                var path = Path.GetFullPath(Path.Combine(folder, entry.FullName.Replace('/', '\\')));
                if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
                if (entry.Name == "") continue;
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                entry.ExtractToFile(path);
            }
    }

    /// <summary>Asks the app to exit normally, so it hands the fans back to the laptop first.</summary>
    static void CloseApp()
    {
        for (var wait = 0; IsRunning(); wait++)
        {
            EventWaitHandle exit;
            var asked = EventWaitHandle.TryOpenExisting(ExitEvent, out exit);
            if (asked) using (exit) exit.Set();
            for (var i = 0; i < (asked ? 60 : 4) && IsRunning(); i++) Thread.Sleep(500);
            if (!IsRunning()) return;
            // Builds before 4 can't be asked.
            if (MessageBox.Show(Name + " is still running. Right-click its tray icon, choose Exit, then press Retry.", Name, MessageBoxButtons.RetryCancel, MessageBoxIcon.Information) != DialogResult.Retry)
                throw new InvalidOperationException("Nothing was changed, because " + Name + " is still running.");
        }
    }

    static bool IsRunning()
    {
        Mutex mutex;
        if (!Mutex.TryOpenExisting(Running, out mutex)) return false;
        mutex.Dispose();
        return true;
    }

    static void StartApp(bool tray)
    {
        var app = Path.Combine(Target, "ControlCenter.exe");
        if (File.Exists(app)) Process.Start(new ProcessStartInfo(app, tray ? "--tray" : "") { UseShellExecute = false, WorkingDirectory = Target });
    }

    static void MakeShortcut()
    {
        Directory.CreateDirectory(Shortcuts);
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
        dynamic link = shell.CreateShortcut(Shortcut);
        link.TargetPath = Path.Combine(Target, "ControlCenter.exe");
        link.WorkingDirectory = Target;
        link.Save();
    }

    static void Remove(string folder) { if (Directory.Exists(folder)) Retry(delegate { Directory.Delete(folder, true); }); }

    // Windows and virus scanners can hold files for a moment after a program closes.
    static void Retry(Action action)
    {
        for (var i = 0; ; i++)
            try { action(); return; }
            catch (Exception e) { if (i == 20 || !(e is IOException || e is UnauthorizedAccessException)) throw; Thread.Sleep(500); }
    }

    static string SystemFile(string name) { return Path.Combine(Environment.SystemDirectory, name); }
    static void Run(string program, string arguments)
    {
        using (var process = Process.Start(new ProcessStartInfo(SystemFile(program), arguments) { UseShellExecute = false, CreateNoWindow = true })) process.WaitForExit();
    }
}
