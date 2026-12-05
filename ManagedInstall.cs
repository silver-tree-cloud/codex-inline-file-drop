using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

internal sealed class CodexLocation
{
    private static readonly string LocalData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    public readonly string Directory;
    public readonly string PackageFamily;

    private CodexLocation(string directory, string packageFamily)
    {
        Directory = directory;
        PackageFamily = packageFamily;
    }

    public string DefaultDirectory
    {
        get
        {
            if (!String.IsNullOrEmpty(PackageFamily))
                return Path.Combine(LocalData, "Packages", PackageFamily, "LocalState", "CodexInlineDrop");
            if (!String.IsNullOrEmpty(Directory) && !IsProtected(Directory))
                return Path.Combine(Directory, "CodexInlineDrop");
            return Path.Combine(LocalData, "CodexInlineDrop");
        }
    }

    public string DetectionMessage
    {
        get
        {
            if (!String.IsNullOrEmpty(PackageFamily))
                return "已找到商店版 Codex。默认使用它的用户数据目录。";
            if (!String.IsNullOrEmpty(Directory))
                return IsProtected(Directory) ? "已找到 Codex。默认使用当前用户的应用数据目录。"
                    : "已找到 Codex。默认使用其所在目录下的文件夹。";
            return "暂未找到 Codex。默认使用当前用户的应用数据目录。";
        }
    }

    public static bool IsInFolder(string path, string parent)
    {
        if (String.IsNullOrEmpty(parent))
            return false;
        string folder = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return (Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar)
            .StartsWith(folder, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsProtected(string path)
    {
        return IsInFolder(path, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles))
            || IsInFolder(path, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86))
            || IsInFolder(path, Environment.GetFolderPath(Environment.SpecialFolder.Windows))
            || path.Split(Path.DirectorySeparatorChar).Any(part =>
                part.Equals("WindowsApps", StringComparison.OrdinalIgnoreCase));
    }

    public static CodexLocation Detect()
    {
        CodexLocation packaged = ReadStoreRegistration();
        if (packaged != null)
            return packaged;

        foreach (string name in new[] { "ChatGPT", "Codex" })
        {
            foreach (Process process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    try
                    {
                        if (process.MainWindowHandle != IntPtr.Zero && IsDesktopBinary(process.MainModule.FileName))
                            return new CodexLocation(Path.GetDirectoryName(process.MainModule.FileName), null);
                    }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }
                }
            }
        }

        foreach (RegistryKey hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            foreach (string name in new[] { "ChatGPT.exe", "Codex.exe", "chatgpt-desktop.exe" })
            {
                using (RegistryKey key = hive.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\App Paths\" + name))
                {
                    string path = key == null ? null : key.GetValue("") as string;
                    if (path != null && IsDesktopBinary(path.Trim('"')))
                        return new CodexLocation(Path.GetDirectoryName(path.Trim('"')), null);
                }
            }
        }
        return new CodexLocation(null, null);
    }

    private static bool IsDesktopBinary(string path)
    {
        if (!File.Exists(path))
            return false;
        FileVersionInfo info = FileVersionInfo.GetVersionInfo(path);
        return (info.CompanyName ?? "").IndexOf("OpenAI", StringComparison.OrdinalIgnoreCase) >= 0 &&
            ((info.ProductName ?? "").IndexOf("ChatGPT", StringComparison.OrdinalIgnoreCase) >= 0 ||
             (info.ProductName ?? "").IndexOf("Codex", StringComparison.OrdinalIgnoreCase) >= 0);
    }

    private static CodexLocation ReadStoreRegistration()
    {
        const int insufficientBuffer = 122;
        foreach (string family in new[] { "OpenAI.Codex_2p2nqsd0c76g0", "OpenAI.ChatGPT-Desktop_2p2nqsd0c76g0",
            "OpenAI.ChatGPT_2p2nqsd0c76g0" })
        {
            uint count = 0, length = 0;
            if (GetPackagesByPackageFamily(family, ref count, null, ref length, IntPtr.Zero) != insufficientBuffer ||
                count == 0 || length == 0)
                continue;
            var names = new IntPtr[count];
            IntPtr characters = Marshal.AllocHGlobal(checked((int)length * sizeof(char)));
            try
            {
                if (GetPackagesByPackageFamily(family, ref count, names, ref length, characters) != 0)
                    continue;
                foreach (IntPtr name in names.Take((int)count))
                {
                    string fullName = Marshal.PtrToStringUni(name);
                    uint pathLength = 0;
                    if (String.IsNullOrEmpty(fullName) ||
                        GetPackagePathByFullName(fullName, ref pathLength, null) != insufficientBuffer)
                        continue;
                    var path = new StringBuilder((int)pathLength);
                    if (GetPackagePathByFullName(fullName, ref pathLength, path) == 0)
                        return new CodexLocation(path.ToString(), family);
                }
            }
            finally { Marshal.FreeHGlobal(characters); }
        }
        return null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackagesByPackageFamily(string family, ref uint count, [Out] IntPtr[] names,
        ref uint length, IntPtr characters);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackagePathByFullName(string name, ref uint pathLength, StringBuilder path);
}

