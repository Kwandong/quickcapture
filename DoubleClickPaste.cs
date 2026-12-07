using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Forms;

// Watches only the short interval after a successful capture.
internal sealed class DoubleClickPaste : IDisposable
{
    private const int MouseHook = 14;
    private const int KeyboardHook = 13;
    private const int LeftDown = 0x0201;
    private const int LeftUp = 0x0202;
    private const int MouseMove = 0x0200;
    private const int KeyDown = 0x0100;
    private const int SystemKeyDown = 0x0104;
    private const int Escape = 0x1B;
    private const int Control = 0x11;
    private const int V = 0x56;
    private const int RootWindow = 2;
    private const uint ArmedMilliseconds = 90000;
    private const uint PasteDelay = 150;

    private readonly HookCallback mouseCallback;
    private readonly HookCallback keyboardCallback;
    private readonly Timer timer;
    private readonly Size clickSize = SystemInformation.DoubleClickSize;
    private readonly uint clickTime = (uint)SystemInformation.DoubleClickTime;
    private IntPtr mouseHook;
    private IntPtr keyboardHook;
    private uint clipboardSequence;
    private uint armedAt;
    private bool cancelRequested;
    private bool mouseDown;
    private bool dragged;
    private Point downPoint;
    private IntPtr downWindow;
    private bool hasFirstClick;
    private Point firstPoint;
    private IntPtr firstWindow;
    private uint firstTime;
    private bool pending;
    private Point pastePoint;
    private IntPtr pasteWindow;
    private uint pasteAt;

    public DoubleClickPaste()
    {
        mouseCallback = OnMouse;
        keyboardCallback = OnKeyboard;
        timer = new Timer { Interval = 50 };
        timer.Tick += OnTick;
    }

    public void Arm()
    {
        Cancel();
        clipboardSequence = GetClipboardSequenceNumber();
        armedAt = Now();
        IntPtr module = GetModuleHandle(null);
        mouseHook = SetWindowsHookEx(MouseHook, mouseCallback, module, 0);
        if (mouseHook != IntPtr.Zero)
            keyboardHook = SetWindowsHookEx(KeyboardHook, keyboardCallback, module, 0);

        if (mouseHook == IntPtr.Zero || keyboardHook == IntPtr.Zero)
        {
            Cancel();
            return; // The clipboard and manual Ctrl+V still work.
        }
        timer.Start();
    }

    public void Cancel()
    {
        timer.Stop();
        if (mouseHook != IntPtr.Zero)
            UnhookWindowsHookEx(mouseHook);
        if (keyboardHook != IntPtr.Zero)
            UnhookWindowsHookEx(keyboardHook);
        mouseHook = IntPtr.Zero;
        keyboardHook = IntPtr.Zero;
        cancelRequested = false;
        mouseDown = false;
        dragged = false;
        hasFirstClick = false;
        pending = false;
    }

    private IntPtr OnMouse(int code, IntPtr message, IntPtr data)
    {
        if (code >= 0 && !cancelRequested)
        {
            int kind = message.ToInt32();
            var info = (MouseData)Marshal.PtrToStructure(data, typeof(MouseData));
            if ((info.Flags & 1) == 0) // Ignore injected events.
            {
                Point point = new Point(info.Position.X, info.Position.Y);
                if (kind == LeftDown)
                {
                    if (pending)
                        cancelRequested = true;

                    mouseDown = true;
                    dragged = false;
                    downPoint = point;
                    downWindow = WindowAt(info.Position);
                }
                else if (kind == MouseMove && mouseDown && !Near(downPoint, point))
                {
                    dragged = true;
                }
                else if (kind == LeftUp && mouseDown)
                {
                    mouseDown = false;
                    IntPtr window = WindowAt(info.Position);
                    if (dragged || !Near(downPoint, point) || window != downWindow || window == IntPtr.Zero)
                    {
                        hasFirstClick = false;
                    }
                    else if (hasFirstClick && window == firstWindow &&
                        Elapsed(info.Time, firstTime) <= clickTime && Near(firstPoint, point))
                    {
                        pending = true;
                        pastePoint = point;
                        pasteWindow = window;
                        pasteAt = Now();
                        hasFirstClick = false;
                    }
                    else
                    {
                        hasFirstClick = true;
                        firstPoint = point;
                        firstWindow = window;
                        firstTime = info.Time;
                    }
                }
            }
        }
        return CallNextHookEx(mouseHook, code, message, data);
    }

    private IntPtr OnKeyboard(int code, IntPtr message, IntPtr data)
    {
        if (code >= 0 && (message.ToInt32() == KeyDown || message.ToInt32() == SystemKeyDown))
        {
            int key = Marshal.ReadInt32(data);
            if (pending || key == Escape || (key == V && IsDown(Control)))
                cancelRequested = true;
        }
        return CallNextHookEx(keyboardHook, code, message, data);
    }

    private void OnTick(object sender, EventArgs e)
    {
        if (cancelRequested || Elapsed(Now(), armedAt) >= ArmedMilliseconds ||
            GetClipboardSequenceNumber() != clipboardSequence)
        {
            Cancel();
            return;
        }
        if (!pending || Elapsed(Now(), pasteAt) < PasteDelay)
            return;

        // Consume the gesture once, even if the destination cannot be verified.
        IntPtr window = pasteWindow;
        Point point = pastePoint;
        uint sequence = clipboardSequence;
        Cancel();

        try
        {
            if (GetForegroundWindow() != window || ModifiersDown())
                return;

            AutomationElement focus = AutomationElement.FocusedElement;
            if (!IsChatPrompt(window, point, focus))
                return;

            AutomationElement currentFocus = AutomationElement.FocusedElement;
            if (currentFocus != null && currentFocus.Equals(focus) &&
                GetForegroundWindow() == window && !ModifiersDown() &&
                GetClipboardSequenceNumber() == sequence)
                SendKeys.SendWait("^v");
        }
        catch (Exception)
        {
            // Accessibility providers may be unavailable; manual paste remains available.
        }
    }

