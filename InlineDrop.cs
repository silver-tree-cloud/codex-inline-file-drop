using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.SequenceEqual(new[] { "--self-test" }))
            return SelfTest.Run();

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        string installDirectory = args.Length == 0 ? Installation.ReadValue("InstallDirectory") : null;
        if (args.SequenceEqual(new[] { "--watch" }) ||
            Installation.IsInstalledProgram(Application.ExecutablePath, installDirectory, Installation.WatcherName))
            return Installation.RunWatcher();
        if (!args.SequenceEqual(new[] { "--managed" }) &&
            !Installation.IsInstalledProgram(Application.ExecutablePath, installDirectory, Installation.WorkerName))
        {
            Application.Run(new SetupWindow());
            return 0;
        }

        if (Native.FindCodexWindow(IntPtr.Zero, true) == IntPtr.Zero)
            return 0;
        bool first;
        using (var mutex = new Mutex(true, Installation.WorkerMutex, out first))
        {
            if (!first)
                return 0;
            using (var shutdown = new EventWaitHandle(false, EventResetMode.ManualReset, Installation.StopWorker))
            using (var window = new ControlWindow(shutdown))
            using (var context = new ApplicationContext())
            {
                IntPtr handle = window.Handle;
                window.FormClosed += delegate { context.ExitThread(); };
                Application.Run(context);
            }
        }
        return 0;
    }
}

internal sealed class ControlWindow : Form
{
    private readonly Button bind = new Button();
    private readonly CheckBox useFullPath = new CheckBox();
    private readonly Label status = new Label();
    private readonly System.Windows.Forms.Timer monitor = new System.Windows.Forms.Timer { Interval = 25 };
    private readonly System.Windows.Forms.Timer lifecycle = new System.Windows.Forms.Timer { Interval = 550 };
    private readonly NotifyIcon tray = new NotifyIcon();
    private readonly DropWindow dropWindow = new DropWindow();
    private readonly MouseDragTracker drag = new MouseDragTracker();
    private Target target;
    private PendingPaste pending;
    private IDataObject previousClipboard;
    private uint clipboardSequence;
    private long restoreAt;
    private bool dropConsumed;
    private bool exit;
    private long dropGraceUntil;
    private readonly EventWaitHandle shutdown;
    private long absentSince = -1;
    private RegionSelector activeSelector;
    private Task<Rectangle> inputScan;
    private IntPtr scannedWindow;
    private Rectangle scannedClient;
    private uint scannedDpi;
    private IntPtr observedWindow;
    private bool automaticLocated;
    private bool manualOverride;
    private int missingScans;

    public ControlWindow(EventWaitHandle shutdown)
    {
        this.shutdown = shutdown;
        Text = "Codex 句中文件拖放 v3.2";
        Icon = SystemIcons.Application;
        ShowInTaskbar = false;
        Font = new Font("Microsoft YaHei UI", 10F);
        ClientSize = new Size(494, 270);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;

        var title = new Label
        {
            Text = "把文件拖进句子",
            Font = new Font(Font.FontFamily, 18F, FontStyle.Bold),
            Location = new Point(22, 18),
            AutoSize = true
        };
        var instructions = new Label
        {
            Text = "从资源管理器把文件拖到 Codex 正文中。",
            Location = new Point(24, 62),
            Size = new Size(448, 42)
        };
        bind.Text = "手动框选输入框";
        bind.Location = new Point(24, 111);
        bind.Size = new Size(192, 36);
        bind.Click += BindTarget;
        var hide = new Button { Text = "隐藏到通知区域", Location = new Point(229, 111), Size = new Size(150, 36) };
        hide.Click += delegate { Hide(); };
        useFullPath.Text = "插入完整路径（文件标签显示异常时使用）";
        useFullPath.Checked = Installation.ReadValue("FullPath") == "1";
        useFullPath.CheckedChanged += delegate
        {
            if (!Installation.TrySaveValue("FullPath", useFullPath.Checked ? "1" : "0"))
                status.Text = "本次已切换插入方式。Windows 未能保存这项设置。";
        };
        useFullPath.Location = new Point(24, 162);
        useFullPath.Size = new Size(450, 26);
        status.Text = "正在自动识别 Codex 输入框。";
        status.Location = new Point(24, 204);
        status.Size = new Size(446, 49);
        Controls.AddRange(new Control[] { title, instructions, bind, hide, useFullPath, status });

        var menu = new ContextMenuStrip();
        menu.Items.Add("打开设置", null, delegate { OpenSettings(); });
        menu.Items.Add("自动识别输入框", null, delegate { ResumeAutomaticDetection(); });
        menu.Items.Add("手动框选输入框", null, BindTarget);
        menu.Items.Add("退出本次", null, delegate { ExitWorker(); });
        tray.Icon = Icon;
        tray.Text = Text;
        tray.ContextMenuStrip = menu;
        tray.Visible = true;
        tray.DoubleClick += delegate { OpenSettings(); };

        dropWindow.FilesDropped += QueuePaste;
        monitor.Tick += Tick;
        monitor.Start();
        lifecycle.Tick += TickLifecycle;
        lifecycle.Start();
        FormClosing += OnClosing;
    }