internal static class Installation
{
    public const string WorkerMutex = @"Local\CodexInlineDrop";
    public const string StopWorker = @"Local\CodexInlineDrop.v3.stopWorker";
    private const string WatcherMutex = @"Local\CodexInlineDrop.v3.watcher";
    private const string StopWatcher = @"Local\CodexInlineDrop.v3.stopWatcher";
    private const string RegistryPath = @"Software\CodexInlineDrop";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "CodexInlineDropWatcher";
    public const string WorkerName = "CodexInlineDrop.exe";
    public const string WatcherName = "CodexInlineDropWatcher.exe";

    public static bool IsInstalledProgram(string executable, string directory, string program)
    {
        return !String.IsNullOrEmpty(directory) &&
            String.Equals(executable, Path.Combine(directory, program), StringComparison.OrdinalIgnoreCase);
    }

    public static string ReadValue(string name)
    {
        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RegistryPath))
            return key == null ? null : key.GetValue(name) as string;
    }

    public static bool TrySaveValue(string name, string value)
    {
        try
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RegistryPath))
                key.SetValue(name, value, RegistryValueKind.String);
            return true;
        }
        catch (UnauthorizedAccessException) { return false; }
        catch (IOException) { return false; }
        catch (SecurityException) { return false; }
    }

    public static string ValidateDirectory(string proposed)
    {
        if (String.IsNullOrWhiteSpace(proposed) || !Path.IsPathRooted(proposed) ||
            (proposed.Length >= 2 && proposed[1] == ':' && (proposed.Length == 2 ||
            (proposed[2] != '\\' && proposed[2] != '/'))) || proposed.StartsWith("\\", StringComparison.Ordinal))
            throw new IOException("请选择本机上的完整路径。");
        string path = Path.GetFullPath(proposed).TrimEnd(Path.DirectorySeparatorChar);
        if (path.Length < 3 || path.Split(Path.DirectorySeparatorChar).Any(part =>
            part.Equals("WindowsApps", StringComparison.OrdinalIgnoreCase)))
            throw new IOException("请选择可写文件夹，避开磁盘根目录和 WindowsApps。");
        return path;
    }

    public static void InstallTo(string path)
    {
        string source = Application.ExecutablePath;
        string previous = ReadValue("InstallDirectory");
        string worker = Path.Combine(path, WorkerName);
        string watcher = Path.Combine(path, WatcherName);
        if (String.Equals(source, worker, StringComparison.OrdinalIgnoreCase) ||
            String.Equals(source, watcher, StringComparison.OrdinalIgnoreCase))
            throw new IOException("请从当前安装目录之外打开下载的安装程序。");
        if (!String.Equals(previous, path, StringComparison.OrdinalIgnoreCase) &&
            (File.Exists(worker) || File.Exists(watcher)))
            throw new IOException("所选目录已有同名程序，请选择其他文件夹。");

        StopInstalledProcesses();
        Directory.CreateDirectory(path);
        // Stage both copies before replacing files from an existing installation.
        string staging = Path.Combine(path, Guid.NewGuid().ToString("N") + ".setup");
        try
        {
            File.Copy(source, staging);
            using (RegistryKey run = Registry.CurrentUser.CreateSubKey(RunKey))
            using (RegistryKey state = Registry.CurrentUser.CreateSubKey(RegistryPath))
            {
                CopyProgram(staging, worker);
                CopyProgram(staging, watcher);
                state.SetValue("InstallDirectory", path, RegistryValueKind.String);
                run.SetValue(RunValue, WatcherCommand(watcher), RegistryValueKind.String);
            }
        }
        catch
        {
            if (!String.IsNullOrEmpty(previous) && File.Exists(Path.Combine(previous, WatcherName)))
                TryLaunch(Path.Combine(previous, WatcherName), "--watch");
            throw;
        }
        finally
        {
            if (File.Exists(staging))
                File.Delete(staging);
        }

        if (!TryLaunch(watcher, "--watch"))
            throw new IOException("文件和登录启动项已安装，当前未能启动联动。可重新登录 Windows 后生效。");
        if (!String.IsNullOrEmpty(previous) && !String.Equals(previous, path, StringComparison.OrdinalIgnoreCase))
            RemovePrograms(previous);
    }

    public static string WatcherCommand(string program)
    {
        return "\"" + program + "\" --watch";
    }

    public static void Uninstall()
    {
        string previous = ReadValue("InstallDirectory");
        if (String.IsNullOrEmpty(previous))
            return;
        if (CodexLocation.IsInFolder(Application.ExecutablePath, previous))
            throw new IOException("请从当前安装目录之外打开下载的安装程序，再卸载。");
        StopInstalledProcesses();
        using (RegistryKey run = Registry.CurrentUser.OpenSubKey(RunKey, true))
        {
            if (run != null)
                run.DeleteValue(RunValue, false);
        }
        RemovePrograms(previous);
        Registry.CurrentUser.DeleteSubKey(RegistryPath, false);
    }

    private static void RemovePrograms(string path)
    {
        File.Delete(Path.Combine(path, WorkerName));
        File.Delete(Path.Combine(path, WatcherName));
    }

    private static void CopyProgram(string source, string destination)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.Copy(source, destination, true);
                return;
            }
            catch (IOException)
            {
                if (attempt >= 4)
                    throw;
                Thread.Sleep(120);
            }
        }
    }

    private static void StopInstalledProcesses()
    {
        Stop(StopWatcher, WatcherMutex);
        Stop(StopWorker, WorkerMutex);
    }

    private static void Stop(string signal, string gate)
    {
        Mutex mutex;
        if (!Mutex.TryOpenExisting(gate, out mutex))
            return;
        using (mutex)
        {
            EventWaitHandle stop;
            if (EventWaitHandle.TryOpenExisting(signal, out stop))
            {
                using (stop)
                    stop.Set();
            }
            try
            {
                if (!mutex.WaitOne(2200))
                    throw new IOException("请从 Windows 通知区域退出正在运行的旧版拖放程序，然后重试。");
            }
            catch (AbandonedMutexException) { }
            mutex.ReleaseMutex();
        }
    }

    public static int RunWatcher()
    {
        bool first;
        using (var mutex = new Mutex(true, WatcherMutex, out first))
        {
            if (!first)
                return 0;
            using (var stop = new EventWaitHandle(false, EventResetMode.ManualReset, StopWatcher))
            {
                string worker = Path.Combine(Application.StartupPath, WorkerName);
                var lifecycle = new LaunchOnOpen(() => TryLaunch(worker, "--managed"));
                while (!stop.WaitOne(550))
                    lifecycle.Observe(Native.FindCodexWindow(IntPtr.Zero, true) != IntPtr.Zero, Native.Now);
            }
        }
        return 0;
    }

    private static bool TryLaunch(string path, string arguments)
    {
        try
        {
            using (Process process = Process.Start(new ProcessStartInfo(path, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(path)
            }))
                return process != null;
        }
        catch (Win32Exception) { return false; }
        catch (InvalidOperationException) { return false; }
    }
}

