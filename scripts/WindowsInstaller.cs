using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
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
            string path;
            while ((path = PickFolder(existingPath ?? defaultPath)) != null)
            {
                if (!Directory.Exists(path))
                {
                    ShowError("The selected folder no longer exists. Select it again using its current name.");
                    continue;
                }
                if (existingPath != null && !SamePath(path, existingPath))
                {
                    ShowError("flickSnap is already installed in " + existingPath
                        + ". Uninstall that copy first to move the app.");
                    continue;
                }
                if (existingPath == null && (SamePath(path, Path.GetPathRoot(path))
                    || (Directory.GetFileSystemEntries(path).Length != 0 && !SamePath(path, defaultPath))))
                {
                    ShowError("Choose an empty folder or create a new folder for flickSnap.");
                    continue;
                }
                return Install(path.TrimEnd(Path.DirectorySeparatorChar));
            }
            return 0;
        }
        catch (Exception error)
        {
            ShowError(error.Message);
            return 1;
        }
    }

    private static string PickFolder(string initialPath)
    {
        const uint pickFolders = 0x20, forceFileSystem = 0x40, pathMustExist = 0x800;
        const uint fileSystemPath = 0x80058000;
        const int cancelled = unchecked((int)0x800704C7);
        var picker = (IFileDialog)new FileOpenDialog();
        try
        {
            uint options;
            picker.GetOptions(out options);
            picker.SetOptions(options | pickFolders | forceFileSystem | pathMustExist);
            picker.SetTitle("Choose a dedicated folder for flickSnap");

            var startFolder = Directory.Exists(initialPath) ? initialPath : Path.GetDirectoryName(initialPath);
            var itemId = typeof(IShellItem).GUID;
            IShellItem initialItem;
            if (SHCreateItemFromParsingName(startFolder, IntPtr.Zero, ref itemId, out initialItem) == 0)
            {
                try { picker.SetFolder(initialItem); }
                finally { Marshal.ReleaseComObject(initialItem); }
            }

            int result = picker.Show(IntPtr.Zero);
            if (result == cancelled)
                return null;
            Marshal.ThrowExceptionForHR(result);
            IShellItem selected;
            picker.GetResult(out selected);
            try
            {
                IntPtr name;
                selected.GetDisplayName(fileSystemPath, out name);
                try { return Marshal.PtrToStringUni(name); }
                finally { Marshal.FreeCoTaskMem(name); }
            }
            finally { Marshal.ReleaseComObject(selected); }
        }
        finally { Marshal.ReleaseComObject(picker); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr bindContext,
        ref Guid interfaceId, [MarshalAs(UnmanagedType.Interface)] out IShellItem item);

    [ComImport, Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7")]
    private class FileOpenDialog { }

    // Keep the native vtable order. Unused slots only preserve the layout.
    [ComImport, Guid("42F85136-DB7E-439C-85F1-E4075D135FC8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileDialog
    {
        [PreserveSig] int Show(IntPtr owner);
        void SetFileTypes();
        void SetFileTypeIndex();
        void GetFileTypeIndex();
        void Advise();
        void Unadvise();
        void SetOptions(uint options);
        void GetOptions(out uint options);
        void SetDefaultFolder();
        void SetFolder(IShellItem folder);
        void GetFolder();
        void GetCurrentSelection();
        void SetFileName();
        void GetFileName();
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
        void SetOkButtonLabel();
        void SetFileNameLabel();
        void GetResult(out IShellItem result);
    }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler();
        void GetParent();
        void GetDisplayName(uint format, out IntPtr name);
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