    private void TickLifecycle(object sender, EventArgs args)
    {
        if (shutdown.WaitOne(0))
        {
            ExitWorker();
            return;
        }
        IntPtr hwnd = Native.FindCodexWindow(target == null ? IntPtr.Zero : target.Window, true);
        if (hwnd == IntPtr.Zero)
        {
            if (absentSince < 0)
                absentSince = Native.Now;
            else if (Native.Now - absentSince >= 1500)
                ExitWorker();
            return;
        }

        absentSince = -1;
        Rectangle bounds = Native.ClientBounds(hwnd);
        if (bounds.IsEmpty || activeSelector != null)
            return;

        if (observedWindow != hwnd)
        {
            observedWindow = hwnd;
            ResumeAutomaticDetection();
        }
        if (pending != null || dropWindow.Visible)
            return;

        Rectangle previous = target == null ? Rectangle.Empty : target.CurrentRegion();
        if (manualOverride && !previous.IsEmpty)
            return;
        manualOverride = false;
        if (previous.IsEmpty)
            target = null;

        uint dpi = Native.GetDpiForWindow(hwnd);
        if (inputScan != null)
        {
            if (!inputScan.IsCompleted)
                return;
            Rectangle result = inputScan.Status == TaskStatus.RanToCompletion ? inputScan.Result : Rectangle.Empty;
            inputScan = null;
            if (scannedWindow == hwnd && scannedClient == bounds && scannedDpi == dpi)
                ApplyDetection(hwnd, bounds, previous, result);
        }
        scannedWindow = hwnd;
        scannedClient = bounds;
        scannedDpi = dpi;
        inputScan = Task.Run(() => ComposerLocator.Locate(hwnd, bounds, dpi, previous));
    }

    private void ApplyDetection(IntPtr hwnd, Rectangle bounds, Rectangle previous, Rectangle result)
    {
        if (!result.IsEmpty && drag.Start())
        {
            if (target == null || previous != result)
                target = new Target(hwnd, bounds, result);
            automaticLocated = true;
            missingScans = 0;
            status.Text = "已自动识别当前 Codex 输入框。";
            return;
        }

        if (automaticLocated)
            target = null;
        if (missingScans < 3)
        {
            missingScans++;
            if (!automaticLocated && missingScans == 3)
            {
                Target saved = Target.FromSaved(hwnd, bounds, Installation.ReadValue("Calibration"));
                if (saved != null && drag.Start())
                    target = saved;
            }
        }
        status.Text = target != null ? "已使用上次手动框选的输入区。" :
            "等待识别输入框。如有需要，可手动框选。";
    }

    private void ResumeAutomaticDetection()
    {
        manualOverride = false;
        automaticLocated = false;
        missingScans = 0;
        target = null;
        // A scan already in flight may be for the previous layout.
        scannedWindow = IntPtr.Zero;
        status.Text = "正在自动识别 Codex 输入框。";
    }

    private void ExitWorker()
    {
        exit = true;
        if (activeSelector != null)
            activeSelector.DialogResult = DialogResult.Cancel;
        Close();
    }

    private void BindTarget(object sender, EventArgs args)
    {
        IntPtr hwnd = Native.FindCodexWindow(target == null ? IntPtr.Zero : target.Window);
        if (hwnd == IntPtr.Zero)
        {
            OpenSettings();
            status.Text = "没有找到可见的 Codex 窗口。请打开桌面版后重试。";
            return;
        }

        monitor.Stop();
        dropWindow.Hide();
        Hide();
        Native.SetForegroundWindow(hwnd);
        try
        {
            Rectangle bounds = Native.ClientBounds(hwnd);
            if (bounds.IsEmpty)
            {
                OpenSettings();
                status.Text = "请先还原 Codex 窗口，再框选输入框。";
                return;
            }
            using (var selector = new RegionSelector(bounds))
            {
                activeSelector = selector;
                if (selector.ShowDialog() != DialogResult.OK)
                {
                    if (!exit)
                        OpenSettings();
                    return;
                }
                if (bounds != Native.ClientBounds(hwnd))
                {
                    OpenSettings();
                    status.Text = "框选时 Codex 窗口发生了变化。请重新框选。";
                    return;
                }
                if (!drag.Start())
                {
                    OpenSettings();
                    status.Text = "Windows 未能启用拖放监听。请重启辅助程序后重试。";
                    return;
                }
                target = new Target(hwnd, bounds, selector.Selection);
                manualOverride = true;
                status.Text = Installation.TrySaveValue("Calibration", target.Serialize())
                    ? "已就绪。若调整窗口大小或改变输入框位置，请重新框选。"
                    : "已就绪。Windows 未能保存这次框选。";
                Native.SetForegroundWindow(hwnd);
            }
        }
        finally
        {
            activeSelector = null;
            drag.Reset();
            dropGraceUntil = 0;
            if (!exit)
                monitor.Start();
        }
    }