    private static bool IsChatPrompt(IntPtr window, Point point, AutomationElement focus)
    {
        AutomationElement root = AutomationElement.FromHandle(window);
        if (root == null || focus == null || !focus.Current.HasKeyboardFocus ||
            !focus.Current.IsEnabled || focus.Current.IsPassword ||
            !focus.Current.BoundingRectangle.Contains(point.X, point.Y))
            return false;

        object value;
        if (focus.TryGetCurrentPattern(ValuePattern.Pattern, out value) &&
            ((ValuePattern)value).Current.IsReadOnly)
            return false;

        string id = focus.Current.AutomationId ?? "";
        string name = focus.Current.Name ?? "";
        bool knownEditor = id.Equals("prompt-textarea", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Message ChatGPT", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Reply to Claude", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Ask Claude", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Write your message", StringComparison.OrdinalIgnoreCase);
        if (focus.Current.ControlType != ControlType.Edit &&
            !(knownEditor && focus.Current.ControlType == ControlType.Document))
            return false;

        AutomationElement document = null;
        AutomationElement ancestor = focus;
        bool withinWindow = false;
        for (int depth = 0; ancestor != null && depth < 40; depth++)
        {
            if (document == null && ancestor.Current.ControlType == ControlType.Document)
                document = ancestor;
            if (ancestor.Equals(root))
            {
                withinWindow = true;
                break;
            }
            ancestor = TreeWalker.RawViewWalker.GetParent(ancestor);
        }
        if (!withinWindow)
            return false;

        using (Process process = Process.GetProcessById(root.Current.ProcessId))
        {
            string app = process.ProcessName.ToLowerInvariant();
            if (app == "chatgpt" || app == "claude")
                return true;
            if (document == null || Array.IndexOf(
                new[] { "chrome", "msedge", "firefox", "brave", "opera", "vivaldi" }, app) < 0)
                return false;
        }

        // Browser chrome is outside the document. Check the real address bar
        // where exposed, otherwise require an AI-specific editor and a matching title.
        string[] addressIds = { "address and search bar", "urlbar-input" };
        foreach (string addressId in addressIds)
        {
            AutomationElement address = root.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, addressId));
            if (address != null && IsBrowserChrome(address, root) &&
                address.TryGetCurrentPattern(ValuePattern.Pattern, out value))
                return IsChatAddress(((ValuePattern)value).Current.Value);
        }

        // Some browser versions expose a localized or empty address-bar ID.
        var edits = root.FindAll(TreeScope.Descendants,
            new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
                new PropertyCondition(AutomationElement.IsValuePatternAvailableProperty, true)));
        foreach (AutomationElement edit in edits)
        {
            if (IsBrowserChrome(edit, root) &&
                edit.TryGetCurrentPattern(ValuePattern.Pattern, out value) &&
                IsChatAddress(((ValuePattern)value).Current.Value))
                return true;
        }

        string title = root.Current.Name + " " + document.Current.Name;
        return knownEditor && (title.IndexOf("ChatGPT", StringComparison.OrdinalIgnoreCase) >= 0 ||
            title.IndexOf("Claude", StringComparison.OrdinalIgnoreCase) >= 0);
    }

    private static bool IsBrowserChrome(AutomationElement element, AutomationElement root)
    {
        for (int depth = 0; element != null && depth < 40; depth++)
        {
            if (element.Current.ControlType == ControlType.Document)
                return false;
            if (element.Equals(root))
                return true;
            element = TreeWalker.RawViewWalker.GetParent(element);
        }
        return false;
    }

    private static bool IsChatAddress(string address)
    {
        if (string.IsNullOrWhiteSpace(address))
            return false;
        Uri uri;
        string candidate = address.Contains("://") ? address : "https://" + address;
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out uri) || uri.Scheme != "https")
            return false;
        return uri.Host.Equals("chatgpt.com", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.Equals("chat.openai.com", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.Equals("claude.ai", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.Equals("www.claude.ai", StringComparison.OrdinalIgnoreCase);
    }

    private bool Near(Point first, Point second)
    {
        return Math.Abs((long)first.X - second.X) <= Math.Max(1, clickSize.Width / 2) &&
            Math.Abs((long)first.Y - second.Y) <= Math.Max(1, clickSize.Height / 2);
    }

    private static bool ModifiersDown()
    {
        return IsDown(Control) || IsDown(0x10) || IsDown(0x12) || IsDown(0x5B) || IsDown(0x5C);
    }

    private static bool IsDown(int key)
    {
        return (GetAsyncKeyState(key) & 0x8000) != 0;
    }

    private static IntPtr WindowAt(NativePoint point)
    {
        return GetAncestor(WindowFromPoint(point), RootWindow);
    }

    private static uint Now()
    {
        return unchecked((uint)Environment.TickCount);
    }

    private static uint Elapsed(uint now, uint before)
    {
        return unchecked(now - before);
    }

    public void Dispose()
    {
        Cancel();
        timer.Dispose();
    }

    private delegate IntPtr HookCallback(int code, IntPtr message, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseData
    {
        public NativePoint Position;
        public uint MouseDataValue;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int hook, HookCallback callback, IntPtr module, uint threadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr GetModuleHandle(string module);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(NativePoint point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr window, int flag);
}
