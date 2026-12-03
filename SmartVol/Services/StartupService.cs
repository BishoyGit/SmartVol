using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32;

namespace SmartVol.Services;

/// <summary>
/// Startup integration, two flavors:
///
///  * the classic HKCU "Run" value, which starts SmartVol with normal rights, and
///  * a Task Scheduler task ("SmartVol") with <c>RunLevel=HighestAvailable</c>
///    triggered at sign-in, which starts SmartVol elevated without a UAC prompt
///    every time.
///
/// Creating or deleting the elevated task needs administrator rights, so a
/// non-elevated SmartVol retries through an elevated schtasks.exe — that is the
/// single UAC prompt the user sees when they enable the option.
/// </summary>
internal static class StartupService
{
    private const string RunKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "SmartVol";
    private const string TaskXmlNamespace = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    public const string TaskName = "SmartVol";

    private static string RecordedTaskExeFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SmartVol", "startup-task.txt");

    private static string? CurrentExe => Environment.ProcessPath;

    // ------------------------------------------------------------- Run key

    public static bool IsRunKeyEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false);
            return key?.GetValue(RunValueName) is string value && !string.IsNullOrWhiteSpace(value);
        }
        catch (Exception ex)
        {
            AppLogger.Error("Run-at-startup check failed", ex);
            return false;
        }
    }

    public static void SetRunKeyEnabled(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true);
            if (key == null)
                return;

            if (enabled)
            {
                string? exe = CurrentExe;
                if (string.IsNullOrWhiteSpace(exe))
                    return;

                key.SetValue(RunValueName, $"\"{exe}\"");
                AppLogger.Info("Run at startup enabled (normal rights)");
            }
            else
            {
                key.DeleteValue(RunValueName, false);
                AppLogger.Info("Run at startup disabled");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("Run-at-startup update failed", ex);
        }
    }

    /// <summary>
    /// Rewrites the Run value when it points somewhere else — the old entry is
    /// left behind when the executable is moved, and Windows would then launch a
    /// path that no longer exists.
    /// </summary>
    public static void RepairRunKeyPath()
    {
        try
        {
            string? exe = CurrentExe;
            if (string.IsNullOrWhiteSpace(exe))
                return;

            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false);
            if (key?.GetValue(RunValueName) is not string value || string.IsNullOrWhiteSpace(value))
                return;

            string existing = value.Trim().Trim('"');
            if (string.Equals(existing, exe, StringComparison.OrdinalIgnoreCase))
                return;

            SetRunKeyEnabled(true);
            AppLogger.Info($"Run-at-startup path updated: \"{existing}\" -> \"{exe}\"");
        }
        catch (Exception ex)
        {
            AppLogger.Error("Run-at-startup path repair failed", ex);
        }
    }

    // ------------------------------------------------------ scheduled task

    public static bool IsElevatedTaskInstalled()
    {
        try
        {
            var (exitCode, _) = RunSchtasks($"/Query /TN \"{TaskName}\"");
            return exitCode == 0;
        }
        catch (Exception ex)
        {
            AppLogger.Error("Scheduled-task query failed", ex);
            return false;
        }
    }

    /// <summary>
    /// Applies the requested startup mode. Exactly one mechanism stays active:
    /// the elevated task wins over the Run key (the key is removed so SmartVol
    /// cannot start twice).
    /// </summary>
    public static bool ApplyStartup(bool runAtStartup, bool elevatedAtStartup, out string? error)
    {
        error = null;

        if (elevatedAtStartup)
        {
            if (!EnsureElevatedTask(out error))
                return false;

            if (IsRunKeyEnabled())
            {
                SetRunKeyEnabled(false);
                AppLogger.Info("Run-at-startup entry removed (the scheduled task replaces it)");
            }

            return true;
        }

        if (IsElevatedTaskInstalled() && !RemoveElevatedTask(out error))
            return false;

        SetRunKeyEnabled(runAtStartup);
        return true;
    }

    private static bool EnsureElevatedTask(out string? error)
    {
        error = null;

        string? exe = CurrentExe;
        if (string.IsNullOrWhiteSpace(exe))
        {
            error = "Could not determine the SmartVol executable path.";
            return false;
        }

        // Already registered for this exact executable: nothing to do, so the
        // user is not asked for elevation on every settings save.
        if (IsElevatedTaskInstalled() &&
            string.Equals(ReadRecordedTaskExe(), exe, StringComparison.OrdinalIgnoreCase))
            return true;

        string? xmlPath = null;
        try
        {
            xmlPath = WriteTaskXml(exe);
        }
        catch (Exception ex)
        {
            AppLogger.Error("Could not write the scheduled-task definition", ex);
            error = "Could not prepare the scheduled task: " + ex.Message;
            return false;
        }

        try
        {
            string arguments = $"/Create /TN \"{TaskName}\" /XML \"{xmlPath}\" /F";
            var (exitCode, output) = RunSchtasks(arguments);
            if (exitCode == 0 && IsElevatedTaskInstalled())
            {
                WriteRecordedTaskExe(exe);
                AppLogger.Info($"Elevated logon task '{TaskName}' created");
                return true;
            }

            AppLogger.Info(
                $"Creating the elevated task without elevation failed (exit {exitCode}): {FirstLine(output)}");

            if (NativeMethods.IsProcessElevated())
            {
                error = $"Task Scheduler refused to create the task: {FirstLine(output)}";
                return false;
            }

            // One UAC prompt; after that the task starts SmartVol elevated at
            // every sign-in without asking again.
            var (elevatedExit, elevatedOutput) = RunSchtasksElevated(arguments);
            if (IsElevatedTaskInstalled())
            {
                WriteRecordedTaskExe(exe);
                AppLogger.Info($"Elevated logon task '{TaskName}' created after elevation");
                return true;
            }

            error = elevatedExit == 1223
                ? "Elevation was cancelled — the scheduled task was not created."
                : $"Windows did not create the scheduled task: {FirstLine(elevatedOutput)}";

            AppLogger.Error("Elevated logon task creation failed: " + error);
            return false;
        }
        finally
        {
            TryDeleteFile(xmlPath);
        }
    }

    private static bool RemoveElevatedTask(out string? error)
    {
        error = null;

        string arguments = $"/Delete /TN \"{TaskName}\" /F";

        var (exitCode, output) = RunSchtasks(arguments);
        if (exitCode == 0 || !IsElevatedTaskInstalled())
        {
            ClearRecordedTaskExe();
            AppLogger.Info($"Elevated logon task '{TaskName}' removed");
            return true;
        }

        AppLogger.Info(
            $"Deleting the elevated task without elevation failed (exit {exitCode}): {FirstLine(output)}");

        if (NativeMethods.IsProcessElevated())
        {
            error = $"Task Scheduler refused to delete the task: {FirstLine(output)}";
            return false;
        }

        var (elevatedExit, elevatedOutput) = RunSchtasksElevated(arguments);
        if (!IsElevatedTaskInstalled())
        {
            ClearRecordedTaskExe();
            AppLogger.Info($"Elevated logon task '{TaskName}' removed after elevation");
            return true;
        }

        error = elevatedExit == 1223
            ? "Elevation was cancelled — the scheduled task is still installed."
            : $"Windows did not remove the scheduled task: {FirstLine(elevatedOutput)}";

        AppLogger.Error("Elevated task removal failed: " + error);
        return false;
    }

    /// <summary>
    /// Writes the task definition used for the elevated logon task to a temp
    /// file and returns its path. Used by <c>--diag-startup</c>.
    /// </summary>
    public static string WriteTaskDefinitionForDiagnostics()
    {
        string? exe = CurrentExe;
        if (string.IsNullOrWhiteSpace(exe))
            throw new InvalidOperationException("Unknown executable path.");

        return WriteTaskXml(exe);
    }

    /// <summary>Writes the task definition with "run at sign-in, highest rights".</summary>
    private static string WriteTaskXml(string exe)
    {
        string user = $"{Environment.UserDomainName}\\{Environment.UserName}";
        string workingDirectory = Path.GetDirectoryName(exe) ?? string.Empty;
        XNamespace ns = TaskXmlNamespace;

        var document = new XDocument(
            new XDeclaration("1.0", "UTF-16", null),
            new XElement(ns + "Task",
                new XAttribute("version", "1.2"),
                new XElement(ns + "RegistrationInfo",
                    new XElement(ns + "Description",
                        "SmartVol — per-app volume hotkeys, started elevated at sign-in."),
                    new XElement(ns + "URI", @"\" + TaskName)),
                new XElement(ns + "Triggers",
                    new XElement(ns + "LogonTrigger",
                        new XElement(ns + "Enabled", "true"),
                        new XElement(ns + "UserId", user),
                        // Give the shell/audio stack a moment to come up.
                        new XElement(ns + "Delay", "PT20S"))),
                new XElement(ns + "Principals",
                    new XElement(ns + "Principal",
                        new XAttribute("id", "Author"),
                        new XElement(ns + "UserId", user),
                        new XElement(ns + "LogonType", "InteractiveToken"),
                        new XElement(ns + "RunLevel", "HighestAvailable"))),
                new XElement(ns + "Settings",
                    new XElement(ns + "MultipleInstancesPolicy", "IgnoreNew"),
                    new XElement(ns + "DisallowStartIfOnBatteries", "false"),
                    new XElement(ns + "StopIfGoingOnBatteries", "false"),
                    new XElement(ns + "AllowHardTerminate", "true"),
                    new XElement(ns + "StartWhenAvailable", "false"),
                    new XElement(ns + "RunOnlyIfNetworkAvailable", "false"),
                    new XElement(ns + "IdleSettings",
                        new XElement(ns + "StopOnIdleEnd", "false"),
                        new XElement(ns + "RestartOnIdle", "false")),
                    new XElement(ns + "AllowStartOnDemand", "true"),
                    new XElement(ns + "Enabled", "true"),
                    new XElement(ns + "Hidden", "false"),
                    new XElement(ns + "RunOnlyIfIdle", "false"),
                    new XElement(ns + "WakeToRun", "false"),
                    // PT0S = no time limit: the app runs until sign-out.
                    new XElement(ns + "ExecutionTimeLimit", "PT0S"),
                    new XElement(ns + "Priority", "7")),
                new XElement(ns + "Actions",
                    new XAttribute("Context", "Author"),
                    new XElement(ns + "Exec",
                        new XElement(ns + "Command", $"\"{exe}\""),
                        new XElement(ns + "WorkingDirectory", workingDirectory)))));

        string path = Path.Combine(Path.GetTempPath(), $"smartvol-task-{Guid.NewGuid():N}.xml");
        var settings = new XmlWriterSettings
        {
            Encoding = Encoding.Unicode,
            Indent = true,
        };

        using var writer = XmlWriter.Create(path, settings);
        document.Save(writer);

        AppLogger.Info($"Wrote scheduled-task definition to {path}");
        return path;
    }

    private static (int ExitCode, string Output) RunSchtasks(string arguments)
    {
        var startInfo = new ProcessStartInfo(SchtasksPath, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        using var process = Process.Start(startInfo);
        if (process == null)
            return (-1, "Could not start schtasks.exe");

        string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        if (!process.WaitForExit(15000))
            return (-1, "schtasks.exe timed out");

        return (process.ExitCode, output.Trim());
    }

    private static (int ExitCode, string Output) RunSchtasksElevated(string arguments)
    {
        try
        {
            var startInfo = new ProcessStartInfo(SchtasksPath, arguments)
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            };

            using var process = Process.Start(startInfo);
            if (process == null)
                return (-1, "Could not start schtasks.exe");

            if (!process.WaitForExit(120_000))
                return (-1, "Elevation timed out");

            return (process.ExitCode, string.Empty);
        }
        catch (Win32Exception ex)
        {
            // 1223 = ERROR_CANCELLED: the user declined the UAC prompt.
            return (ex.NativeErrorCode, ex.Message);
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }

    private static string SchtasksPath => Path.Combine(Environment.SystemDirectory, "schtasks.exe");

    private static string FirstLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "(no output)";

        foreach (string line in text.Split('\n'))
        {
            string trimmed = line.Trim();
            if (trimmed.Length > 0)
                return trimmed;
        }

        return "(no output)";
    }

    private static string? ReadRecordedTaskExe()
    {
        try
        {
            return File.Exists(RecordedTaskExeFile)
                ? File.ReadAllText(RecordedTaskExeFile).Trim()
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static void WriteRecordedTaskExe(string exe)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(RecordedTaskExeFile)!);
            File.WriteAllText(RecordedTaskExeFile, exe);
        }
        catch (Exception ex)
        {
            AppLogger.Error("Could not remember the scheduled-task executable path", ex);
        }
    }

    private static void ClearRecordedTaskExe()
    {
        try
        {
            if (File.Exists(RecordedTaskExeFile))
                File.Delete(RecordedTaskExeFile);
        }
        catch (Exception ex)
        {
            AppLogger.Error("Could not clear the scheduled-task executable path", ex);
        }
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Temp file — ignore.
        }
    }
}
