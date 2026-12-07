using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using SeccFirmwarePackager;

// Drives the delivered EXE's real Win32 controls and common dialogs on an interactive desktop.
internal static class ReleaseUiTests
{
    private const uint WM_SETTEXT = 0x000C, WM_GETTEXT = 0x000D, WM_GETTEXTLENGTH = 0x000E, WM_CLOSE = 0x0010, BM_CLICK = 0x00F5;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002, MOUSEEVENTF_LEFTUP = 0x0004;
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct PointNative { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr extra);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr extra);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder text, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder text, int max);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out Rect rect);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll")] private static extern int GetDlgCtrlID(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetDlgItem(IntPtr dialog, int id);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageW")]
    private static extern IntPtr SendText(IntPtr window, uint message, IntPtr length, string text);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageW")]
    private static extern IntPtr GetTextMessage(IntPtr window, uint message, IntPtr length, StringBuilder text);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageW")]
    private static extern IntPtr SendNumber(IntPtr window, uint message, IntPtr a, IntPtr b);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr window, uint message, IntPtr a, IntPtr b);
    [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out PointNative point);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(PointNative point);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint attach, uint attachTo, bool value);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, int dx, int dy, uint data, UIntPtr extra);

    private sealed class Node
    {
        public IntPtr Handle;
        public string ClassName;
        public string Text;
        public int Id;
        public Rect Bounds;
    }

    private static Node Describe(IntPtr handle)
    {
        StringBuilder name = new StringBuilder(256);
        GetClassName(handle, name, name.Capacity);
        int length = (int)SendNumber(handle, WM_GETTEXTLENGTH, IntPtr.Zero, IntPtr.Zero);
        if (length < 0 || length > 65535) length = 65535;
        StringBuilder text = new StringBuilder(Math.Max(2, length + 1));
        GetTextMessage(handle, WM_GETTEXT, (IntPtr)text.Capacity, text);
        Rect bounds;
        GetWindowRect(handle, out bounds);
        return new Node { Handle = handle, ClassName = name.ToString(), Text = text.ToString(), Id = GetDlgCtrlID(handle), Bounds = bounds };
    }

    private static List<Node> Children(IntPtr parent)
    {
        List<Node> result = new List<Node>();
        EnumChildWindows(parent, delegate(IntPtr h, IntPtr ignored) { result.Add(Describe(h)); return true; }, IntPtr.Zero);
        return result;
    }

    private static bool IsClass(Node node, string name)
    {
        return node.ClassName.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static void WaitUntil(Func<bool> condition, string failure)
    {
        Stopwatch watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < 12000)
        {
            if (condition()) return;
            Thread.Sleep(100);
        }
        throw new Exception(failure);
    }

    private static void Click(IntPtr handle)
    {
        if (handle == IntPtr.Zero || !PostMessage(handle, BM_CLICK, IntPtr.Zero, IntPtr.Zero))
            throw new Exception("Could not click a control.");
    }

    private static string WindowDescription(IntPtr window)
    {
        StringBuilder className = new StringBuilder(256);
        GetClassName(window, className, className.Capacity);
        uint pid;
        GetWindowThreadProcessId(window, out pid);
        string name;
        try { name = Process.GetProcessById((int)pid).ProcessName; }
        catch (Exception) { name = "?"; }
        return "class=" + className + ", pid=" + pid + ", name=" + name;
    }

    // Windows enforces a foreground lock; a transient refusal must not be
    // mistaken for a failed swatch click.
    private static void FocusWindow(IntPtr root)
    {
        for (int attempt = 0; attempt < 30; attempt++)
        {
            // A synthetic Alt key event clears the foreground lock on desktops
            // where another process currently owns input.
            keybd_event(0x12, 0, 0, UIntPtr.Zero);
            keybd_event(0x12, 0, 2, UIntPtr.Zero);
            IntPtr foreground = GetForegroundWindow();
            uint foregroundPid;
            uint foregroundThread = GetWindowThreadProcessId(foreground, out foregroundPid);
            uint currentThread = GetCurrentThreadId();
            bool attached = foregroundThread != 0 && foregroundThread != currentThread &&
                AttachThreadInput(currentThread, foregroundThread, true);
            try { SetForegroundWindow(root); }
            finally
            {
                if (attached) AttachThreadInput(currentThread, foregroundThread, false);
            }
            if (GetForegroundWindow() == root) return;
            Thread.Sleep(100);
        }
        throw new Exception("Could not focus the application window.");
    }

    private static void ClickSwatch(IntPtr root, string label, string key, string settings)
    {
        Node swatch = Button(root, label, 0);
        if (!IsWindowVisible(swatch.Handle)) throw new Exception("Appearance swatch is not visible: " + label);
        PointNative old;
        if (!GetCursorPos(out old)) throw new Exception("Could not read the cursor position.");
        FocusWindow(root);
        int x = (swatch.Bounds.Left + swatch.Bounds.Right) / 2, y = (swatch.Bounds.Top + swatch.Bounds.Bottom) / 2;
        try
        {
            string path = Path.Combine(settings, "appearance.txt");
            bool persisted = false;
            string lastState = "";
            for (int attempt = 0; attempt < 5 && !persisted; attempt++)
            {
                FocusWindow(root);
                // Let a previously shown tooltip disappear before hovering the
                // swatch again; tooltips are topmost and would swallow clicks.
                if (!SetCursorPos(0, 0)) throw new Exception("Could not move away from the appearance swatch.");
                Thread.Sleep(400);
                if (!SetCursorPos(x, y)) throw new Exception("Could not move to appearance swatch.");
                Thread.Sleep(30);
                PointNative pointer;
                uint pointerPid;
                GetCursorPos(out pointer);
                IntPtr under = WindowFromPoint(pointer);
                StringBuilder className = new StringBuilder(256);
                GetClassName(under, className, className.Capacity);
                GetWindowThreadProcessId(under, out pointerPid);
                uint appPid;
                GetWindowThreadProcessId(root, out appPid);
                if (pointerPid != appPid ||
                    className.ToString().StartsWith("tooltips_", StringComparison.OrdinalIgnoreCase))
                {
                    lastState = "pointer under " + WindowDescription(under);
                    Thread.Sleep(200);
                    continue;
                }
                mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
                Thread.Sleep(70);
                mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
                Stopwatch watch = Stopwatch.StartNew();
                while (watch.ElapsedMilliseconds < 3000)
                {
                    try
                    {
                        if (File.Exists(path) && File.ReadAllText(path) == key) { persisted = true; break; }
                    }
                    catch (IOException) { }
                    Thread.Sleep(100);
                }
                if (!persisted)
                {
                    string content;
                    try { content = File.Exists(path) ? File.ReadAllText(path) : "<missing>"; }
                    catch (Exception) { content = "<unreadable>"; }
                    lastState = "file=" + content + ", foreground=" + (GetForegroundWindow() == root) +
                        ", swatch=" + WindowDescription(swatch.Handle) +
                        ", pointer=" + WindowDescription(WindowFromPoint(pointer));
                }
            }
            if (!persisted) throw new Exception("Native swatch click did not persist " + key + " (" + lastState + ")");
        }
        finally { mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero); SetCursorPos(old.X, old.Y); }
    }

    private static void SetText(IntPtr handle, string value)
    {
        if (SendText(handle, WM_SETTEXT, IntPtr.Zero, value) == IntPtr.Zero)
            throw new Exception("Could not set control text.");
    }

    private static Node Button(IntPtr root, string caption, int position)
    {
        List<Node> matches = new List<Node>();
        foreach (Node child in Children(root))
            if (IsClass(child, "BUTTON") && child.Text == caption) matches.Add(child);
        matches.Sort(delegate(Node a, Node b) { return a.Bounds.Top.CompareTo(b.Bounds.Top); });
        if (position >= matches.Count) throw new Exception("Button not found: " + caption + " #" + position);
        return matches[position];
    }

    private static IntPtr Dialog(uint processId, string title)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows(delegate(IntPtr h, IntPtr ignored)
        {
            uint owner;
            GetWindowThreadProcessId(h, out owner);
            if (owner != processId || !IsWindowVisible(h)) return true;
            StringBuilder text = new StringBuilder(1024);
            GetWindowText(h, text, text.Capacity);
            if (text.ToString() == title) { found = h; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private static IntPtr UntitledHeaderDialog(uint processId)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows(delegate(IntPtr h, IntPtr ignored)
        {
            uint owner;
            GetWindowThreadProcessId(h, out owner);
            if (owner != processId || !IsWindowVisible(h)) return true;
            StringBuilder title = new StringBuilder(1024);
            GetWindowText(h, title, title.Capacity);
            if (title.Length == 0 && ContainsText(h, "SECCPKG2")) { found = h; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private static void ChooseFile(uint processId, string title, string filePath)
    {
        IntPtr dialog = IntPtr.Zero;
        WaitUntil(delegate { dialog = Dialog(processId, title); return dialog != IntPtr.Zero; }, "File dialog did not appear: " + title);
        List<Node> edits = new List<Node>();
        foreach (Node child in Children(dialog))
            if (child.ClassName.Equals("Edit", StringComparison.OrdinalIgnoreCase) && IsWindowVisible(child.Handle)) edits.Add(child);
        edits.Sort(delegate(Node a, Node b) { return b.Bounds.Top.CompareTo(a.Bounds.Top); });
        if (edits.Count == 0) throw new Exception("No filename edit control in " + title);
        SetText(edits[0].Handle, filePath);
        IntPtr ok = GetDlgItem(dialog, 1);
        if (ok == IntPtr.Zero)
        {
            foreach (Node child in Children(dialog))
                if (child.Id == 1 && IsClass(child, "BUTTON")) { ok = child.Handle; break; }
        }
        Click(ok);
        WaitUntil(delegate { return Dialog(processId, title) == IntPtr.Zero; }, "File dialog did not close: " + title);
    }

    private static void DismissError(uint processId, string title, string expectedMessage)
    {
        IntPtr dialog = IntPtr.Zero;
        WaitUntil(delegate { dialog = Dialog(processId, title); return dialog != IntPtr.Zero; }, "Error dialog did not appear: " + title);
        if (!ContainsText(dialog, expectedMessage)) throw new Exception("Error dialog lacks expected reason: " + expectedMessage);
        if (!PostMessage(dialog, WM_CLOSE, IntPtr.Zero, IntPtr.Zero)) throw new Exception("Could not close error dialog.");
        WaitUntil(delegate { return Dialog(processId, title) == IntPtr.Zero; }, "Error dialog did not close: " + title);
    }

    [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr window);

    private static Node EditInMetadataRow(IntPtr root, Node reference, int position)
    {
        List<Node> candidates = new List<Node>();
        IntPtr row = GetParent(reference.Handle);
        foreach (Node child in Children(root))
            if (IsClass(child, "EDIT") && GetParent(GetParent(child.Handle)) == row &&
                child.Bounds.Top > reference.Bounds.Bottom && IsWindowVisible(child.Handle))
                candidates.Add(child);
        candidates.Sort(delegate(Node a, Node b) { return a.Bounds.Left.CompareTo(b.Bounds.Left); });
        if (position >= candidates.Count) throw new Exception("Could not locate metadata edit #" + position);
        return candidates[position];
    }

    private static Node EditInRow(IntPtr root, Node reference, int position)
    {
        List<Node> candidates = new List<Node>();
        foreach (Node child in Children(root))
            if (IsClass(child, "EDIT") && GetParent(GetParent(child.Handle)) == GetParent(reference.Handle) && Math.Abs(child.Bounds.Top - reference.Bounds.Top) <= 14 && IsWindowVisible(child.Handle))
                candidates.Add(child);
        candidates.Sort(delegate(Node a, Node b) { return a.Bounds.Left.CompareTo(b.Bounds.Left); });
        if (position >= candidates.Count) throw new Exception("Could not locate row edit #" + position);
        return candidates[position];
    }

    private static void CheckWindowBounds(IntPtr root, Rect expected)
    {
        Rect actual;
        if (!GetWindowRect(root, out actual) || actual.Left != expected.Left || actual.Top != expected.Top ||
            actual.Right != expected.Right || actual.Bottom != expected.Bottom)
            throw new Exception("Switching pages changed the delivered window's size or position.");
    }

    private static bool ContainsText(IntPtr root, string expected)
    {
        foreach (Node child in Children(root))
            if (child.Text.IndexOf(expected, StringComparison.Ordinal) >= 0) return true;
        return false;
    }

    private static Node ResultHistory(IntPtr root)
    {
        foreach (Node child in Children(root))
            if (IsClass(child, "RICHEDIT")) return child;
        throw new Exception("Operation history control not found.");
    }

    private static void RealDrag(IntPtr target, string path)
    {
        Rect destination;
        if (!GetWindowRect(target, out destination) || destination.Right <= destination.Left || destination.Bottom <= destination.Top)
            throw new Exception("Cannot determine the drop target bounds.");
        int targetX = (destination.Left + destination.Right) / 2;
        int targetY = (destination.Top + destination.Bottom) / 2;
        PointNative oldCursor;
        GetCursorPos(out oldCursor);
        DragDropEffects effect = DragDropEffects.None;
        Exception failure = null;
        bool started = false;
        int attempts = 0;
        using (Form source = new Form())
        using (Label surface = new Label())
        using (System.Windows.Forms.Timer start = new System.Windows.Forms.Timer())
        using (System.Windows.Forms.Timer deadline = new System.Windows.Forms.Timer())
        {
            source.Text = "Drag test source";
            source.StartPosition = FormStartPosition.Manual;
            source.FormBorderStyle = FormBorderStyle.FixedToolWindow;
            source.Location = new Point(12, 12);
            source.ClientSize = new Size(160, 65);
            source.TopMost = true;
            surface.Text = "Test file";
            surface.TextAlign = ContentAlignment.MiddleCenter;
            surface.Dock = DockStyle.Fill;
            source.Controls.Add(surface);
            surface.MouseDown += delegate(object sender, MouseEventArgs e)
            {
                if (started || e.Button != MouseButtons.Left) return;
                started = true;
                start.Stop();
                Point initial = surface.PointToScreen(new Point(surface.Width / 2, surface.Height / 2));
                Console.WriteLine("Native drag mouse-down event received; source=" + initial.X + "," + initial.Y + " target=" + targetX + "," + targetY);
                Thread mover = new Thread(delegate()
                {
                    try
                    {
                        Thread.Sleep(250);
                        for (int i = 1; i <= 12; i++)
                        {
                            SetCursorPos(initial.X + (targetX - initial.X) * i / 12, initial.Y + (targetY - initial.Y) * i / 12);
                            Thread.Sleep(40);
                        }
                    }
                    finally
                    {
                        PointNative finalPosition;
                        GetCursorPos(out finalPosition);
                        uint actualProcess, targetProcess;
                        GetWindowThreadProcessId(WindowFromPoint(finalPosition), out actualProcess);
                        GetWindowThreadProcessId(target, out targetProcess);
                        if (actualProcess != targetProcess)
                        {
                            failure = new Exception("Another application covers the test drop target: " +
                                WindowDescription(WindowFromPoint(finalPosition)));
                            keybd_event(0x1B, 0, 0, UIntPtr.Zero);
                            keybd_event(0x1B, 0, 2, UIntPtr.Zero);
                            Thread.Sleep(100);
                        }
                        mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
                        Console.WriteLine("Native drag mouse-up sent");
                    }
                });
                mover.IsBackground = true;
                mover.Start();
                try
                {
                    DataObject data = new DataObject();
                    data.SetData(DataFormats.FileDrop, new[] { path });
                    effect = surface.DoDragDrop(data, DragDropEffects.Copy);
                    Console.WriteLine("Native drag result=" + effect);
                }
                catch (Exception ex) { failure = ex; }
                finally { if (!source.IsDisposed) source.BeginInvoke(new MethodInvoker(source.Close)); }
            };
            start.Interval = 500;
            start.Tick += delegate
            {
                if (started || ++attempts > 5) { start.Stop(); return; }
                source.Activate();
                bool foreground = SetForegroundWindow(source.Handle);
                Point initial = surface.PointToScreen(new Point(surface.Width / 2, surface.Height / 2));
                SetCursorPos(initial.X, initial.Y);
                PointNative actual;
                GetCursorPos(out actual);
                IntPtr under = WindowFromPoint(actual);
                uint underProcess;
                GetWindowThreadProcessId(under, out underProcess);
                Console.WriteLine("Native drag start=" + initial.X + "," + initial.Y + " cursor=" + actual.X + "," + actual.Y + " source-pid=" + Process.GetCurrentProcess().Id + " pointer-pid=" + underProcess + " foreground=" + foreground + " source-active=" + (GetForegroundWindow() == source.Handle));
                mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
                mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
            };
            deadline.Interval = 12000;
            deadline.Tick += delegate { deadline.Stop(); failure = new Exception("Native drag timed out; started=" + started + ", attempts=" + attempts + ", target=" + destination.Left + "," + destination.Top + "."); mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero); source.Close(); };
            source.Shown += delegate { start.Start(); deadline.Start(); };
            try { Application.Run(source); }
            finally { mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero); SetCursorPos(oldCursor.X, oldCursor.Y); }
        }
        if (failure != null) throw new Exception("Native drag failed.", failure);
        if (!started || effect != DragDropEffects.Copy) throw new Exception("Native file drag was not accepted by the application.");
    }

    private const int ClipboardCannotOpen = unchecked((int)0x800401D0);

    // The shell can briefly lock the clipboard while rendering a file-drop
    // list; retry only that transient failure.
    private static void ClipboardRetry(Action action)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { action(); return; }
            catch (ExternalException ex)
            {
                if (attempt >= 99 || ex.HResult != ClipboardCannotOpen) throw;
                Thread.Sleep(100);
            }
        }
    }

    private static T ClipboardRetry<T>(Func<T> action)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { return action(); }
            catch (ExternalException ex)
            {
                if (attempt >= 99 || ex.HResult != ClipboardCannotOpen) throw;
                Thread.Sleep(100);
            }
        }
    }

    private static bool TryClipboardRetry(Action action)
    {
        try { ClipboardRetry(action); return true; }
        catch (ExternalException ex)
        {
            if (ex.HResult == ClipboardCannotOpen) return false;
            throw;
        }
    }

    private static void PasteCopiedFile(IntPtr root, IntPtr target, string path)
    {
        IDataObject previous = ClipboardRetry(delegate { return Clipboard.GetDataObject(); });
        PointNative oldCursor; GetCursorPos(out oldCursor);
        try
        {
            System.Collections.Specialized.StringCollection files = new System.Collections.Specialized.StringCollection();
            files.Add(path);
            ClipboardRetry(delegate { Clipboard.SetFileDropList(files); });
            Rect bounds;
            if (!GetWindowRect(target, out bounds)) throw new Exception("Cannot locate the clipboard input target.");
            FocusWindow(root);
            SetCursorPos((bounds.Left + bounds.Right) / 2, (bounds.Top + bounds.Bottom) / 2);
            Thread.Sleep(100);
            PointNative actual; GetCursorPos(out actual);
            uint pointerProcess, appProcess;
            GetWindowThreadProcessId(WindowFromPoint(actual), out pointerProcess);
            GetWindowThreadProcessId(root, out appProcess);
            if (pointerProcess != appProcess) throw new Exception("Another application covers the paste target: " +
                WindowDescription(WindowFromPoint(actual)));
            mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
            mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
            Thread.Sleep(200);
            if (GetForegroundWindow() != root) throw new Exception("Cannot focus the application for Ctrl+V.");
            keybd_event(0x11, 0, 0, UIntPtr.Zero);
            keybd_event(0x56, 0, 0, UIntPtr.Zero);
            keybd_event(0x56, 0, 2, UIntPtr.Zero);
            keybd_event(0x11, 0, 2, UIntPtr.Zero);
            WaitUntil(delegate { return Describe(target).Text == path; }, "Native Ctrl+V did not import the copied firmware file.");
        }
        finally
        {
            try
            {
                System.Collections.Specialized.StringCollection current = ClipboardRetry(delegate
                {
                    return Clipboard.ContainsFileDropList()
                        ? Clipboard.GetFileDropList() : new System.Collections.Specialized.StringCollection();
                });
                if (current.Count == 1 && current[0] == path)
                {
                    // Restoring the caller's clipboard is best-effort.
                    TryClipboardRetry(delegate
                    {
                        if (previous == null) Clipboard.Clear(); else Clipboard.SetDataObject(previous, true);
                    });
                }
            }
            finally { SetCursorPos(oldCursor.X, oldCursor.Y); }
        }
    }

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length < 2 || args.Length > 3) { Console.Error.WriteLine("Usage: ReleaseUiTests.exe <release EXE> <fresh directory> [previous V1 sample]"); return 1; }
        Process process = null;
        try
        {
            SetProcessDPIAware();
            string exe = Path.GetFullPath(args[0]);
            string work = Path.GetFullPath(args[1]);
            if (Directory.Exists(work)) throw new Exception("Test directory already exists.");
            Directory.CreateDirectory(work);
            string input = Path.Combine(work, "M4 固件 文件.bin");
            string output = Path.Combine(work, "联合 包 文件.bin");
            File.WriteAllBytes(input, TestSupport.WithM4Header(new byte[] { 0, 1, 2, 3, 255, 9 }));
            process = Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = Path.GetDirectoryName(exe), UseShellExecute = true });
            WaitUntil(delegate { process.Refresh(); return process.MainWindowHandle != IntPtr.Zero; }, "Release GUI window did not appear.");
            // Let the desktop settle after any preceding GUI test; native
            // swatch clicks fail while another window still owns activation.
            Thread.Sleep(3000);
            process.Refresh();
            if (!process.MainWindowTitle.Contains("V0.0.18")) throw new Exception("Release window version is incorrect.");
            IntPtr root = process.MainWindowHandle;
            uint id = (uint)process.Id;
            string settings = Environment.GetEnvironmentVariable("SECC_PACKAGER_SETTINGS_DIR");
            if (String.IsNullOrWhiteSpace(settings)) throw new Exception("Test settings directory is not isolated.");
            string[] colorLabels = { "蓝色", "紫色", "粉色", "橙色", "黄色", "绿色", "银色" };
            string[] colorKeys = { "blue", "purple", "pink", "orange", "yellow", "green", "silver" };
            for (int n = 0; n < colorKeys.Length; n++) ClickSwatch(root, colorLabels[n], colorKeys[n], settings);
            Node inlineUpload = Button(root, "上传到 FTP", 0);
            if (!IsWindowVisible(inlineUpload.Handle)) throw new Exception("FTP upload must be visible inline on startup.");
            foreach (Node child in Children(root))
                if (IsClass(child, "BUTTON") && child.Text == "包校验")
                    throw new Exception("Standalone package verification button must be removed.");
            Click(Button(root, "! 操作说明", 0).Handle);
            DismissError(id, "操作说明", "文件与版本");
            Node browseM4 = Button(root, "选择 M4 固件", 0);
            Node dropTarget = EditInRow(root, browseM4, 0);
            FocusWindow(root);
            Thread.Sleep(200);
            RealDrag(dropTarget.Handle, input);
            WaitUntil(delegate { return Describe(dropTarget.Handle).Text == input; }, "Native file drag did not populate the input path.");
            Node droppedName = EditInMetadataRow(root, browseM4, 0);
            if (Describe(droppedName.Handle).Text != Path.GetFileNameWithoutExtension(input)) throw new Exception("Native file drag did not populate the default name.");
            string copiedInput = Path.Combine(work, "M4_复制固件_V1.bin");
            File.WriteAllBytes(copiedInput, TestSupport.WithM4Header(new byte[] { 5, 4, 3, 2, 1 }));
            PasteCopiedFile(root, dropTarget.Handle, copiedInput);
            if (Describe(droppedName.Handle).Text != Path.GetFileNameWithoutExtension(copiedInput))
                throw new Exception("Native file paste did not populate the default name.");
            string plcInput = Path.Combine(work, "PLC_maya-2.6.7.10.simage");
            string copiedPlcInput = Path.Combine(work, "PLC_maya-2.6.7.11.simage");
            File.WriteAllBytes(plcInput, new byte[] { 1, 3, 5, 7 });
            File.WriteAllBytes(copiedPlcInput, new byte[] { 2, 4, 6, 8 });
            Node browsePlc = Button(root, "选择 PLC 固件", 0);
            Node plcPath = EditInRow(root, browsePlc, 0);
            RealDrag(plcPath.Handle, plcInput);
            WaitUntil(delegate { return Describe(plcPath.Handle).Text == plcInput; }, "Native PLC .simage drag did not populate path.");
            Node plcVersion = EditInMetadataRow(root, browsePlc, 1);
            if (Describe(plcVersion.Handle).Text != "maya-2.6.7.10") throw new Exception("Native PLC drag lost maya version.");
            PasteCopiedFile(root, plcPath.Handle, copiedPlcInput);
            if (Describe(plcVersion.Handle).Text != "maya-2.6.7.11") throw new Exception("Native PLC paste lost maya version.");
            Click(Button(root, "清除 PLC 选择（不删除文件）", 0).Handle);
            WaitUntil(delegate { return Describe(plcPath.Handle).Text == ""; }, "PLC input did not clear after native tests.");
            string secureInput = Path.Combine(work, "secure_board_v12.3_debug.bin");
            File.WriteAllBytes(secureInput, new byte[] { 6, 0xbb, 0xcc });
            Node browseSecure = Button(root, "选择 Secure Chip 固件", 0);
            Node securePath = EditInRow(root, browseSecure, 0);
            if (!(browseM4.Bounds.Top < browseSecure.Bounds.Top && browseSecure.Bounds.Top < browsePlc.Bounds.Top))
                throw new Exception("Secure Chip row is outside its M4/PLC placement.");
            RealDrag(securePath.Handle, secureInput);
            WaitUntil(delegate { return Describe(securePath.Handle).Text == secureInput; }, "Native Secure Chip drag did not populate path.");
            Node secureVersion = EditInMetadataRow(root, browseSecure, 1);
            if (Describe(secureVersion.Handle).Text != "v12") throw new Exception("Native Secure Chip drag used the wrong version.");
            Node clearSecure = Button(root, "清除 Secure Chip 选择（不删除文件）", 0);
            Click(clearSecure.Handle);
            WaitUntil(delegate { return Describe(securePath.Handle).Text == ""; }, "Secure Chip input did not clear after drag.");
            Click(browseSecure.Handle);
            ChooseFile(id, "选择 Secure Chip 固件", secureInput);
            WaitUntil(delegate { return Describe(securePath.Handle).Text == secureInput; }, "Secure Chip file dialog did not populate path.");
            if (Describe(secureVersion.Handle).Text != "v12") throw new Exception("Secure Chip file dialog used the wrong version.");
            Click(clearSecure.Handle);
            WaitUntil(delegate { return Describe(securePath.Handle).Text == ""; }, "Secure Chip input did not clear after selection.");
            Console.WriteLine("PASS native Secure Chip drag, selection and filename version");
            Click(browseM4.Handle);
            ChooseFile(id, "选择 M4 固件", input);
            Node m4Path = EditInRow(root, browseM4, 0);
            Node m4Name = EditInMetadataRow(root, browseM4, 0);
            Node m4Version = EditInMetadataRow(root, browseM4, 1);
            if (Describe(m4Path.Handle).Text != input || Describe(m4Name.Handle).Text != Path.GetFileNameWithoutExtension(input))
                throw new Exception("Browse dialog did not populate path and default firmware name.");
            Click(Button(root, "包生成", 0).Handle);
            DismissError(id, "打包失败", "版本");
            SetText(m4Version.Handle, "V000B01D15");
            Click(Button(root, "选择输出位置", 0).Handle);
            ChooseFile(id, "保存联合固件包", output);
            Node outputButton = Button(root, "包生成", 0);
            Node outputEdit = EditInRow(root, Button(root, "选择输出位置", 0), 0);
            if (Describe(outputEdit.Handle).Text != output) throw new Exception("Save dialog did not populate output path.");
            Click(outputButton.Handle);
            WaitUntil(delegate { return File.Exists(output) && ContainsText(root, "打包并校验成功"); }, "Build did not finish in the release GUI.");
            if (Packager.VerifyFile(output).Entries.Count != 1) throw new Exception("GUI-generated package is invalid.");
            Click(Button(root, "查看包头", 0).Handle);
            IntPtr header = IntPtr.Zero;
            WaitUntil(delegate { header = UntitledHeaderDialog(id); return header != IntPtr.Zero; }, "Untitled header dialog did not appear.");
            if (!PostMessage(header, WM_CLOSE, IntPtr.Zero, IntPtr.Zero)) throw new Exception("Could not close header dialog.");
            WaitUntil(delegate { return UntitledHeaderDialog(id) == IntPtr.Zero; }, "Header dialog did not close.");
            Rect sharedBounds;
            if (!GetWindowRect(root, out sharedBounds)) throw new Exception("Could not read the packaging window bounds.");
            Click(Button(root, "设备升级", 0).Handle);
            WaitUntil(delegate { return ContainsText(root, "准备本地升级"); }, "Upgrade page did not appear.");
            CheckWindowBounds(root, sharedBounds);
            Click(Button(root, "! 操作说明", 0).Handle);
            DismissError(id, "操作说明", "设备升级");
            Node upgradeBrowse = Button(root, "选择升级 BIN", 0);
            Node upgradePath = EditInRow(root, upgradeBrowse, 0);
            if (Describe(upgradePath.Handle).Text != output || !ContainsText(root, "V000B01D15"))
                throw new Exception("Generated package was not handed to the upgrade page.");
            if (!IsWindowEnabled(Button(root, "开始升级", 0).Handle) || !ContainsText(root, "准备本地升级"))
                throw new Exception("A valid package did not enable local upgrade.");
            foreach (Node child in Children(root))
                if (child.Text == "本地升级" || child.Text == "远程升级" || child.Text == "CPID" ||
                    child.Text == "平台地址" || child.Text.Contains("运营平台升级接口尚未接入"))
                    throw new Exception("The direct local upgrade page contains an obsolete mode selector or platform form.");
            Node timeout = Button(root, "超时设置", 0);
            IntPtr settingsLayout = GetParent(GetParent(timeout.Handle));
            List<Node> deviceInputs = new List<Node>();
            foreach (Node child in Children(root))
                if (IsClass(child, "EDIT") && GetParent(GetParent(child.Handle)) == settingsLayout &&
                    IsWindowVisible(child.Handle))
                    deviceInputs.Add(child);
            deviceInputs.Sort(delegate(Node left, Node right) { return left.Bounds.Top.CompareTo(right.Bounds.Top); });
            if (deviceInputs.Count != 2)
                throw new Exception("The upgrade connection settings must include two visible inputs.");
            Node deviceIp = deviceInputs[0], devicePort = deviceInputs[1];
            if (deviceIp.Text != "192.168.198.50" || devicePort.Text != "8090" ||
                deviceIp.Bounds.Left != devicePort.Bounds.Left || deviceIp.Bounds.Bottom > devicePort.Bounds.Top ||
                !IsWindowEnabled(deviceIp.Handle) || !IsWindowEnabled(devicePort.Handle))
                throw new Exception("Direct upgrade entry does not show vertically aligned, editable device IP and port.");
            Click(timeout.Handle);
            IntPtr timeoutDialog = IntPtr.Zero;
            WaitUntil(delegate { timeoutDialog = Dialog(id, "本地升级超时设置"); return timeoutDialog != IntPtr.Zero; },
                "Timeout settings did not open from the local upgrade page.");
            if (!ContainsText(timeoutDialog, "等待版本（秒）")) throw new Exception("The timeout settings form is incomplete.");
            Click(Button(timeoutDialog, "取消", 0).Handle);
            WaitUntil(delegate { return Dialog(id, "本地升级超时设置") == IntPtr.Zero; }, "Timeout settings did not close.");
            if (args.Length == 3)
            {
                string previous = Path.GetFullPath(args[2]);
                if (!File.Exists(previous)) throw new Exception("Previous V1 sample not found.");
                if (Packager.VerifyFile(previous).Entries.Count != 2) throw new Exception("Previous V1 sample has unexpected contents.");
                Click(upgradeBrowse.Handle);
                ChooseFile(id, "选择升级 BIN", previous);
                WaitUntil(delegate { return Describe(upgradePath.Handle).Text == previous; }, "Manual upgrade file was not selected.");
                WaitUntil(delegate { return ContainsText(root, "已选择升级文件：" + Path.GetFileName(previous)); },
                    "The upgrade log did not confirm validation of the selected package.");
            }
            Click(Button(root, "固件打包", 0).Handle);
            WaitUntil(delegate { return IsWindowVisible(Button(root, "包生成", 0).Handle); }, "Packaging page did not return.");
            CheckWindowBounds(root, sharedBounds);
            Console.WriteLine("PASS delivered EXE opens local device settings directly and keeps its window bounds in both directions");
            Node history = ResultHistory(root);
            string beforeClear = Describe(history.Handle).Text;
            if (!beforeClear.Contains("已添加 M4") || !beforeClear.Contains("打包失败") ||
                !beforeClear.Contains("打包并校验成功") || !beforeClear.Contains("已查看包头") ||
                System.Text.RegularExpressions.Regex.Matches(beforeClear, @"(?m)^\[\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\] ").Count < 4)
                throw new Exception("Operation results or timestamps were not retained.");
            Click(Button(root, "一键清理", 0).Handle);
            WaitUntil(delegate { return Describe(history.Handle).Text.Contains("已清空固件选择"); }, "Clear result did not appear.");
            string afterClear = Describe(history.Handle).Text;
            if (!afterClear.Contains("打包失败") || !afterClear.Contains("打包并校验成功") || !afterClear.Contains("已查看包头"))
                throw new Exception("Clearing inputs removed operation history.");
            byte[] corrupt = File.ReadAllBytes(output);
            corrupt[4096] ^= 1;
            string corruptPath = Path.Combine(work, "损坏 联合 包.bin");
            File.WriteAllBytes(corruptPath, corrupt);
            bool rejected = false;
            try { Packager.VerifyFile(corruptPath); }
            catch (InvalidDataException) { rejected = true; }
            if (!rejected) throw new Exception("Core validation did not reject corrupted package.");
            process.CloseMainWindow();
            if (!process.WaitForExit(10000)) throw new Exception("Release window did not close.");
            if (process.ExitCode != 0) throw new Exception("Release returned nonzero exit code.");
            process.Dispose();
            process = Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = Path.GetDirectoryName(exe), UseShellExecute = true });
            WaitUntil(delegate { process.Refresh(); return process.MainWindowHandle != IntPtr.Zero; }, "Reopened release window did not appear.");
            WaitUntil(delegate { try { return ResultHistory(process.MainWindowHandle).Handle != IntPtr.Zero; } catch (Exception) { return false; } }, "Reopened history control did not appear.");
            if (ResultHistory(process.MainWindowHandle).Text != "") throw new Exception("Operation history persisted after the application closed.");
            process.CloseMainWindow();
            if (!process.WaitForExit(10000) || process.ExitCode != 0) throw new Exception("Reopened release did not close cleanly.");
            Console.WriteLine("PASS delivered EXE: seven native swatch clicks, help, native M4/PLC drag and clipboard paste, generate, header, upgrade page, timestamped history retained until restart; core rejects corruption" + (args.Length == 3 ? " and validates prior sample" : ""));
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine("FAIL release UI " + ex); return 1; }
        finally { if (process != null) { process.Refresh(); if (!process.HasExited) process.Kill(); process.Dispose(); } }
    }
}

