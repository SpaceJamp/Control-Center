using System.Diagnostics;
using System.Security.Principal;
using System.Xml.Linq;

namespace ControlCenter;

/// <summary>Starts the app at sign-in. Windows won't run administrator apps from its normal startup list, so this uses a scheduled task.</summary>
public static class StartWithWindows
{
    public const string TrayArgument = "--tray";
    const string TaskName = "ControlCenterNative", Exe = "ControlCenter.exe";

    // The task runs as administrator, so its files must be where only administrators can change them.
    static readonly string InstallFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Control Center Native");

    /// <summary>True when this is the copy that starts with Windows.</summary>
    public static bool IsInstalledCopy => Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory).Equals(InstallFolder, StringComparison.OrdinalIgnoreCase);
    public static bool IsOn => Schtasks("/Query", "/TN", TaskName).Code == 0;

    public static void TurnOn()
    {
        var source = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        if (!File.Exists(Path.Combine(source, Exe))) throw new InvalidOperationException($"{Exe} wasn't found next to the app.");
        Directory.CreateDirectory(InstallFolder);
        if (!IsInstalledCopy)
        {
            // Only this app's own files, in case it was unpacked among others.
            var files = Directory.GetFiles(source, "ControlCenter.*").AsEnumerable();
            var runtime = Path.Combine(source, "dotnet");
            if (Directory.Exists(runtime)) files = files.Concat(Directory.GetFiles(runtime, "*", SearchOption.AllDirectories));
            foreach (var file in files)
            {
                var target = Path.Combine(InstallFolder, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: true);
            }
        }
        var definition = Path.Combine(InstallFolder, "startup-task.xml");
        File.WriteAllText(definition, TaskXml(WindowsIdentity.GetCurrent().Name, Path.Combine(InstallFolder, Exe)), System.Text.Encoding.Unicode);
        var (code, error) = Schtasks("/Create", "/F", "/TN", TaskName, "/XML", definition);
        if (code != 0) throw new InvalidOperationException($"Windows refused the startup task. {error}");
    }

    public static void TurnOff()
    {
        var (code, error) = Schtasks("/Delete", "/F", "/TN", TaskName);
        if (code != 0) throw new InvalidOperationException($"Windows couldn't remove the startup task. {error}");
    }

    public static string TaskXml(string user, string exe)
    {
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        return "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\n" + new XElement(ns + "Task", new XAttribute("version", "1.2"),
            new XElement(ns + "Triggers", new XElement(ns + "LogonTrigger", new XElement(ns + "UserId", user))),
            new XElement(ns + "Principals", new XElement(ns + "Principal", new XAttribute("id", "Author"),
                new XElement(ns + "UserId", user), new XElement(ns + "LogonType", "InteractiveToken"), new XElement(ns + "RunLevel", "HighestAvailable"))),
            // By default Windows skips tasks on battery, stops them when unplugged, and ends them after three days.
            new XElement(ns + "Settings",
                new XElement(ns + "DisallowStartIfOnBatteries", false), new XElement(ns + "StopIfGoingOnBatteries", false),
                new XElement(ns + "ExecutionTimeLimit", "PT0S"), new XElement(ns + "Priority", 5)),
            new XElement(ns + "Actions", new XAttribute("Context", "Author"),
                new XElement(ns + "Exec", new XElement(ns + "Command", exe), new XElement(ns + "Arguments", TrayArgument))));
    }

    static (int Code, string Error) Schtasks(params string[] arguments)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), arguments) { CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        using var process = Process.Start(info)!;
        process.OutputDataReceived += (_, _) => { };
        process.BeginOutputReadLine();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, error.Trim());
    }
}