    private void Tick(object sender, EventArgs args)
    {
        if (clipboardSequence != 0 && Native.Now >= restoreAt)
            RestoreClipboard();
        if (pending != null)
        {
            if (Native.Now >= pending.ReadyAt &&
                (!Native.AnyModifierDown() || Native.Now >= pending.CancelAt))
                AdvancePaste();
            return;
        }

        if (drag.TakeStarted())
        {
            dropConsumed = false;
            dropGraceUntil = 0;
        }
        Point cursor = Cursor.Position;
        bool active = drag.IsFileDrag(cursor);
        if (!active)
        {
            // The physical button-up arrives before Explorer finishes its OLE Drop call.
            if (Native.Now >= dropGraceUntil)
                dropWindow.Hide();
            return;
        }
        if (dropConsumed || target == null)
        {
            dropWindow.Hide();
            return;
        }
        Rectangle region = target.CurrentRegion();
        if (region.IsEmpty || !region.Contains(cursor))
        {
            dropWindow.Hide();
            return;
        }
        if (dropWindow.Visible && dropWindow.Bounds != region)
            dropWindow.Hide();
        if (!dropWindow.Visible && Native.RootAt(cursor) == target.Window)
            dropWindow.ShowAt(region);
        if (dropWindow.Visible)
            dropGraceUntil = Native.Now + 275;
    }

    private void QueuePaste(string[] dropped, Point point)
    {
        dropConsumed = true;
        dropWindow.Hide();
        dropGraceUntil = 0;
        if (target == null || !target.CurrentRegion().Contains(point))
            return;

        string[] paths = FilePayload.ExistingPaths(dropped);
        if (paths.Length == 0)
            return;
        if (paths.Sum(path => (long)path.Length + 3) >= 4950)
        {
            status.Text = "文件路径总长度过长，请分批拖入。";
            return;
        }
        pending = new PendingPaste(target, point, paths, useFullPath.Checked);
    }

    private void AdvancePaste()
    {
        PendingPaste request = pending;
        pending = null;
        if (Native.AnyModifierDown() || Native.KeyDown(Native.LeftButton) ||
            request.Target != target || !request.Target.CurrentRegion().Contains(request.Point) ||
            Native.RootAt(request.Point) != request.Target.Window)
        {
            status.Text = "插入已取消。请再次拖到输入框中需要插入的位置。";
            return;
        }

        if (!request.CaretClickQueued)
        {
            // Send a single queued move/click at the original release point.
            if (!Target.CloseEnough(request.Point, Cursor.Position) || !Native.ClickAt(request.Point))
            {
                status.Text = "未能聚焦 Codex 输入框。请重新拖放。";
                return;
            }
            request.CaretClickQueued = true;
            request.ReadyAt = Native.Now + 80;
            pending = request;
            return;
        }
        if (Native.GetForegroundWindow() != request.Target.Window)
        {
            status.Text = "未能聚焦 Codex 输入框。请先点一下输入框，再重新拖放。";
            return;
        }

        try
        {
            RestoreClipboard();
            previousClipboard = Clipboard.GetDataObject();
            Clipboard.SetDataObject(FilePayload.ClipboardData(request.Paths, request.FullPath), true, 4, 30);
            clipboardSequence = Native.GetClipboardSequenceNumber();
            restoreAt = Native.Now + 700;
            if (Native.GetForegroundWindow() != request.Target.Window ||
                Native.GetClipboardSequenceNumber() != clipboardSequence || !Native.Paste())
            {
                RestoreClipboard();
                status.Text = "未能插入。请确认 Codex 输入框仍在前台，再重新拖放。";
            }
        }
        catch (ExternalException)
        {
            RestoreClipboard();
            previousClipboard = null;
            status.Text = "剪贴板正被其他程序占用。请稍后重新拖放。";
        }
    }

