using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Threading;
using Microsoft.Win32;
using System.Reflection;

[assembly: AssemblyTitle("QuickCapture")]
[assembly: AssemblyVersion("0.5.0.0")]
[assembly: AssemblyFileVersion("0.5.0.0")]

internal sealed class CaptureHost : NativeWindow, IDisposable
{
    private const int HotkeyId = 1;
    private readonly NotifyIcon tray;
    private readonly Icon captureIcon;
    private readonly ContextMenuStrip menu;
    private readonly ToolStripMenuItem startupItem;
    private readonly DoubleClickPaste doubleClickPaste = new DoubleClickPaste();
    private bool selecting;

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr context);

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr window, int id);

    [STAThread]
    private static void Main()
    {
        bool firstInstance;
        using (var mutex = new Mutex(true, @"Local\QuickCapture.SingleInstance", out firstInstance))
        {
            if (!firstInstance)
                return;

            try
            {
                SetProcessDpiAwarenessContext(new IntPtr(-4));
                Application.EnableVisualStyles();
                using (var host = new CaptureHost())
                    Application.Run();
            }
            finally
            {
                mutex.ReleaseMutex();
            }
        }
    }

    private CaptureHost()
    {
        CreateHandle(new CreateParams());
        menu = new ContextMenuStrip();
        menu.Items.Add("Capture region", null, delegate { CaptureRegion(); });
        startupItem = new ToolStripMenuItem("Start with Windows");
        startupItem.Click += delegate { ToggleStartup(); };
        menu.Items.Add(startupItem);
        menu.Items.Add("QuickCapture v0.5.0").Enabled = false;
        menu.Items.Add("Exit", null, delegate { Application.ExitThread(); });
        using (var iconStream = typeof(CaptureHost).Assembly.GetManifestResourceStream("QuickCapture.ico"))
            captureIcon = new Icon(iconStream, SystemInformation.SmallIconSize);
        tray = new NotifyIcon {
            Icon = captureIcon, Text = "QuickCapture | Click to capture",
            ContextMenuStrip = menu, Visible = true
        };
        tray.MouseClick += delegate(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
                CaptureRegion();
        };

        // Keep the shortcut available when another application has not claimed it.
        RegisterHotKey(Handle, HotkeyId, 0x4003, (uint)Keys.Q);

        try
        {
            StartupRegistration.Initialize();
            startupItem.Checked = StartupRegistration.IsEnabled();
        }
        catch (Exception error)
        {
            MessageBox.Show("Windows startup setup failed: " + error.Message, "QuickCapture");
        }
    }

    private void ToggleStartup()
    {
        try
        {
            StartupRegistration.SetEnabled(!StartupRegistration.IsEnabled());
            startupItem.Checked = StartupRegistration.IsEnabled();
        }
        catch (Exception error)
        {
            MessageBox.Show("Windows startup setup failed: " + error.Message, "QuickCapture");
        }
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == 0x0312 && message.WParam.ToInt32() == HotkeyId)
            CaptureRegion();
        base.WndProc(ref message);
    }

    private void CaptureRegion()
    {
        if (selecting)
            return;

        doubleClickPaste.Cancel();
        selecting = true;
        try
        {
            Rectangle bounds = SystemInformation.VirtualScreen;
            using (var snapshot = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb))
            {
                using (Graphics graphics = Graphics.FromImage(snapshot))
                {
                    graphics.Clear(Color.Black);
                    foreach (Screen monitor in Screen.AllScreens)
                    {
                        Rectangle area = monitor.Bounds;
                        var offset = new Point(area.Left - bounds.Left, area.Top - bounds.Top);
                        graphics.CopyFromScreen(area.Location, offset, area.Size);
                    }
                }

                using (var selector = new RegionSelector(bounds, snapshot))
                {
                    if (selector.ShowDialog() != DialogResult.OK)
                        return;

                    using (Bitmap image = snapshot.Clone(selector.Selection, snapshot.PixelFormat))
                    {
                        var data = new DataObject();
                        data.SetImage(image);
                        Clipboard.SetDataObject(data, true, 8, 50);
                        doubleClickPaste.Arm();
                    }
                }
            }
        }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, "QuickCapture");
        }
        finally
        {
            selecting = false;
        }
    }

    public void Dispose()
    {
        doubleClickPaste.Dispose();
        UnregisterHotKey(Handle, HotkeyId);
        tray.Dispose();
        captureIcon.Dispose();
        menu.Dispose();
        DestroyHandle();
    }
}

internal static class StartupRegistration
{
    private const string SettingsKey = @"Software\QuickCapture";
    private const string ConfiguredValue = "StartupConfigured";

    private static string StartupFolder
    {
        get { return Environment.GetFolderPath(Environment.SpecialFolder.Startup); }
    }

