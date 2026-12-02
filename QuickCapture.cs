using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

internal sealed class CaptureHost : NativeWindow, IDisposable
{
    private const int HotkeyId = 1;
    private readonly NotifyIcon tray;
    private readonly Icon captureIcon;
    private readonly ContextMenuStrip menu;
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
        SetProcessDpiAwarenessContext(new IntPtr(-4));
        Application.EnableVisualStyles();
        using (var host = new CaptureHost())
            Application.Run();
    }

    private CaptureHost()
    {
        CreateHandle(new CreateParams());
        menu = new ContextMenuStrip();
        menu.Items.Add("Capture region", null, delegate { CaptureRegion(); });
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
        UnregisterHotKey(Handle, HotkeyId);
        tray.Dispose();
        captureIcon.Dispose();
        menu.Dispose();
        DestroyHandle();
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