    private void RestoreClipboard()
    {
        if (clipboardSequence == 0)
            return;
        try
        {
            if (Native.GetClipboardSequenceNumber() == clipboardSequence)
            {
                if (previousClipboard == null)
                    Clipboard.Clear();
                else
                    Clipboard.SetDataObject(previousClipboard, true, 3, 30);
            }
        }
        catch (ExternalException)
        {
            status.Text = "未能恢复原剪贴板。";
        }
        finally
        {
            clipboardSequence = 0;
            previousClipboard = null;
        }
    }

    private void OpenSettings()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    private void OnClosing(object sender, FormClosingEventArgs args)
    {
        if (!exit && args.CloseReason == CloseReason.UserClosing)
        {
            args.Cancel = true;
            Hide();
            return;
        }
        monitor.Stop();
        lifecycle.Stop();
        RestoreClipboard();
        drag.Dispose();
        tray.Dispose();
        dropWindow.Dispose();
        monitor.Dispose();
        lifecycle.Dispose();
    }
}

internal sealed class Target
{
    public readonly IntPtr Window;
    private readonly Rectangle initialClient;
    private readonly Rectangle relative;
    private readonly uint dpi;

    public Target(IntPtr window, Rectangle client, Rectangle region)
    {
        Window = window;
        initialClient = client;
        relative = new Rectangle(region.X - client.X, region.Y - client.Y, region.Width, region.Height);
        dpi = Native.GetDpiForWindow(window);
    }

    public Rectangle CurrentRegion()
    {
        Rectangle client = Native.ClientBounds(Window);
        return Native.GetDpiForWindow(Window) == dpi
            ? Translate(initialClient, client, relative)
            : Rectangle.Empty;
    }

    public string Serialize()
    {
        return String.Join(",", new[] { (int)dpi, initialClient.Width, initialClient.Height, relative.X,
            relative.Y, relative.Width, relative.Height }.Select(value => value.ToString(CultureInfo.InvariantCulture)));
    }

    public static Target FromSaved(IntPtr window, Rectangle current, string value)
    {
        Rectangle region = RestoreRegion(current, Native.GetDpiForWindow(window), value);
        return region.IsEmpty ? null : new Target(window, current, region);
    }

    public static Rectangle RestoreRegion(Rectangle client, uint dpi, string value)
    {
        var fields = (value ?? "").Split(',');
        var parts = new int[7];
        if (fields.Length != parts.Length || client.IsEmpty || dpi == 0)
            return Rectangle.Empty;
        for (int i = 0; i < fields.Length; i++)
            if (!Int32.TryParse(fields[i], NumberStyles.None, CultureInfo.InvariantCulture, out parts[i]))
                return Rectangle.Empty;
        if (parts[0] != dpi || parts[1] != client.Width || parts[2] != client.Height ||
            parts[5] < 80 || parts[6] < 14 || parts[3] > client.Width - parts[5] ||
            parts[4] > client.Height - parts[6])
            return Rectangle.Empty;
        return new Rectangle(client.X + parts[3], client.Y + parts[4], parts[5], parts[6]);
    }

    public static Rectangle Translate(Rectangle initial, Rectangle current, Rectangle relative)
    {
        if (current.IsEmpty || current.Size != initial.Size)
            return Rectangle.Empty;
        return new Rectangle(current.X + relative.X, current.Y + relative.Y, relative.Width, relative.Height);
    }

    public static bool CloseEnough(Point point, Point current)
    {
        return Math.Abs(point.X - current.X) <= 64 && Math.Abs(point.Y - current.Y) <= 64;
    }
}

internal sealed class PendingPaste
{
    public readonly Target Target;
    public readonly Point Point;
    public readonly string[] Paths;
    public readonly bool FullPath;
    public long ReadyAt = Native.Now + 80;
    public readonly long CancelAt = Native.Now + 650;
    public bool CaretClickQueued;

    public PendingPaste(Target target, Point point, string[] paths, bool fullPath)
    {
        Target = target;
        Point = point;
        Paths = paths;
        FullPath = fullPath;
    }
}

internal sealed class RegionSelector : Form
{
    private Point start;
    private Rectangle selection;
    private bool dragging;
    public Rectangle Selection { get; private set; }

