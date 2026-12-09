using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows.Forms;
using Microsoft.Win32;

internal static class WindowsInstaller
{
    [STAThread]
    private static int Main()
    {
        Application.EnableVisualStyles();
        try
        {
            string defaultPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "flickSnap");
            string existingPath = FindInstallation(defaultPath);
            using (var picker = new FolderBrowserDialog())
            {
                picker.Description = "Choose a dedicated folder for flickSnap.";
                picker.SelectedPath = existingPath ?? defaultPath;
                picker.ShowNewFolderButton = true;
                while (picker.ShowDialog() == DialogResult.OK)
                {
                    string path = Path.GetFullPath(picker.SelectedPath).TrimEnd(Path.DirectorySeparatorChar);
                    if (existingPath != null && !SamePath(path, existingPath))
                    {
                        ShowError("flickSnap is already installed in " + existingPath
                            + ". Uninstall that copy first to move the app.");
                        continue;
                    }
                    if (existingPath == null && (SamePath(path, Path.GetPathRoot(picker.SelectedPath))
                        || (Directory.Exists(path) && Directory.GetFileSystemEntries(path).Length != 0
                            && !SamePath(path, defaultPath))))
                    {
                        ShowError("Choose an empty folder or create a new folder for flickSnap.");
                        continue;
                    }
                    return Install(path);
                }
            }
            return 0;
        }
        catch (Exception error)
        {
            ShowError(error.Message);
            return 1;
        }
    }

    private static string FindInstallation(string defaultPath)
    {
        using (var key = Registry.CurrentUser.OpenSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Uninstall\flickSnap"))
        {
            string location = key == null ? null : key.GetValue("InstallLocation") as string;
            if (!String.IsNullOrEmpty(location) && Path.IsPathRooted(location)
                && File.Exists(Path.Combine(location, "Update.exe")))
                return location;
        }
        return File.Exists(Path.Combine(defaultPath, "Update.exe")) ? defaultPath : null;
    }

    private static bool SamePath(string first, string second)
    {
        return String.Equals(first.TrimEnd(Path.DirectorySeparatorChar),
            second.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
    }

    private static int Install(string path)
    {
        string scratch = Path.Combine(Path.GetTempPath(), "flickSnap-Setup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        string setup = Path.Combine(scratch, "Setup.exe");
        try
        {
            using (var payload = Assembly.GetExecutingAssembly().GetManifestResourceStream("VelopackSetup"))
            using (var file = new FileStream(setup, FileMode.CreateNew, FileAccess.Write))
                payload.CopyTo(file);

            var start = new ProcessStartInfo(setup, "--installto \"" + path + "\"")
            {
                UseShellExecute = false,
                WorkingDirectory = scratch
            };
            using (var process = Process.Start(start))
            {
                process.WaitForExit();
                return process.ExitCode;
            }
        }
        finally
        {
            File.Delete(setup);
            Directory.Delete(scratch);
        }
    }

    private static void ShowError(string message)
    {
        MessageBox.Show(message, "flickSnap Setup", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }
}