    private static string ManagedShortcut
    {
        get { return System.IO.Path.Combine(StartupFolder, "QuickCapture.lnk"); }
    }

    private static string LegacyShortcut
    {
        get { return System.IO.Path.Combine(StartupFolder, "QuickCapture.exe.lnk"); }
    }

    public static void Initialize()
    {
        using (var settings = Registry.CurrentUser.CreateSubKey(SettingsKey))
        {
            if (settings.GetValue(ConfiguredValue) == null)
            {
                SetEnabled(true);
            }
        }
    }

    public static bool IsEnabled()
    {
        return PointsToThisApp(ManagedShortcut) || PointsToThisApp(LegacyShortcut);
    }

    public static void SetEnabled(bool enabled)
    {
        if (enabled)
        {
            if (!IsEnabled())
            {
                if (System.IO.File.Exists(ManagedShortcut))
                    throw new InvalidOperationException("A different QuickCapture shortcut is already in the Startup folder. Remove or update that shortcut first.");

                WriteShortcut(ManagedShortcut);
            }
        }
        else
        {
            foreach (string path in new[] { ManagedShortcut, LegacyShortcut })
            {
                if (PointsToThisApp(path))
                    System.IO.File.Delete(path);
            }
        }

        // Preserve the user's choice, including after a restart or an update.
        using (var settings = Registry.CurrentUser.CreateSubKey(SettingsKey))
            settings.SetValue(ConfiguredValue, 1, RegistryValueKind.DWord);
    }

    private static bool PointsToThisApp(string path)
    {
        if (!System.IO.File.Exists(path))
            return false;

        return string.Equals(ReadShortcutTarget(path), Application.ExecutablePath,
            StringComparison.OrdinalIgnoreCase);
    }

    private static string ReadShortcutTarget(string path)
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true));
        try
        {
            dynamic shortcut = shell.CreateShortcut(path);
            try
            {
                return (string)shortcut.TargetPath;
            }
            finally
            {
                Marshal.FinalReleaseComObject((object)shortcut);
            }
        }
        finally
        {
            Marshal.FinalReleaseComObject((object)shell);
        }
    }

    private static void WriteShortcut(string path)
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true));
        try
        {
            dynamic shortcut = shell.CreateShortcut(path);
            try
            {
                shortcut.TargetPath = Application.ExecutablePath;
                shortcut.WorkingDirectory = Application.StartupPath;
                shortcut.Description = "QuickCapture";
                shortcut.Save();
            }
            finally
            {
                Marshal.FinalReleaseComObject((object)shortcut);
            }
        }
        finally
        {
            Marshal.FinalReleaseComObject((object)shell);
        }
    }
}

internal sealed class RegionSelector : Form
{
    private readonly Bitmap snapshot;
    private Point start;
    private bool dragging;
    internal Rectangle Selection { get; private set; }

    internal RegionSelector(Rectangle bounds, Bitmap snapshot)
    {
        this.snapshot = snapshot;
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        MaximumSize = bounds.Size;
        Bounds = bounds;
        ShowInTaskbar = false;
        TopMost = true;
        DoubleBuffered = true;
        KeyPreview = true;
        Cursor = Cursors.Cross;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.DrawImageUnscaled(snapshot, 0, 0);
        using (var shade = new SolidBrush(Color.FromArgb(110, Color.Black)))
            e.Graphics.FillRectangle(shade, ClientRectangle);
        if (!Selection.IsEmpty)
        {
            e.Graphics.DrawImage(snapshot, Selection, Selection, GraphicsUnit.Pixel);
            e.Graphics.DrawRectangle(Pens.White, Selection.X, Selection.Y,
                Selection.Width - 1, Selection.Height - 1);
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Right)
        {
            DialogResult = DialogResult.Cancel;
            return;
        }
        if (e.Button != MouseButtons.Left)
            return;

        start = e.Location;
        dragging = true;
        Capture = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (dragging)
            UpdateSelection(e.Location);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (!dragging || e.Button != MouseButtons.Left)
            return;

        UpdateSelection(e.Location);
        dragging = false;
        Capture = false;
        if (Selection.Width > 0 && Selection.Height > 0)
            DialogResult = DialogResult.OK;
    }

    protected override bool ProcessCmdKey(ref Message message, Keys keyData)
    {
        if (keyData == Keys.Escape)
        {
            DialogResult = DialogResult.Cancel;
            return true;
        }
        return base.ProcessCmdKey(ref message, keyData);
    }

    private void UpdateSelection(Point point)
    {
        var bounds = new Rectangle(Point.Empty, snapshot.Size);
        Selection = Rectangle.Intersect(bounds, Rectangle.FromLTRB(
            Math.Min(start.X, point.X), Math.Min(start.Y, point.Y),
            Math.Max(start.X, point.X) + 1, Math.Max(start.Y, point.Y) + 1));
        Invalidate();
    }
}