    public RegionSelector(Rectangle bounds)
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = bounds;
        ShowInTaskbar = false;
        TopMost = true;
        BackColor = Color.Black;
        Opacity = 0.48;
        DoubleBuffered = true;
        Cursor = Cursors.Cross;
        var caption = new Label
        {
            AutoSize = true,
            Text = "拖动鼠标框住可打字区域 · Esc 取消",
            Font = new Font("Microsoft YaHei UI", 14F, FontStyle.Bold),
            ForeColor = Color.White,
            Location = new Point(20, 18)
        };
        Controls.Add(caption);
    }

    protected override void OnMouseDown(MouseEventArgs args)
    {
        if (args.Button != MouseButtons.Left)
            return;
        dragging = true;
        start = args.Location;
        selection = Rectangle.Empty;
        Capture = true;
    }

    protected override void OnMouseMove(MouseEventArgs args)
    {
        if (!dragging)
            return;
        selection = ToRectangle(args.Location);
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs args)
    {
        if (!dragging)
            return;
        dragging = false;
        Capture = false;
        Rectangle selected = ToRectangle(args.Location);
        if (selected.Width < 80 || selected.Height < 14)
        {
            Invalidate();
            return;
        }
        Selection = RectangleToScreen(selected);
        DialogResult = DialogResult.OK;
    }

    protected override bool ProcessCmdKey(ref Message message, Keys key)
    {
        if (key != Keys.Escape)
            return base.ProcessCmdKey(ref message, key);
        DialogResult = DialogResult.Cancel;
        return true;
    }

    protected override void OnPaint(PaintEventArgs args)
    {
        base.OnPaint(args);
        if (selection.IsEmpty)
            return;
        using (var pen = new Pen(Color.DeepSkyBlue, 3))
            args.Graphics.DrawRectangle(pen, selection);
    }

    private Rectangle ToRectangle(Point end)
    {
        return Rectangle.Intersect(ClientRectangle, Rectangle.FromLTRB(
            Math.Min(start.X, end.X), Math.Min(start.Y, end.Y),
            Math.Max(start.X, end.X), Math.Max(start.Y, end.Y)));
    }
}

internal sealed class DropWindow : Form
{
    public event Action<string[], Point> FilesDropped;

    public DropWindow()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        Opacity = 0.23;
        BackColor = Color.DeepSkyBlue;
        AllowDrop = true;
    }

    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams result = base.CreateParams;
            result.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
            return result;
        }
    }

    public void ShowAt(Rectangle bounds)
    {
        Bounds = bounds;
        Show();
    }

    protected override void OnDragEnter(DragEventArgs args) { SetEffect(args); }
    protected override void OnDragOver(DragEventArgs args) { SetEffect(args); }

    protected override void OnDragDrop(DragEventArgs args)
    {
        SetEffect(args);
        if (args.Effect == DragDropEffects.Copy)
        {
            var files = args.Data.GetData(DataFormats.FileDrop) as string[];
            if (files != null && FilesDropped != null)
                FilesDropped(files, new Point(args.X, args.Y));
        }
    }

    private static void SetEffect(DragEventArgs args)
    {
        args.Effect = args.Data != null && args.Data.GetDataPresent(DataFormats.FileDrop, false) &&
            (args.AllowedEffect & DragDropEffects.Copy) != 0 ? DragDropEffects.Copy : DragDropEffects.None;
    }
}

internal sealed class MouseDragTracker : IDisposable
{
    private readonly Native.MouseHook callback;
    private IntPtr hook;
    private Point start;
    private bool started;
    private bool leftDown;
    private bool fromExplorer;

    public MouseDragTracker()
    {
        callback = OnMouse;
    }

    public bool IsFileDrag(Point cursor)
    {
        return leftDown && fromExplorer &&
            (Math.Abs(cursor.X - start.X) >= SystemInformation.DragSize.Width ||
             Math.Abs(cursor.Y - start.Y) >= SystemInformation.DragSize.Height);
    }

    public bool Start()
    {
        if (hook == IntPtr.Zero)
            hook = Native.InstallMouseHook(callback);
        return hook != IntPtr.Zero;
    }

    public void Reset()
    {
        started = leftDown = fromExplorer = false;
    }

    public bool TakeStarted()
    {
        bool value = started;
        started = false;
        return value;
    }

    private IntPtr OnMouse(int code, IntPtr message, IntPtr data)
    {
        if (code >= 0)
        {
            switch (message.ToInt32())
            {
                case 0x0201: // WM_LBUTTONDOWN
                    start = Native.HookPoint(data);
                    fromExplorer = Native.IsExplorerAt(start);
                    started = leftDown = true;
                    break;
                case 0x0202: // WM_LBUTTONUP
                    leftDown = false;
                    break;
            }
        }
        return Native.CallNextHookEx(hook, code, message, data);
    }

    public void Dispose()
    {
        if (hook != IntPtr.Zero)
        {
            Native.UnhookWindowsHookEx(hook);
            hook = IntPtr.Zero;
        }
    }
}