internal sealed class LaunchOnOpen
{
    private readonly Func<bool> start;
    private bool started;
    private long absentSince = -1;
    private long retryAt;

    public LaunchOnOpen(Func<bool> start) { this.start = start; }

    public void Observe(bool hasWindow, long now)
    {
        if (!hasWindow)
        {
            if (absentSince < 0)
                absentSince = now;
            if (now - absentSince >= 1500)
                started = false;
            return;
        }

        if (absentSince >= 0 && now - absentSince >= 1500)
            started = false;
        absentSince = -1;
        if (!started && now >= retryAt)
        {
            started = start();
            retryAt = now + 2500;
        }
    }
}

internal sealed class SetupWindow : Form
{
    private readonly TextBox destination = new TextBox();
    private readonly Button install = new Button();
    private readonly Button uninstall = new Button();
    private readonly Label status = new Label();

    public SetupWindow()
    {
        CodexLocation codex = CodexLocation.Detect();
        Text = "Codex 句中文件拖放 v3.2 安装";
        Icon = SystemIcons.Application;
        Font = new Font("Microsoft YaHei UI", 10F);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterScreen;
        MaximizeBox = false;
        ClientSize = new Size(615, 273);
        var title = new Label { Text = "Codex 句中文件拖放", Font = new Font(Font.FontFamily, 16F, FontStyle.Bold),
            AutoSize = true, Location = new Point(23, 19) };
        var detected = new Label { Text = codex.DetectionMessage, AutoEllipsis = true,
            Bounds = new Rectangle(25, 64, 560, 29) };
        var folderLabel = new Label { Text = "安装位置", AutoSize = true, Location = new Point(25, 103) };
        destination.Bounds = new Rectangle(25, 131, 470, 30);
        destination.Text = Installation.ReadValue("InstallDirectory") ?? codex.DefaultDirectory;
        var browse = new Button { Text = "浏览…", Bounds = new Rectangle(508, 129, 78, 33) };
        browse.Click += delegate
        {
            using (var picker = new FolderBrowserDialog())
            {
                picker.Description = "选择辅助程序的安装文件夹";
                if (Directory.Exists(destination.Text))
                    picker.SelectedPath = destination.Text;
                if (picker.ShowDialog(this) == DialogResult.OK)
                    destination.Text = picker.SelectedPath;
            }
        };
        status.Text = "安装后，辅助程序会跟随 Codex 桌面窗口在后台运行。";
        status.Bounds = new Rectangle(25, 174, 560, 44);
        install.Text = "安装";
        install.Bounds = new Rectangle(476, 222, 110, 35);
        install.Click += delegate
        {
            if (Run(() => Installation.InstallTo(Installation.ValidateDirectory(destination.Text)),
                "已安装。"))
                Close();
        };
        uninstall.Text = "卸载现有版本";
        uninstall.Enabled = Installation.ReadValue("InstallDirectory") != null;
        uninstall.Bounds = new Rectangle(25, 222, 152, 35);
        uninstall.Click += delegate { Run(Installation.Uninstall, "已卸载辅助程序和登录启动项。"); };
        AcceptButton = install;
        Controls.AddRange(new Control[] { title, detected, folderLabel, destination, browse, status, install, uninstall });
    }

    private bool Run(Action action, string success)
    {
        try
        {
            UseWaitCursor = true;
            action();
            status.Text = success;
            return true;
        }
        catch (Exception error)
        {
            if (!(error is IOException || error is UnauthorizedAccessException || error is SecurityException ||
                error is ArgumentException || error is NotSupportedException))
                throw;
            status.Text = error.Message;
            return false;
        }
        finally
        {
            UseWaitCursor = false;
            uninstall.Enabled = Installation.ReadValue("InstallDirectory") != null;
        }
    }
}