internal static class FilePayload
{
    public static string[] ExistingPaths(IEnumerable<string> items)
    {
        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string item in items)
        {
            if (String.IsNullOrWhiteSpace(item) || !Path.IsPathRooted(item))
                continue;
            try
            {
                string path = Path.GetFullPath(item);
                if ((File.Exists(path) || Directory.Exists(path)) && seen.Add(path))
                    paths.Add(path);
            }
            catch (ArgumentException) { }
            catch (NotSupportedException) { }
            catch (PathTooLongException) { }
        }
        return paths.ToArray();
    }

    public static DataObject ClipboardData(string[] paths, bool fullPath)
    {
        var data = new DataObject();
        string text = " " + String.Join("、", paths.Select(path => "\"" + path + "\"")) + " ";
        data.SetData(DataFormats.UnicodeText, true, text);
        if (!fullPath)
            data.SetData(DataFormats.Html, false, FormatHtml(Fragment(paths)));
        return data;
    }

    public static string Fragment(string[] paths)
    {
        var elements = new List<string>();
        foreach (string path in paths)
        {
            string name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (String.IsNullOrEmpty(name))
                name = path;
            string label = HtmlEncode(name);
            string escaped = HtmlEncode(path);
            elements.Add("<span at-mention-label=\"" + label + "\" at-mention-path=\"" + escaped +
                "\" at-mention-fs-path=\"" + escaped + "\" data-prompt-link-label=\"" + label +
                "\" data-prompt-link-href=\"" + escaped + "\">" + label + "</span>");
        }
        return "<p data-pm-slice=\"1 1 []\">&#32;" + String.Join("&#12289;", elements) + "&#32;</p>";
    }

    private static string HtmlEncode(string value)
    {
        var encoded = new StringBuilder();
        for (int index = 0; index < value.Length; index++)
        {
            if (value[index] <= 127)
                encoded.Append(WebUtility.HtmlEncode(value[index].ToString()));
            else
            {
                int scalar = Char.ConvertToUtf32(value, index);
                encoded.Append("&#").Append(scalar.ToString(CultureInfo.InvariantCulture)).Append(';');
                if (Char.IsHighSurrogate(value[index]))
                    index++;
            }
        }
        return encoded.ToString();
    }

    public static string FormatHtml(string fragment)
    {
        const string header = "Version:1.0\r\nStartHTML:{0:D10}\r\nEndHTML:{1:D10}\r\nStartFragment:{2:D10}\r\nEndFragment:{3:D10}\r\n";
        const string prefix = "<html><body><!--StartFragment-->";
        const string suffix = "<!--EndFragment--></body></html>";
        int startHtml = Bytes(String.Format(CultureInfo.InvariantCulture, header, 0, 0, 0, 0));
        int startFragment = startHtml + Bytes(prefix);
        int endFragment = startFragment + Bytes(fragment);
        int endHtml = endFragment + Bytes(suffix);
        return String.Format(CultureInfo.InvariantCulture, header, startHtml, endHtml, startFragment, endFragment)
            + prefix + fragment + suffix;
    }

    private static int Bytes(string value) { return Encoding.UTF8.GetByteCount(value); }
}

internal static class Native
{
    public const int LeftButton = 1;
    private const ushort Control = 0x11;
    private const ushort V = 0x56;
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    public static long Now { get { return Clock.ElapsedMilliseconds; } }

    public static bool KeyDown(int key) { return (GetAsyncKeyState(key) & 0x8000) != 0; }
    public static bool AnyModifierDown()
    {
        return KeyDown(0x10) || KeyDown(Control) || KeyDown(0x12) || KeyDown(0x5B) || KeyDown(0x5C);
    }

    public static Rectangle ClientBounds(IntPtr window)
    {
        Rect rect;
        if (!IsWindowVisible(window) || IsIconic(window) || !GetClientRect(window, out rect))
            return Rectangle.Empty;
        var origin = new Coordinates();
        if (!ClientToScreen(window, ref origin) || rect.Right <= 0 || rect.Bottom <= 0)
            return Rectangle.Empty;
        return new Rectangle(origin.X, origin.Y, rect.Right, rect.Bottom);
    }

    public static IntPtr RootAt(Point point)
    {
        return GetAncestor(WindowFromPoint(new Coordinates { X = point.X, Y = point.Y }), 2);
    }

    public static bool IsExplorerAt(Point point)
    {
        IntPtr window = RootAt(point);
        if (window == IntPtr.Zero)
            return false;
        var name = new StringBuilder(128);
        GetClassName(window, name, name.Capacity);
        switch (name.ToString())
        {
            case "CabinetWClass":
            case "ExploreWClass":
            case "Progman":
            case "WorkerW":
                return true;
            default:
                uint processId, shellProcessId;
                GetWindowThreadProcessId(window, out processId);
                GetWindowThreadProcessId(GetShellWindow(), out shellProcessId);
                return processId != 0 && processId == shellProcessId;
        }
    }

    public static IntPtr FindCodexWindow(IntPtr preferred, bool includeMinimized = false)
    {
        var matches = new List<IntPtr>();
        using (var current = Process.GetCurrentProcess())
        {
            foreach (string name in new[] { "ChatGPT", "Codex" })
            {
                foreach (Process process in Process.GetProcessesByName(name))
                {
                    using (process)
                    {
                        try
                        {
                            IntPtr hwnd = process.MainWindowHandle;
                            if (process.SessionId == current.SessionId && hwnd != IntPtr.Zero &&
                                IsWindowVisible(hwnd) && (includeMinimized || !IsIconic(hwnd)) && IsDesktopWindow(hwnd))
                                matches.Add(hwnd);
                        }
                        catch (InvalidOperationException) { }
                    }
                }
            }
        }
        IntPtr foreground = GetForegroundWindow();
        if (matches.Contains(foreground))
            return foreground;
        return matches.Contains(preferred) ? preferred : matches.FirstOrDefault();
    }

    private static bool IsDesktopWindow(IntPtr hwnd)
    {
        var name = new StringBuilder(80);
        GetClassName(hwnd, name, name.Capacity);
        return name.ToString().StartsWith("Chrome_WidgetWin_", StringComparison.Ordinal);
    }

    public static bool ClickAt(Point point)
    {
        Rectangle screen = SystemInformation.VirtualScreen;
        if (!screen.Contains(point))
            return false;
        int x = (int)(((long)(point.X - screen.X) * 65536 + 32768) / screen.Width);
        int y = (int)(((long)(point.Y - screen.Y) * 65536 + 32768) / screen.Height);
        return Send(new[] { Mouse(0xC001, x, y), Mouse(0x0002, 0, 0), Mouse(0x0004, 0, 0) });
    }

    public static bool Paste()
    {
        return Send(new[] { Keyboard(Control, false), Keyboard(V, false), Keyboard(V, true), Keyboard(Control, true) });
    }

    private static bool Send(Input[] inputs)
    {
        return SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(Input))) == inputs.Length;
    }

    private static Input Mouse(uint flags, int x, int y)
    {
        return new Input { Type = 0, Data = new InputData { Mouse = new MouseInput { Flags = flags, X = x, Y = y } } };
    }

    private static Input Keyboard(ushort key, bool up)
    {
        return new Input { Type = 1, Data = new InputData { Keyboard = new KeyboardInput { Key = key, Flags = up ? 2U : 0U } } };
    }

    public static int InputSize { get { return Marshal.SizeOf(typeof(Input)); } }

    public delegate IntPtr MouseHook(int code, IntPtr message, IntPtr data);
    public static IntPtr InstallMouseHook(MouseHook callback)
    {
        return SetWindowsHookEx(14, callback, GetModuleHandle(null), 0);
    }

    public static Point HookPoint(IntPtr data)
    {
        return new Point(Marshal.ReadInt32(data), Marshal.ReadInt32(data, 4));
    }

    [StructLayout(LayoutKind.Sequential)] private struct Coordinates { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct Input { public uint Type; public InputData Data; }
    [StructLayout(LayoutKind.Explicit)] private struct InputData
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
    }
    [StructLayout(LayoutKind.Sequential)] private struct MouseInput
    {
        public int X, Y;
        public uint MouseData, Flags, Time;
        public IntPtr ExtraInfo;
    }
    [StructLayout(LayoutKind.Sequential)] private struct KeyboardInput
    {
        public ushort Key, Scan;
        public uint Flags, Time;
        public IntPtr ExtraInfo;
    }

    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] public static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr window, out Rect rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr window, ref Coordinates point);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Coordinates point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder name, int length);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int type, MouseHook callback, IntPtr module, uint thread);
    [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string module);
}

internal static class SelfTest
{
    public static int Run()
    {
        try
        {
            string path = @"C:\素材\客户 & 计划 (一) 📄.xlsx";
            string fragment = FilePayload.Fragment(new[] { path, @"D:\资料\稿件.docx" });
            Require(fragment.Contains("&amp;") && fragment.Contains("&#128196;") &&
                WebUtility.HtmlDecode(fragment).Contains(@"C:\素材\客户 & 计划 (一)"), "HTML escaping and Unicode");
            Require(fragment.Split(new[] { "at-mention-fs-path=" }, StringSplitOptions.None).Length == 3, "Two file atoms");
            string html = FilePayload.FormatHtml(fragment);
            byte[] bytes = Encoding.UTF8.GetBytes(html);
            int begin = Offset(html, "StartFragment");
            int end = Offset(html, "EndFragment");
            Require(Encoding.UTF8.GetString(bytes, begin, end - begin) == fragment, "Clipboard UTF-8 fragment offsets");
            string sample = "中文📄";
            string unicodeHtml = FilePayload.FormatHtml(sample);
            Require(Offset(unicodeHtml, "EndFragment") - Offset(unicodeHtml, "StartFragment") ==
                Encoding.UTF8.GetByteCount(sample), "Clipboard UTF-8 byte count");
            Require(Offset(html, "EndHTML") == bytes.Length, "Clipboard HTML length");
            Require(FilePayload.ClipboardData(new[] { path }, false).GetDataPresent(DataFormats.Html, false), "Rich clipboard");
            var plain = FilePayload.ClipboardData(new[] { path }, true);
            Require(!plain.GetDataPresent(DataFormats.Html, false) &&
                ((string)plain.GetData(DataFormats.UnicodeText)).Contains(path), "Plain clipboard");
            string exe = Application.ExecutablePath;
            Require(FilePayload.ExistingPaths(new[] { exe, exe, "relative.txt", "" }).SequenceEqual(new[] { exe }), "Path normalization");
            Require(Target.Translate(new Rectangle(0, 0, 800, 600), new Rectangle(-930, 70, 800, 600),
                new Rectangle(50, 490, 600, 60)) == new Rectangle(-880, 560, 600, 60), "Moving the target window");
            Require(Target.Translate(new Rectangle(0, 0, 800, 600), new Rectangle(0, 0, 800, 620),
                new Rectangle(50, 490, 600, 60)).IsEmpty, "Invalidating a resized window");
            Require(Target.RestoreRegion(new Rectangle(-650, 60, 800, 600), 120, "120,800,600,50,490,600,60") ==
                new Rectangle(-600, 550, 600, 60), "Restoring the calibration at the saved DPI");
            Require(Target.RestoreRegion(new Rectangle(0, 0, 800, 600), 96,
                "120,800,600,50,490,600,60").IsEmpty, "Ignoring stale DPI");
            Require(Target.RestoreRegion(new Rectangle(0, 0, 800, 600), 120,
                "120,800,600,50,580,600,60").IsEmpty, "Ignoring out-of-bounds calibration");
            Require(Installation.WatcherCommand(@"E:\One Folder\CodexInlineDropWatcher.exe") ==
                "\"E:\\One Folder\\CodexInlineDropWatcher.exe\" --watch", "Windows logon command quoting");
            Require(Installation.IsInstalledProgram(@"E:\One Folder\CodexInlineDrop.exe", @"e:\one folder",
                Installation.WorkerName), "Installed binary opens silently");
            Require(!Installation.IsInstalledProgram(@"E:\Downloads\CodexInlineDrop.exe", @"E:\One Folder",
                Installation.WorkerName), "Downloaded installer still opens setup");
            int starts = 0;
            var watcher = new LaunchOnOpen(() => { starts++; return starts > 1; });
            watcher.Observe(false, 0);
            watcher.Observe(true, 600);
            watcher.Observe(true, 1600);
            Require(starts == 1, "Backoff after launch failure");
            watcher.Observe(true, 3100);
            watcher.Observe(true, 3500);
            watcher.Observe(false, 4000);
            watcher.Observe(true, 4600);
            Require(starts == 2, "No duplicate launch during one open session");
            watcher.Observe(false, 5000);
            watcher.Observe(false, 6600);
            watcher.Observe(true, 7100);
            Require(starts == 3, "Restart when Codex reopens");
            var editor = new Rectangle(1179, 1262, 1069, 60);
            var toolbar = new[] { new Rectangle(1173, 1334, 43, 42), new Rectangle(2211, 1334, 43, 42) };
            Require(ComposerLocator.HasComposerToolbar(editor, toolbar, 144), "Composer toolbar at 150% scaling");
            Require(!ComposerLocator.HasComposerToolbar(editor, toolbar.Take(1), 144), "Rejecting unrelated editor");
            Require(!ComposerLocator.HasComposerToolbar(editor, toolbar.Select(button =>
                new Rectangle(button.X, button.Y - 120, button.Width, button.Height)), 144), "Rejecting toolbar above editor");
            Require(Native.InputSize == (IntPtr.Size == 8 ? 40 : 28), "SendInput ABI");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static int Offset(string payload, string name)
    {
        int start = payload.IndexOf(name + ":", StringComparison.Ordinal) + name.Length + 1;
        return Int32.Parse(payload.Substring(start, 10), CultureInfo.InvariantCulture);
    }

    private static void Require(bool condition, string name)
    {
        if (!condition)
            throw new InvalidOperationException(name);
    }
}
