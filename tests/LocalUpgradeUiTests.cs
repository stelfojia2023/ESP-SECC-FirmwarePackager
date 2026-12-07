using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using SeccFirmwarePackager;

// The public window is exercised against local-only test inputs and, in later
// cases, a loopback LUP1 server. It does not validate a physical device.
internal static class LocalUpgradeUiTests
{
    private static int versionConfirmationCount;
    private static int rejectNextVersionConfirmation;
    private static string versionConfirmationText;
    private const uint EM_GETRECT = 0x00B2, EM_GETFIRSTVISIBLELINE = 0x00CE;
    [StructLayout(LayoutKind.Sequential)]
    private struct EditRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string title);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll")]
    private static extern IntPtr GetDlgItem(IntPtr hwnd, int item);
    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr GetEditRect(IntPtr hwnd, uint message, IntPtr wParam, out EditRect rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hwnd, System.Text.StringBuilder text, int maxCount);

    // The confirmation message is filled after the dialog and its buttons
    // appear; wait for it instead of reading an empty control.
    private static string ReadDialogMessage(IntPtr dialog)
    {
        for (int attempt = 0; attempt < 100; attempt++)
        {
            System.Text.StringBuilder message = new System.Text.StringBuilder(4096);
            GetWindowText(GetDlgItem(dialog, 65535), message, message.Capacity);
            if (message.Length != 0) return message.ToString();
            Thread.Sleep(20);
        }
        return "";
    }

    private static void StartVersionConfirmationHelper()
    {
        Thread helper = new Thread(delegate()
        {
            while (true)
            {
                IntPtr dialog = FindWindow(null, "确认设备版本");
                uint pid;
                if (dialog != IntPtr.Zero && GetWindowThreadProcessId(dialog, out pid) != 0 &&
                    pid == (uint)System.Diagnostics.Process.GetCurrentProcess().Id)
                {
                    bool reject = Interlocked.CompareExchange(ref rejectNextVersionConfirmation, 0, 0) == 1;
                    int buttonId = reject ? 7 : 6;
                    IntPtr button = GetDlgItem(dialog, buttonId);
                    if (button != IntPtr.Zero)
                    {
                        if (reject) Interlocked.Exchange(ref rejectNextVersionConfirmation, 0);
                        versionConfirmationText = ReadDialogMessage(dialog);
                        Interlocked.Increment(ref versionConfirmationCount);
                        SendMessage(button, 0x00F5, IntPtr.Zero, IntPtr.Zero);
                        while (FindWindow(null, "确认设备版本") == dialog) Thread.Sleep(10);
                    }
                }
                Thread.Sleep(10);
            }
        });
        helper.IsBackground = true; helper.Start();
    }

    private static Thread InitialConfirmation(Action<IntPtr> beforeClick, int buttonId = 6)
    {
        Thread helper = new Thread(delegate()
        {
            DateTime until = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < until)
            {
                IntPtr dialog = FindWindow(null, "确认本地升级");
                uint pid;
                if (dialog != IntPtr.Zero && GetWindowThreadProcessId(dialog, out pid) != 0 &&
                    pid == (uint)System.Diagnostics.Process.GetCurrentProcess().Id)
                {
                    IntPtr button = GetDlgItem(dialog, buttonId);
                    if (button != IntPtr.Zero)
                    {
                        if (beforeClick != null) beforeClick(dialog);
                        SendMessage(button, 0x00F5, IntPtr.Zero, IntPtr.Zero);
                        return;
                    }
                }
                Thread.Sleep(20);
            }
        });
        helper.IsBackground = true;
        return helper;
    }

    private static T Find<T>(Control root, string name) where T : Control
    {
        Control[] found = root.Controls.Find(name, true);
        if (found.Length != 1 || !(found[0] is T)) throw new Exception("Missing control: " + name);
        return (T)found[0];
    }

    private static void DropWithoutPump(Control target, string path)
    {
        DataObject data = new DataObject();
        data.SetData(DataFormats.FileDrop, new[] { path });
        DragEventArgs args = new DragEventArgs(data, 0, 0, 0, DragDropEffects.Copy, DragDropEffects.Copy);
        typeof(Control).GetMethod("OnDragDrop", BindingFlags.Instance | BindingFlags.NonPublic)
            .Invoke(target, new object[] { args });
    }

    private static void Drop(Control target, string path)
    {
        TextBox log = target.Name == "UpgradePackagePath" ? Find<TextBox>(target.FindForm(), "UpgradeOperationLog") : null;
        int logLength = log == null ? 0 : log.TextLength;
        DropWithoutPump(target, path);
        Application.DoEvents();
        if (log != null)
            WaitFor(delegate { return log.TextLength > logLength; }, "Package validation did not report a result.");
    }

    private static void WaitFor(Func<bool> condition, string message)
    {
        DateTime until = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < until)
        {
            Application.DoEvents();
            Thread.Sleep(10);
        }
        if (!condition()) throw new Exception(message);
    }

    private static void CheckReadFirmwareVersionsWithoutPackage(MainForm form, bool mixedResults)
    {
        TextBox path = Find<TextBox>(form, "UpgradePackagePath");
        TextBox ip = Find<TextBox>(form, "LocalDeviceIp");
        TextBox portBox = Find<TextBox>(form, "LocalDevicePort");
        Label status = Find<Label>(form, "UpgradeStatus");
        Button start = Find<Button>(form, "StartUpgradeButton");
        Button read = Find<Button>(form, "ReadFirmwareVersionsButton");
        Rectangle startBounds = start.RectangleToScreen(start.ClientRectangle);
        Rectangle readBounds = read.RectangleToScreen(read.ClientRectangle);
        if (!read.Visible || read.Text != "读取版本" || readBounds.Top != startBounds.Top ||
            readBounds.Left < startBounds.Right || readBounds.Left - startBounds.Right > 12)
            throw new Exception("读取版本 must sit immediately to the right of 开始升级. Found " +
                read.Text + " " + readBounds + " with start at " + startBounds + ".");
        if (form.Controls.Find("StopUpgradeButton", true).Length != 0 ||
            form.Controls.Find("StopUpgradeHint", true).Length != 0)
            throw new Exception("The stop placeholder must be removed.");
        string oldIp = ip.Text, oldPort = portBox.Text, oldStatus = status.Text;
        if (path.Text.Length != 0 || start.Enabled || !read.Enabled)
            throw new Exception("An empty local package must allow reading versions and keep start disabled.");

        TcpListener server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        IPEndPoint endpoint = (IPEndPoint)server.LocalEndpoint;
        string failure = null;
        TextBox operationLog = Find<TextBox>(form, "UpgradeOperationLog");
        int oldLogLength = operationLog.TextLength;
        byte[] versions = mixedResults ? new byte[] { 5, 1, 0, 2, (byte)'V', (byte)'1',
            2, 1, 0, 3, 2, 0, 4, 3, 0, 5, 0, 2, (byte)'V', (byte)'5' } :
            new byte[] { 5, 1, 0, 2, (byte)'V', (byte)'1', 2, 0, 2, (byte)'V', (byte)'2',
                3, 0, 2, (byte)'V', (byte)'3', 4, 0, 2, (byte)'V', (byte)'4', 5, 0, 2, (byte)'V', (byte)'5' };
        Thread peer = new Thread(delegate()
        {
            try
            {
                using (TcpClient client = server.AcceptTcpClient())
                using (NetworkStream stream = client.GetStream())
                {
                    stream.ReadTimeout = 10000;
                    Request query = ReadRequest(stream, 6);
                    byte[] expected = { 5, 1, 2, 3, 4, 5 };
                    if (query.Payload.Length != expected.Length) throw new Exception("Wrong version query length.");
                    for (int i = 0; i < expected.Length; i++)
                        if (query.Payload[i] != expected[i]) throw new Exception("Wrong version query target count or order.");
                    Reply(stream, query, versions);
                    if (stream.ReadByte() >= 0) throw new Exception("The read-only action sent another command.");
                }
            }
            catch (Exception e) { failure = e.Message; }
        });
        peer.IsBackground = true;
        try
        {
            ip.Text = endpoint.Address.ToString(); portBox.Text = endpoint.Port.ToString();
            peer.Start();
            read.PerformClick();
            if (read.Enabled || start.Enabled)
                throw new Exception("A version query must keep read and start disabled while it runs.");
            WaitFor(delegate
            {
                return read.Enabled && operationLog.TextLength > oldLogLength;
            }, "The read-only version result did not appear in the upgrade log.");
            string report = operationLog.Text.Substring(oldLogLength);
            string[] expectedResults = mixedResults ?
                new[] { "PFC：V1", "LLC：未就绪", "M4：不支持查询", "PLC：不可用", "ESP32：V5" } :
                new[] { "PFC：V1", "LLC：V2", "M4：V3", "PLC：V4", "ESP32：V5" };
            if (!report.Contains(endpoint.ToString()) || !expectedResults.All(report.Contains))
                throw new Exception("The version result did not distinguish all five firmware versions and states: " + report);
            if (path.Text.Length != 0 || status.Text != oldStatus || start.Enabled || read.Text != "读取版本")
                throw new Exception("Read-only version results changed the upgrade package or task state.");
            if (!peer.Join(3000) || failure != null || server.Pending())
                throw new Exception("The read-only command was not the sole request: " + failure);
        }
        finally { server.Stop(); ip.Text = oldIp; portBox.Text = oldPort; }
    }

    private static void CheckReadFirmwareVersionsConnectionFailure(MainForm form)
    {
        TextBox ip = Find<TextBox>(form, "LocalDeviceIp");
        TextBox port = Find<TextBox>(form, "LocalDevicePort");
        Button read = Find<Button>(form, "ReadFirmwareVersionsButton");
        TextBox log = Find<TextBox>(form, "UpgradeOperationLog");
        string oldIp = ip.Text, oldPort = port.Text;
        int oldLogLength = log.TextLength;
        using (Socket closedPeer = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        {
            closedPeer.ExclusiveAddressUse = true;
            closedPeer.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            IPEndPoint endpoint = (IPEndPoint)closedPeer.LocalEndPoint;
            try
            {
                ip.Text = endpoint.Address.ToString();
                port.Text = endpoint.Port.ToString();
                read.PerformClick();
                WaitFor(delegate { return read.Enabled && log.TextLength > oldLogLength; },
                    "A failed version connection must report an error and allow retry.");
                string report = log.Text.Substring(oldLogLength);
                if (read.Text != "读取版本" || !report.Contains(endpoint.ToString()) ||
                    !report.Contains("读取固件版本失败") || report.Contains("PFC：") || report.Contains("ESP32："))
                    throw new Exception("The upgrade log did not report the failed version connection: " + report);
            }
            finally { ip.Text = oldIp; port.Text = oldPort; }
        }
    }

    private static int VisibleLogLines(TextBox log)
    {
        EditRect edit;
        GetEditRect(log.Handle, EM_GETRECT, IntPtr.Zero, out edit);
        Rectangle visible = log.RectangleToScreen(Rectangle.FromLTRB(edit.Left, edit.Top, edit.Right, edit.Bottom));
        for (Control ancestor = log.Parent; ancestor != null; ancestor = ancestor.Parent)
            visible.Intersect(ancestor.RectangleToScreen(ancestor.ClientRectangle));

        int first = (int)SendMessage(log.Handle, EM_GETFIRSTVISIBLELINE, IntPtr.Zero, IntPtr.Zero);
        int firstChar = log.GetFirstCharIndexFromLine(first);
        int nextChar = log.GetFirstCharIndexFromLine(first + 1);
        if (firstChar < 0 || nextChar < 0) throw new Exception("The log test needs several actual entries.");
        int lineHeight = log.GetPositionFromCharIndex(nextChar).Y - log.GetPositionFromCharIndex(firstChar).Y;
        if (lineHeight <= 0) throw new Exception("Could not measure the Windows edit control's line spacing.");
        int count = 0;
        for (int line = first; ; line++)
        {
            int index = log.GetFirstCharIndexFromLine(line);
            if (index < 0 || index >= log.TextLength) break;
            Point start = log.PointToScreen(log.GetPositionFromCharIndex(index));
            if (start.Y + lineHeight > visible.Bottom) break;
            if (start.Y >= visible.Top) count++;
        }
        return count;
    }

    private static void CheckUpgradeLogLayout(string source, string work)
    {
        string layoutWork = Path.Combine(work, "upgrade-log-layout");
        Directory.CreateDirectory(layoutWork);
        using (MainForm form = new MainForm())
        {
            form.Show(); Application.DoEvents();
            Find<Button>(form, "UpgradePageTab").PerformClick(); Application.DoEvents();
            TextBox log = Find<TextBox>(form, "UpgradeOperationLog");
            for (int query = 0; query < 28; query++) CheckReadFirmwareVersionsWithoutPackage(form, true);
            string before = log.Text;
            float dpi;
            using (Graphics graphics = form.CreateGraphics()) dpi = graphics.DpiY;
            int originalHeight = form.Height;
            int originalLines = VisibleLogLines(log);
            Console.WriteLine("Upgrade log at {0} DPI, default window {1} x {2}: {3} full visible body lines",
                dpi, form.Width, form.Height, originalLines);
            if (dpi == 96 && originalLines < 8)
                throw new Exception("The default window must show at least eight upgrade log body lines at 100% scaling.");

            form.Height += 96; Application.DoEvents();
            int tallerLines = VisibleLogLines(log);
            Console.WriteLine("Upgrade log at {0} DPI, taller window {1} x {2}: {3} full visible body lines",
                dpi, form.Width, form.Height, tallerLines);
            if (form.Height <= originalHeight || tallerLines <= originalLines)
                throw new Exception("Making the window taller must expose more full upgrade log body lines.");

            Find<Button>(form, "PackPageTab").PerformClick();
            Find<Button>(form, "UpgradePageTab").PerformClick();
            Application.DoEvents();
            if (log.Text != before)
                throw new Exception("Resizing and switching pages must retain the upgrade log entries in order.");
            Console.WriteLine("PASS resize and page switching preserve the upgrade log entries");
            form.Height = originalHeight; Application.DoEvents();
            CheckSelectedPackageLogLayout(form, layoutWork, false);
            CheckLostEndContinueAfterLookupFailure(form, source, layoutWork, true);
            form.Close();
        }
    }

    private static void CheckSelectedPackageLogLayout(MainForm form, string work, bool resumable)
    {
        TextBox log = Find<TextBox>(form, "UpgradeOperationLog");
        TextBox packagePath = Find<TextBox>(form, "UpgradePackagePath");
        Button start = Find<Button>(form, "StartUpgradeButton");
        Button resume = Find<Button>(form, "ContinueUpgradeButton");
        Button read = Find<Button>(form, "ReadFirmwareVersionsButton");
        Label task = Find<Label>(form, "UpgradeLastTask");
        string oldTask = task.Text;
        float dpi;
        using (Graphics graphics = form.CreateGraphics()) dpi = graphics.DpiY;
        foreach (int count in new[] { 5, 6 })
        {
            FirmwareInput[] targets = new FirmwareInput[count];
            for (int i = 0; i < count; i++)
            {
                FirmwareType type = (FirmwareType)(i + 1);
                string path = Path.Combine(work, "layout-" + type + ".bin");
                byte[] image = new byte[] { 1, 2, 3 };
                File.WriteAllBytes(path, type == FirmwareType.M4 ? TestSupport.WithM4Header(image) : image);
                targets[i] = new FirmwareInput { Type = type, Name = type.ToString(), Path = path,
                    Version = type == FirmwareType.PLC ? "maya-4" : "V" + (i + 1) };
            }
            string bundle = Path.Combine(work, "layout-" + count + ".bin");
            Packager.Build(targets, bundle);
            int logStart = log.TextLength;
            Drop(packagePath, bundle);
            WaitFor(delegate { return start.Enabled && packagePath.Text == bundle; }, "The selected package must be ready.");
            string entry = log.Text.Substring(logStart);
            if (!entry.Contains(Path.GetFileName(bundle)) || !targets.All(target =>
                entry.Contains(Packager.DisplayName(target.Type) + " " + target.Version)))
                throw new Exception("The selection must log every target version for the selected package.");
            Size defaultSize = form.Size;
            foreach (Size windowSize in new[] { defaultSize, form.MinimumSize })
            {
                form.Size = windowSize; Application.DoEvents();
                int lines = VisibleLogLines(log);
                Console.WriteLine("Upgrade log at {0} DPI, window {1} x {2}, with {3} selected targets (resumable task: {4}): {5} full visible body lines",
                    dpi, form.Width, form.Height, count, resumable, lines);
                if (dpi == 96 && lines < 8)
                    throw new Exception("The upgrade window must show eight log lines with a selected package and optional resumable task.");
                if (resumable && (resume.PointToScreen(Point.Empty).Y != read.PointToScreen(Point.Empty).Y ||
                    resume.PointToScreen(Point.Empty).X + resume.Width >= start.PointToScreen(Point.Empty).X))
                    throw new Exception("The resume control must sit on the left of the fixed upgrade actions.");
            }
            form.Size = defaultSize; Application.DoEvents();
            if (resumable && (!resume.Visible || !resume.Enabled || !task.Visible || task.Text != oldTask))
                throw new Exception("Changing the candidate must keep the original task identifiable and resumable.");
        }
    }

    private static void CheckRejectedDeviceState(MainForm form, string package, byte state)
    {
        TcpListener server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        string failure = null;
        bool gotStatus = false, gotBegin = false;
        Thread peer = new Thread(delegate()
        {
            try
            {
                using (TcpClient client = server.AcceptTcpClient())
                using (NetworkStream stream = client.GetStream())
                {
                    stream.ReadTimeout = 5000;
                    byte[] request = new byte[16];
                    int n = 0;
                    while (n < request.Length)
                    {
                        int read = stream.Read(request, n, request.Length - n);
                        if (read == 0) throw new Exception("Status request was truncated.");
                        n += read;
                    }
                    if (request[0] != 0x4c || request[1] != 0x55 || request[2] != 0x50 ||
                        request[3] != 0x31 || request[4] != 1 || request[5] != 1 ||
                        request[6] != 0 || request[7] != 0 || request[12] != 0 ||
                        request[13] != 0 || request[14] != 0 || request[15] != 0)
                        throw new Exception("The status request did not match LUP1.");
                    gotStatus = true;
                    byte[] reply = new byte[] { 0x4c, 0x55, 0x50, 0x31, 1, 0x81, 0, 0,
                        request[8], request[9], request[10], request[11], 0, 0, 0, 3, 0, 0, state };
                    stream.Write(reply, 0, reply.Length);
                    stream.ReadTimeout = 1000;
                    try { gotBegin = stream.ReadByte() >= 0; }
                    catch (IOException) { }
                }
            }
            catch (Exception e) { failure = e.Message; }
        });
        peer.IsBackground = true;
        peer.Start();
        Thread confirm = InitialConfirmation(null);
        try
        {
            Drop(Find<TextBox>(form, "UpgradePackagePath"), package);
            Find<TextBox>(form, "LocalDeviceIp").Text = "127.0.0.1";
            Find<TextBox>(form, "LocalDevicePort").Text = port.ToString();
            confirm.Start();
            Find<Button>(form, "StartUpgradeButton").PerformClick();
            string expected = state == 1 ? "拔枪" : "状态未知";
            WaitFor(delegate { return Find<Label>(form, "UpgradeStatus").Text.Contains(expected); },
                "A plugged or unknown device state must stop the transfer.");
            if (!peer.Join(3000)) throw new Exception("The local simulator did not finish.");
            if (!gotStatus || gotBegin || failure != null)
                throw new Exception("Plugged device was not safely rejected: " + failure);
        }
        finally { server.Stop(); }
    }

    private sealed class Request
    {
        public byte Command;
        public int Sequence;
        public byte[] Payload;
    }

    private static byte[] ReadExactly(NetworkStream stream, int length)
    {
        byte[] bytes = new byte[length];
        int done = 0;
        while (done < length)
        {
            int n = stream.Read(bytes, done, length - done);
            if (n == 0) throw new Exception("Client closed before the full LUP1 request.");
            done += n;
        }
        return bytes;
    }

    private static int ReadNetworkInt(byte[] bytes, int offset)
    {
        return IPAddress.NetworkToHostOrder(BitConverter.ToInt32(bytes, offset));
    }

    private static byte[] NetworkInt(int value)
    {
        return BitConverter.GetBytes(IPAddress.HostToNetworkOrder(value));
    }

    private static Request ReadRequest(NetworkStream stream, byte expected)
    {
        byte[] header = ReadExactly(stream, 16);
        if (header[0] != 0x4c || header[1] != 0x55 || header[2] != 0x50 || header[3] != 0x31 ||
            header[4] != 1 || header[5] != expected || header[6] != 0 || header[7] != 0)
            throw new Exception("Unexpected LUP1 request header, expected command " + expected);
        int length = ReadNetworkInt(header, 12);
        if (length < 0 || length > 4116) throw new Exception("Request length outside protocol bounds.");
        return new Request { Command = expected, Sequence = ReadNetworkInt(header, 8), Payload = ReadExactly(stream, length) };
    }

    private static void Reply(NetworkStream stream, Request request, byte[] data)
    {
        byte[] frame = new byte[18 + data.Length];
        frame[0] = 0x4c; frame[1] = 0x55; frame[2] = 0x50; frame[3] = 0x31;
        frame[4] = 1; frame[5] = (byte)(request.Command | 0x80);
        Buffer.BlockCopy(NetworkInt(request.Sequence), 0, frame, 8, 4);
        Buffer.BlockCopy(NetworkInt(data.Length + 2), 0, frame, 12, 4);
        Buffer.BlockCopy(data, 0, frame, 18, data.Length);
        // A real byte stream may split a frame at any boundary.
        stream.Write(frame, 0, 5); Thread.Sleep(2);
        stream.Write(frame, 5, frame.Length - 5);
    }

    private static void ReplyError(NetworkStream stream, Request request, byte code)
    {
        byte[] frame = new byte[] { 0x4c, 0x55, 0x50, 0x31, 1, (byte)(request.Command | 0x80), 0, 0,
            0, 0, 0, 0, 0, 0, 0, 2, 0, code };
        Buffer.BlockCopy(NetworkInt(request.Sequence), 0, frame, 8, 4);
        stream.Write(frame, 0, frame.Length);
    }

    private static byte[] MatchingVersions()
    {
        byte[] text = System.Text.Encoding.UTF8.GetBytes("V000B01D15");
        byte[] reply = new byte[1 + 2 * (3 + text.Length)];
        reply[0] = 2;
        int at = 1;
        foreach (byte type in new byte[] { 3, 5 })
        {
            reply[at++] = type; reply[at++] = 0; reply[at++] = (byte)text.Length;
            Buffer.BlockCopy(text, 0, reply, at, text.Length);
            at += text.Length;
        }
        return reply;
    }

    private static void CheckPlcVersionWarnings(MainForm form, string work)
    {
        string firmware = Path.Combine(work, "plc-fixture.bin");
        File.WriteAllBytes(firmware, new byte[] { 1 });
        foreach (string version in new[] { "maya-2.6.7.10ab", "MAYA-2.6.7.10" })
        {
            string candidate = Path.Combine(work, "plc-" + Guid.NewGuid().ToString("N") + ".bin");
            Packager.Build(new[] { new FirmwareInput { Type = FirmwareType.PLC, Path = firmware,
                Name = "PLC", Version = version } }, candidate);
            Drop(Find<TextBox>(form, "UpgradePackagePath"), candidate);
            string message = null;
            Thread confirm = InitialConfirmation(delegate(IntPtr dialog) { message = ReadDialogMessage(dialog); }, 7);
            confirm.Start();
            Find<Button>(form, "StartUpgradeButton").PerformClick();
            WaitFor(delegate { return Find<Label>(form, "UpgradeStatus").Text.Contains("已取消本地升级"); },
                "Could not cancel the PLC confirmation.");
            bool legacyLengthOnly = version.StartsWith("maya-", StringComparison.Ordinal);
            if (message == null || message.Contains("旧固件可能无法查询 15 字节") != legacyLengthOnly ||
                message.Contains("PLC 安装要求版本以小写 maya- 开头") == legacyLengthOnly)
                throw new Exception("PLC confirmation did not distinguish the legacy length limit from the required prefix.");
        }
    }

    private static void AssertCompletedStages(MainForm form, int count, int? percent = null, bool showCurrent = true)
    {
        string[] titles = { "包检验", "连接成功", "文件传输", "MD5校验", "安装完成", "版本核对" };
        bool awaiting = !showCurrent && count >= 4 && Find<Button>(form, "ContinueUpgradeButton").Visible;
        for (int i = 1; i <= titles.Length; ++i)
        {
            Label stage = Find<Label>(form, "UpgradeStage" + i);
            if (!stage.Visible || stage.Text != titles[i - 1])
                throw new Exception("Unexpected title for upgrade step " + i + ": " + stage.Text);
            Panel line = Find<Panel>(form, "UpgradeStageLine" + i);
            bool current = showCurrent && i == count + 1;
            string state = i <= count ? "已完成" : current ? "当前阶段" :
                awaiting && i == count + 1 ? "待确认" : "未开始";
            Color lineColor = i <= count ? UiColors.Success : current ? UiColors.Blue : UiColors.Border;
            if (!line.Visible || line.ForeColor != lineColor || stage.AccessibleName != titles[i - 1] + "，" + state)
                throw new Exception("Unexpected stage indication for step " + i + " after " + count + " completed steps.");
            Label marker = Find<Label>(form, "UpgradeStageState" + i);
            if (!marker.Visible || marker.Text != state || !marker.Parent.ClientRectangle.Contains(marker.Bounds))
                throw new Exception("The stage must show its state with visible text: " + titles[i - 1]);
        }
        Label ratio = Find<Label>(form, "UpgradeTransferPercent");
        if (ratio.Visible != percent.HasValue || (percent.HasValue && ratio.Text != percent.Value + "%"))
            throw new Exception("Unexpected visible acknowledged transfer percentage: " + ratio.Text);
    }

    private static void AssertStartLabel(MainForm form, bool processing)
    {
        Button button = Find<Button>(form, "StartUpgradeButton");
        if (button.Enabled == processing || button.Text != (processing ? "升级处理中…" : "开始升级"))
            throw new Exception("Start button did not reflect the current upgrade operation.");
    }

    private static void CheckCompleteTransfer(MainForm form, string source, string work, bool endObservation = false,
        MaintenanceFixture maintenance = null)
    {
        string candidate = Path.Combine(work, "frozen-input.bin");
        PackageReport fixture = Packager.VerifyFile(source);
        FirmwareInput[] inputs = new FirmwareInput[fixture.Entries.Count];
        for (int i = 0; i < inputs.Length; i++)
        {
            FirmwareEntry entry = fixture.Entries[i];
            string path = Path.Combine(work, "progress-" + entry.Type + ".bin");
            byte[] image = new byte[8 * 4096]; // Make each ACK advance by less than ten points.
            File.WriteAllBytes(path, entry.Type == FirmwareType.M4 ? TestSupport.WithM4Header(image) : image);
            inputs[i] = new FirmwareInput { Type = entry.Type, Path = path, Name = entry.Name, Version = entry.Version };
        }
        Packager.Build(inputs, candidate);
        byte[] expected = File.ReadAllBytes(candidate);
        byte[] task = new byte[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 };
        TcpListener server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        string failure = null;
        bool received = false, confirmed = false, observedWaiting = false;
        string confirmationError = null;
        int priorVersionConfirmations = versionConfirmationCount;
        ManualResetEvent showTransferStart = new ManualResetEvent(false);
        ManualResetEvent showFirstProgress = new ManualResetEvent(false);
        ManualResetEvent showTransferComplete = new ManualResetEvent(false);
        ManualResetEvent showInstalling = new ManualResetEvent(false);
        ManualResetEvent showInstalled = new ManualResetEvent(false);
        Thread peer = new Thread(delegate()
        {
            try
            {
                using (TcpClient client = server.AcceptTcpClient())
                using (NetworkStream stream = client.GetStream())
                {
                    client.NoDelay = true;
                    stream.ReadTimeout = 10000;
                    Request status = ReadRequest(stream, 1);
                    if (status.Payload.Length != 0) throw new Exception("Status request must have no payload.");
                    Reply(stream, status, new byte[] { 0 });
                    Request versions = ReadRequest(stream, 6);
                    if (versions.Payload.Length != 3 || versions.Payload[0] != 2 ||
                        versions.Payload[1] != 3 || versions.Payload[2] != 5)
                        throw new Exception("Before-upgrade version request must use the package's actual targets.");
                    Reply(stream, versions, new byte[] { 2, 3, 1, 0, 5, 1, 0 });
                    Request begin = ReadRequest(stream, 2);
                    if (versionConfirmationCount <= priorVersionConfirmations)
                        throw new Exception("BEGIN was sent before the before-version confirmation.");
                    if (begin.Payload.Length != 4 || ReadNetworkInt(begin.Payload, 0) != expected.Length)
                        throw new Exception("Begin must declare the complete package length.");
                    Reply(stream, begin, task);
                    int offset = 0;
                    while (offset < expected.Length)
                    {
                        Request data = ReadRequest(stream, 3);
                        if (offset == 0 && !showTransferStart.WaitOne(10000))
                            throw new Exception("The UI did not show 0% before an ACK.");
                        if (data.Payload.Length < 21 || data.Payload.Length > 4116 || ReadNetworkInt(data.Payload, 16) != offset)
                            throw new Exception("Data block length or offset was invalid.");
                        for (int i = 0; i < task.Length; i++)
                            if (data.Payload[i] != task[i]) throw new Exception("Data block task ID differs.");
                        int length = data.Payload.Length - 20;
                        for (int i = 0; i < length; i++)
                            if (data.Payload[20 + i] != expected[offset + i]) throw new Exception("Sent bytes differ from the confirmed snapshot.");
                        offset += length;
                        byte[] ack = new byte[20];
                        Buffer.BlockCopy(task, 0, ack, 0, 16);
                        Buffer.BlockCopy(NetworkInt(offset), 0, ack, 16, 4);
                        Reply(stream, data, ack);
                        if (offset == 4096 && !showFirstProgress.WaitOne(10000))
                            throw new Exception("The UI did not show in-flight progress after the first ACK.");
                    }
                    Request end = ReadRequest(stream, 4);
                    if (end.Payload.Length != 16) throw new Exception("End request has the wrong task ID length.");
                    for (int i = 0; i < task.Length; i++)
                        if (end.Payload[i] != task[i]) throw new Exception("End task ID differs.");
                    if (!showTransferComplete.WaitOne(10000))
                        throw new Exception("The UI did not show completed transfer while waiting for END.");
                    Reply(stream, end, task);
                    received = true;
                    Request waiting = ReadRequest(stream, 5);
                    Reply(stream, waiting, new byte[] { 1 });
                    Request matchedWhileWaiting = ReadRequest(stream, 6);
                    Reply(stream, matchedWhileWaiting, MatchingVersions());
                    observedWaiting = true;
                    if (endObservation)
                    {
                        if (stream.ReadByte() != -1) throw new Exception("Ending desktop observation sent a command to the device.");
                        return;
                    }
                    Reply(stream, ReadRequest(stream, 5), new byte[] { 2 });
                    Request matchedWhileInstalling = ReadRequest(stream, 6);
                    if (!showInstalling.WaitOne(10000))
                        throw new Exception("The UI did not show the reported installation state before a version reply.");
                    Reply(stream, matchedWhileInstalling, MatchingVersions());
                    Reply(stream, ReadRequest(stream, 5), new byte[] { 3 });
                    Request matchedAfterFinish = ReadRequest(stream, 6);
                    if (!showInstalled.WaitOne(10000))
                        throw new Exception("The UI did not show installation complete before a version reply.");
                    Reply(stream, matchedAfterFinish, MatchingVersions());
                }
            }
            catch (Exception e) { failure = e.Message; }
        });
        peer.IsBackground = true;
        peer.Start();
        Thread confirm = InitialConfirmation(delegate(IntPtr dialog)
        {
            string message = ReadDialogMessage(dialog);
            if (!message.Contains("保留该包并返回“设备忙”") || !message.Contains("旧固件可能用新任务替换"))
                confirmationError = "The first confirmation must distinguish current package protection from legacy replacement risk.";
            // Replace the selected file after the user sees the snapshot.
            File.WriteAllBytes(candidate, new byte[] { 9, 9, 9 });
            confirmed = true;
        });
        try
        {
            TextBoxBase log = Find<TextBoxBase>(form, "UpgradeOperationLog");
            if (!log.Visible || !log.Multiline || !log.ReadOnly)
                throw new Exception("The upgrade page must expose a readable, read-only operation log.");
            int logStart = log.TextLength;
            Drop(Find<TextBox>(form, "UpgradePackagePath"), candidate);
            if (maintenance == null)
            {
                Find<TextBox>(form, "LocalDeviceIp").Text = "127.0.0.1";
                Find<TextBox>(form, "LocalDevicePort").Text = port.ToString();
            }
            else maintenance.Peer = new IPEndPoint(IPAddress.Loopback, port);
            confirm.Start();
            Find<Button>(form, "StartUpgradeButton").PerformClick();
            Button readVersions = Find<Button>(form, "ReadFirmwareVersionsButton");
            if (readVersions.Enabled) throw new Exception("Starting an upgrade must disable version reading.");
            AssertStartLabel(form, true);
            AssertCompletedStages(form, 0);
            WaitFor(delegate { return Find<Label>(form, "UpgradeStatus").Text.Contains("包传输进度：0%"); },
                "The transfer must start at 0% before the first ACK.");
            AssertCompletedStages(form, 2, 0);
            showTransferStart.Set();
            WaitFor(delegate { return Find<Label>(form, "UpgradeTransferPercent").Text == "5%"; },
                "The first 4096-byte ACK in the 68 KiB package must show 5% before the next ACK.");
            AssertCompletedStages(form, 2, 5);
            AssertStartLabel(form, true);
            if (endObservation && (Find<Button>(form, "RestoreMaintenanceIpButton").Enabled ||
                Find<Button>(form, "EndUpgradeWaitButton").Visible))
                throw new Exception("The transfer exposed restore or end-wait early.");
            showFirstProgress.Set();
            WaitFor(delegate { return Find<Label>(form, "UpgradeStatus").Text.Contains("等待设备确认 MD5 校验"); },
                "The last ACK must show 100% before device validation.");
            AssertCompletedStages(form, 3, 100);
            showTransferComplete.Set();
            WaitFor(delegate { return Find<RichTextBox>(form, "ResultDetails").Text.Contains("设备已接收并校验"); },
                "Completed transfer must report device receipt and verification.");
            WaitFor(delegate
            {
                string state = Find<Label>(form, "UpgradeStatus").Text;
                return state.Contains("等待安装") && state.Contains("当前版本与目标一致");
            }, "Matching versions must not hide a task that is still waiting for installation.");
            if (!Find<Label>(form, "UpgradeStatus").Text.Contains("不能证明本次重新写入"))
                throw new Exception("Matching versions while waiting must retain the evidence limitation.");
            AssertStartLabel(form, true);
            AssertCompletedStages(form, 4, 100);
            if (endObservation)
            {
                Button restore = Find<Button>(form, "RestoreMaintenanceIpButton");
                Button endWait = Find<Button>(form, "EndUpgradeWaitButton");
                if (restore.Enabled || !endWait.Visible || !endWait.Enabled || readVersions.Enabled)
                    throw new Exception("While observing, restore must be disabled and only client end-wait offered.");
                endWait.PerformClick();
                WaitFor(delegate { return restore.Enabled && !endWait.Visible; }, "Ending observation did not release restore.");
                if (!Find<Button>(form, "ContinueUpgradeButton").Visible ||
                    !Find<Label>(form, "UpgradeStatus").Text.Contains("已结束工具等待"))
                    throw new Exception("Ending observation lost the option to resume or misstated the result.");
                AssertCompletedStages(form, 4, 100, showCurrent: false);
                if (!peer.Join(3000) || failure != null)
                    throw new Exception("Ending observation did not close just the query connection: " + failure);
                return;
            }
            WaitFor(delegate { return Find<Label>(form, "UpgradeStatus").Text.Contains("设备安装中"); },
                "The installation state must be displayed while the version reply is pending.");
            AssertCompletedStages(form, 4, 100);
            showInstalling.Set();
            WaitFor(delegate
            {
                string state = Find<Label>(form, "UpgradeStatus").Text;
                return state.Contains("任务已结束") && state.Contains("版本待核对");
            }, "Device installation must be confirmed before waiting for the version reply.");
            AssertCompletedStages(form, 5, 100);
            showInstalled.Set();
            WaitFor(delegate
            {
                string state = Find<Label>(form, "UpgradeStatus").Text;
                return state.Contains("任务已结束") && state.Contains("版本核对通过");
            }, "The finished task and matching versions must be displayed separately.");
            AssertCompletedStages(form, 6, 100);
            AssertStartLabel(form, false);
            if (!readVersions.Enabled) throw new Exception("Completing an upgrade must re-enable version reading.");
            if (!peer.Join(3000)) throw new Exception("The simulated transfer did not finish.");
            if (versionConfirmationText == null || !versionConfirmationText.Contains("未就绪") ||
                !versionConfirmationText.Contains("不能证明本次重新写入"))
                confirmationError = "The version confirmation must show queried versions and the evidence limitation.";
            if (!confirmed || !received || !observedWaiting || failure != null || confirmationError != null)
                throw new Exception("Transfer failed: " + failure + " " + confirmationError);
            AssertTransferMilestones(log.Text.Substring(logStart));
        }
        finally
        {
            showTransferStart.Set(); showFirstProgress.Set(); showTransferComplete.Set();
            showInstalling.Set(); showInstalled.Set(); server.Stop();
        }
    }

    private static void AssertTransferMilestones(string log)
    {
        int connected = log.IndexOf("TCP 已连接", StringComparison.Ordinal);
        int accepted = log.IndexOf("设备已受理升级", StringComparison.Ordinal);
        int receipt = log.IndexOf("设备已接收并校验", StringComparison.Ordinal);
        int comparison = log.IndexOf("运行版本对比：", StringComparison.Ordinal);
        System.Text.RegularExpressions.MatchCollection progress =
            System.Text.RegularExpressions.Regex.Matches(log, @"包传输进度：[^\r\n]*?(\d+)%");
        if (connected < 0 || accepted <= connected || progress.Count != 11 ||
            progress[0].Index <= accepted || receipt <= progress[progress.Count - 1].Index || comparison <= receipt)
            throw new Exception("Missing or out-of-order local upgrade log milestones.");
        int previous = -1;
        for (int i = 0; i < progress.Count; i++)
        {
            int percent = Int32.Parse(progress[i].Groups[1].Value);
            if (progress[i].Value != "包传输进度：" + percent + "%" ||
                (i == 0 && percent != 0) || (i == progress.Count - 1 && percent != 100) ||
                percent <= previous || (i > 0 && percent / 10 <= previous / 10))
                throw new Exception("Progress must describe acknowledged offsets at bounded intervals from 0 to 100 percent.");
            previous = percent;
        }
        string versions = log.Substring(comparison);
        if (!System.Text.RegularExpressions.Regex.IsMatch(versions,
            @"M4[^\r\n]*目标[^\r\n]*V000B01D15[^\r\n]*(?:当前|实际|运行)[^\r\n]*V000B01D15") ||
            !System.Text.RegularExpressions.Regex.IsMatch(versions,
            @"ESP32[^\r\n]*目标[^\r\n]*V000B01D15[^\r\n]*(?:当前|实际|运行)[^\r\n]*V000B01D15"))
            throw new Exception("Version comparison must include target and observed versions for each package target.");
        if (log.Contains("安装成功") || log.Contains("升级成功"))
            throw new Exception("Transfer and version evidence must not claim installation success.");
    }

    private static void CheckLostEndResponse(MainForm form, string source, string work, int recoveredState)
    {
        string candidate = Path.Combine(work, "lost-end-" + recoveredState + ".bin");
        File.Copy(source, candidate);
        byte[] expected = File.ReadAllBytes(candidate);
        byte[] task = new byte[] { 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31 };
        TcpListener server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        string failure = null;
        bool confirmed = false, queried = false;
        Thread peer = new Thread(delegate()
        {
            try
            {
                using (TcpClient client = server.AcceptTcpClient())
                using (NetworkStream stream = client.GetStream())
                {
                    stream.ReadTimeout = 10000;
                    Reply(stream, ReadRequest(stream, 1), new byte[] { 0 });
                    Reply(stream, ReadRequest(stream, 6), new byte[] { 2, 3, 1, 0, 5, 1, 0 });
                    Request begin = ReadRequest(stream, 2);
                    if (ReadNetworkInt(begin.Payload, 0) != expected.Length) throw new Exception("Wrong begin length.");
                    Reply(stream, begin, task);
                    int offset = 0;
                    while (offset < expected.Length)
                    {
                        Request data = ReadRequest(stream, 3);
                        if (data.Payload.Length < 21 || ReadNetworkInt(data.Payload, 16) != offset)
                            throw new Exception("Invalid data offset.");
                        int length = data.Payload.Length - 20;
                        for (int i = 0; i < length; i++)
                            if (data.Payload[20 + i] != expected[offset + i]) throw new Exception("Invalid package bytes.");
                        offset += length;
                        byte[] ack = new byte[20];
                        Buffer.BlockCopy(task, 0, ack, 0, 16);
                        Buffer.BlockCopy(NetworkInt(offset), 0, ack, 16, 4);
                        Reply(stream, data, ack);
                    }
                    ReadRequest(stream, 4); // Device accepted the end, but the response is lost.
                }
                using (TcpClient client = server.AcceptTcpClient())
                using (NetworkStream stream = client.GetStream())
                {
                    stream.ReadTimeout = 10000;
                    Request query = ReadRequest(stream, 5);
                    if (query.Payload.Length != 16) throw new Exception("Recovery did not query the task ID.");
                    for (int i = 0; i < task.Length; i++)
                        if (query.Payload[i] != task[i]) throw new Exception("Recovery queried another task.");
                    queried = true;
                    Reply(stream, query, new byte[] { (byte)recoveredState });
                    Reply(stream, ReadRequest(stream, 6), MatchingVersions());
                    if (recoveredState != 3)
                    {
                        Reply(stream, ReadRequest(stream, 5), new byte[] { 3 });
                        Reply(stream, ReadRequest(stream, 6), MatchingVersions());
                    }
                }
            }
            catch (Exception e) { failure = e.Message; }
        });
        peer.IsBackground = true;
        peer.Start();
        Thread confirm = InitialConfirmation(delegate(IntPtr dialog) { confirmed = true; });
        try
        {
            Drop(Find<TextBox>(form, "UpgradePackagePath"), candidate);
            Find<TextBox>(form, "LocalDeviceIp").Text = "127.0.0.1";
            Find<TextBox>(form, "LocalDevicePort").Text = port.ToString();
            confirm.Start();
            Find<Button>(form, "StartUpgradeButton").PerformClick();
            if (recoveredState != 3)
            {
                string phase = recoveredState == 1 ? "等待安装" : "安装中";
                WaitFor(delegate
                {
                    string state = Find<Label>(form, "UpgradeStatus").Text;
                    return state.Contains(phase) && state.Contains("当前版本与目标一致");
                }, "A recovered waiting or installing task must continue to be observed.");
            }
            WaitFor(delegate
            {
                string state = Find<Label>(form, "UpgradeStatus").Text;
                return state.Contains("任务已结束") && state.Contains("版本核对通过");
            }, "A lost end response must be resolved by querying the original task.");
            if (!peer.Join(3000)) throw new Exception("The recovery simulator did not finish.");
            if (!confirmed || !queried || failure != null) throw new Exception("Recovery failed: " + failure);
        }
        finally { server.Stop(); }
    }

    private static void CheckLongVersionLayout(MainForm form, string work)
    {
        string firmware = Path.Combine(work, "long-version-M4.bin");
        string candidate = Path.Combine(work, "long-version-package.bin");
        File.WriteAllBytes(firmware, TestSupport.WithM4Header(new byte[] { 1, 2, 3 }));
        string version = new string('V', 19);
        Packager.Build(new[] { new FirmwareInput { Type = FirmwareType.M4, Path = firmware,
            Name = "M4", Version = version } }, candidate);
        byte[] expected = File.ReadAllBytes(candidate);
        byte[] task = new byte[] { 144, 145, 146, 147, 148, 149, 150, 151, 152, 153, 154, 155, 156, 157, 158, 159 };
        byte[] versionBytes = System.Text.Encoding.UTF8.GetBytes(version);
        byte[] versions = new byte[4 + versionBytes.Length];
        versions[0] = 1; versions[1] = 3; versions[2] = 0; versions[3] = (byte)versionBytes.Length;
        Buffer.BlockCopy(versionBytes, 0, versions, 4, versionBytes.Length);
        TcpListener server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        string failure = null;
        Thread peer = new Thread(delegate()
        {
            try
            {
                using (TcpClient client = server.AcceptTcpClient())
                using (NetworkStream stream = client.GetStream())
                {
                    stream.ReadTimeout = 10000;
                    ReceiveBundle(stream, expected, task, task, versions);
                    Reply(stream, ReadRequest(stream, 5), new byte[] { 1 });
                    Reply(stream, ReadRequest(stream, 6), versions);
                    Reply(stream, ReadRequest(stream, 5), new byte[] { 3 });
                    Reply(stream, ReadRequest(stream, 6), versions);
                }
            }
            catch (Exception e) { failure = e.Message; }
        });
        peer.IsBackground = true; peer.Start();
        System.Drawing.Size previous = form.Size;
        try
        {
            form.Size = form.MinimumSize; Application.DoEvents();
            StartTestUpgrade(form, candidate, port);
            WaitFor(delegate
            {
                string status = Find<Label>(form, "UpgradeStatus").Text;
                return status.Contains("等待安装") && status.Contains("当前版本与目标一致");
            }, "The long-version task did not report the running version while waiting for installation.");
            TextBox log = Find<TextBox>(form, "UpgradeOperationLog");
            int versionEntry = log.Text.LastIndexOf("运行版本对比：", StringComparison.Ordinal);
            if (!log.WordWrap || log.ScrollBars != ScrollBars.Vertical || versionEntry < 0)
                throw new Exception("Long version details must be readable in the scrolling upgrade log.");
            log.Focus(); log.SelectionStart = log.TextLength; log.ScrollToCaret(); Application.DoEvents();
            Point end = log.GetPositionFromCharIndex(log.TextLength - 1);
            if (!log.ClientRectangle.Contains(end))
                throw new Exception("The end of the upgrade log must be reachable at the minimum window size.");
            WaitFor(delegate { return Find<Label>(form, "UpgradeStatus").Text.Contains("版本核对通过"); },
                "The long-version task did not finish.");
            if (!peer.Join(3000) || failure != null) throw new Exception("Long-version simulation failed: " + failure);
        }
        finally { form.Size = previous; server.Stop(); }
    }

    private static void CheckObservedVersionStates(MainForm form, string source, string work)
    {
        string candidate = Path.Combine(work, "version-states.bin");
        File.Copy(source, candidate);
        byte[] expected = File.ReadAllBytes(candidate);
        byte[] task = new byte[] { 176, 177, 178, 179, 180, 181, 182, 183, 184, 185, 186, 187, 188, 189, 190, 191 };
        TcpListener server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        string failure = null;
        Thread peer = new Thread(delegate()
        {
            try
            {
                using (TcpClient client = server.AcceptTcpClient())
                using (NetworkStream stream = client.GetStream())
                {
                    stream.ReadTimeout = 10000;
                    ReceiveBundle(stream, expected, task);
                    Reply(stream, ReadRequest(stream, 5), new byte[] { 1 });
                    Reply(stream, ReadRequest(stream, 6), new byte[] { 2, 3, 3, 0, 5, 2, 0 });
                    Reply(stream, ReadRequest(stream, 5), new byte[] { 2 });
                    byte[] mismatch = MatchingVersions(); mismatch[4] = (byte)'X';
                    Reply(stream, ReadRequest(stream, 6), mismatch);
                    Reply(stream, ReadRequest(stream, 5), new byte[] { 3 });
                    Reply(stream, ReadRequest(stream, 6), MatchingVersions());
                }
            }
            catch (Exception e) { failure = e.Message; }
        });
        peer.IsBackground = true; peer.Start();
        try
        {
            TextBox log = Find<TextBox>(form, "UpgradeOperationLog");
            int logStart = log.TextLength;
            StartTestUpgrade(form, candidate, port);
            WaitFor(delegate { return Find<Label>(form, "UpgradeStatus").Text.Contains("不支持版本查询"); },
                "Unsupported versions must remain observable without implying that installation is unsupported.");
            string first = log.Text.Substring(logStart);
            if (!first.Contains("不可用") || !first.Contains("不支持查询"))
                throw new Exception("Unavailable and unsupported targets were not distinguished.");
            WaitFor(delegate
            {
                return Find<Label>(form, "UpgradeStatus").Text.Contains("版本待核对") &&
                    log.Text.IndexOf("当前：X000B01D15", logStart, StringComparison.Ordinal) >= 0;
            }, "A partial mismatch must remain visible while waiting.");
            WaitFor(delegate
            {
                string state = Find<Label>(form, "UpgradeStatus").Text;
                return state.Contains("任务已结束") && state.Contains("版本核对通过");
            }, "All matching versions and a finished task must end observation.");
            if (!peer.Join(3000) || failure != null) throw new Exception("Version-state simulation failed: " + failure);
        }
        finally { server.Stop(); }
    }

    private static void CheckAdmissionChanges(MainForm form, string source, string work)
    {
        string candidate = Path.Combine(work, "admission-changes.bin");
        File.Copy(source, candidate);
        TcpListener server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        bool extraRequest = false;
        string failure = null;
        ManualResetEventSlim rejectBegin = new ManualResetEventSlim();
        Thread peer = new Thread(delegate()
        {
            try
            {
                using (TcpClient client = server.AcceptTcpClient())
                using (NetworkStream stream = client.GetStream())
                {
                    stream.ReadTimeout = 10000;
                    Reply(stream, ReadRequest(stream, 1), new byte[] { 0 });
                    Reply(stream, ReadRequest(stream, 6), new byte[] { 2, 3, 1, 0, 5, 1, 0 });
                    Request begin = ReadRequest(stream, 2);
                    if (!rejectBegin.Wait(10000)) throw new Exception("The UI did not reach the pending BEGIN.");
                    ReplyError(stream, begin, 4);
                    stream.ReadTimeout = 1500;
                    try { extraRequest = stream.ReadByte() >= 0; }
                    catch (IOException) { }
                }
            }
            catch (Exception e) { failure = e.Message; }
        });
        peer.IsBackground = true; peer.Start();
        try
        {
            TextBoxBase log = Find<TextBoxBase>(form, "UpgradeOperationLog");
            int logStart = log.TextLength;
            StartTestUpgrade(form, candidate, port);
            WaitFor(delegate { return Find<Label>(form, "UpgradeStatus").Text.Contains("等待设备受理升级"); },
                "The upgrade status must show that BEGIN is pending.");
            AssertCompletedStages(form, 2, showCurrent: false);
            rejectBegin.Set();
            WaitFor(delegate { return Find<Label>(form, "UpgradeStatus").Text.Contains("拔枪"); },
                "A final BEGIN admission rejection must be shown.");
            AssertCompletedStages(form, 2, showCurrent: false);
            string upgradeLog = log.Text.Substring(logStart);
            if (!upgradeLog.Contains("TCP 已连接") || upgradeLog.Contains("设备已受理升级"))
                throw new Exception("The upgrade log must distinguish a TCP connection from a rejected BEGIN.");
            if (!peer.Join(3000) || failure != null || extraRequest)
                throw new Exception("Data was sent after the device rejected BEGIN: " + failure);
        }
        finally { rejectBegin.Set(); server.Stop(); }
    }

    private static void CheckCancelVersionConfirmation(MainForm form, string source, string work)
    {
        string candidate = Path.Combine(work, "cancel-version-confirmation.bin");
        File.Copy(source, candidate);
        TcpListener server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        bool unexpectedBegin = false, connectionClosed = false;
        string failure = null;
        Thread peer = new Thread(delegate()
        {
            try
            {
                using (TcpClient client = server.AcceptTcpClient())
                using (NetworkStream stream = client.GetStream())
                {
                    stream.ReadTimeout = 10000;
                    Reply(stream, ReadRequest(stream, 1), new byte[] { 0 });
                    Reply(stream, ReadRequest(stream, 6), MatchingVersions());
                    stream.ReadTimeout = 3000;
                    try
                    {
                        int next = stream.ReadByte();
                        unexpectedBegin = next >= 0;
                        connectionClosed = next == -1;
                    }
                    catch (IOException e)
                    {
                        SocketException reset = e.InnerException as SocketException;
                        if (reset == null || (reset.SocketErrorCode != SocketError.ConnectionReset &&
                            reset.SocketErrorCode != SocketError.ConnectionAborted)) throw;
                        connectionClosed = true;
                    }
                }
            }
            catch (Exception e) { failure = e.Message; }
        });
        peer.IsBackground = true; peer.Start();
        try
        {
            RichTextBox log = Find<RichTextBox>(form, "ResultDetails");
            int previous = log.TextLength;
            Interlocked.Exchange(ref rejectNextVersionConfirmation, 1);
            StartTestUpgrade(form, candidate, port);
            WaitFor(delegate { return Find<Label>(form, "UpgradeStatus").Text.Contains("已取消本地升级"); },
                "Declining the before-version confirmation must cancel the upgrade.");
            string result = log.Text.Substring(previous);
            if (!result.Contains("已取消本地升级") ||
                !System.Text.RegularExpressions.Regex.IsMatch(result, @"\[\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\]"))
                throw new Exception("Cancellation must be recorded with a timestamp.");
            if (!peer.Join(4000) || failure != null || unexpectedBegin || !connectionClosed)
                throw new Exception("Declining before-versions must close the connection and prevent BEGIN: " + failure);
        }
        finally { Interlocked.Exchange(ref rejectNextVersionConfirmation, 0); server.Stop(); }
    }

    private static void SetWaitSeconds(MainForm form, int seconds, bool checkDefaults)
    {
        Button button = Find<Button>(form, "UpgradeTimeoutSettings");
        bool seen = false;
        Exception failure = null;
        using (System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer())
        {
            timer.Interval = 20;
            timer.Tick += delegate
            {
                foreach (Form dialog in Application.OpenForms)
                {
                    if (dialog.Name != "UpgradeTimeoutDialog") continue;
                    timer.Stop();
                    try
                    {
                        if (checkDefaults && (Find<TextBox>(dialog, "UpgradeConnectSeconds").Text != "5" ||
                            Find<TextBox>(dialog, "UpgradeBlockSeconds").Text != "10" ||
                            Find<TextBox>(dialog, "UpgradeOperationSeconds").Text != "120" ||
                            Find<TextBox>(dialog, "UpgradeWaitSeconds").Text != "600"))
                            throw new Exception("Unexpected default upgrade timeouts.");
                        Button save = Find<Button>(dialog, "UpgradeTimeoutSave");
                        Button cancel = (Button)dialog.CancelButton;
                        if (Math.Abs(save.Font.SizeInPoints - 9F) > 0.01F || !save.Font.Bold ||
                            Math.Abs(cancel.Font.SizeInPoints - 9F) > 0.01F || cancel.Font.Bold)
                            throw new Exception("Timeout buttons must follow the primary and secondary button typography.");
                        Find<TextBox>(dialog, "UpgradeWaitSeconds").Text = seconds.ToString();
                        seen = true;
                        Find<Button>(dialog, "UpgradeTimeoutSave").PerformClick();
                    }
                    catch (Exception e) { failure = e; dialog.Close(); }
                    break;
                }
            };
            timer.Start();
            button.PerformClick();
            timer.Stop();
        }
        if (failure != null) throw failure;
        if (!seen) throw new Exception("Timeout settings were not displayed.");
    }

    private static void CheckTimeoutSettings(MainForm form) { SetWaitSeconds(form, 6, true); }

    private static void ReceiveBundle(NetworkStream stream, byte[] expected, byte[] task)
    {
        ReceiveBundle(stream, expected, task, task);
    }

    private static void ReceiveBundle(NetworkStream stream, byte[] expected, byte[] task, byte[] endReply)
    {
        ReceiveBundle(stream, expected, task, endReply, new byte[] { 2, 3, 1, 0, 5, 1, 0 });
    }

    private static void ReceiveBundle(NetworkStream stream, byte[] expected, byte[] task, byte[] endReply, byte[] before)
    {
        Reply(stream, ReadRequest(stream, 1), new byte[] { 0 });
        Reply(stream, ReadRequest(stream, 6), before);
        Request begin = ReadRequest(stream, 2);
        if (ReadNetworkInt(begin.Payload, 0) != expected.Length) throw new Exception("Wrong begin length.");
        Reply(stream, begin, task);
        int offset = 0;
        while (offset < expected.Length)
        {
            Request data = ReadRequest(stream, 3);
            if (data.Payload.Length < 21 || ReadNetworkInt(data.Payload, 16) != offset)
                throw new Exception("Invalid data offset.");
            int length = data.Payload.Length - 20;
            for (int i = 0; i < length; i++)
                if (data.Payload[20 + i] != expected[offset + i]) throw new Exception("Invalid package bytes.");
            offset += length;
            byte[] ack = new byte[20];
            Buffer.BlockCopy(task, 0, ack, 0, 16);
            Buffer.BlockCopy(NetworkInt(offset), 0, ack, 16, 4);
            Reply(stream, data, ack);
        }
        Request end = ReadRequest(stream, 4);
        if (endReply != null) Reply(stream, end, endReply);
    }

    private static void CheckLostEndUnconfirmed(MainForm form, string source, string work, int recoveryState)
    {
        string candidate = Path.Combine(work, "lost-unconfirmed-" + recoveryState + ".bin");
        File.Copy(source, candidate);
        byte[] expected = File.ReadAllBytes(candidate);
        byte[] task = new byte[] { 80, 81, 82, 83, 84, 85, 86, 87, 88, 89, 90, 91, 92, 93, 94, 95 };
        TcpListener server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        string failure = null;
        bool confirmed = false, extraQuery = false;
        Thread peer = new Thread(delegate()
        {
            try
            {
                using (TcpClient client = server.AcceptTcpClient())
                using (NetworkStream stream = client.GetStream())
                {
                    stream.ReadTimeout = 10000;
                    ReceiveBundle(stream, expected, task, null, MatchingVersions());
                }
                using (TcpClient client = server.AcceptTcpClient())
                using (NetworkStream stream = client.GetStream())
                {
                    stream.ReadTimeout = 10000;
                    Request query = ReadRequest(stream, 5);
                    if (recoveryState == 11) ReplyError(stream, query, 11);
                    else Reply(stream, query, new byte[] { (byte)recoveryState });
                    stream.ReadTimeout = 1500;
                    try { extraQuery = stream.ReadByte() >= 0; }
                    catch (IOException) { }
                }
            }
            catch (Exception e) { failure = e.Message; }
        });
        peer.IsBackground = true;
        peer.Start();
        Thread confirm = InitialConfirmation(delegate(IntPtr dialog) { confirmed = true; });
        try
        {
            Drop(Find<TextBox>(form, "UpgradePackagePath"), candidate);
            Find<TextBox>(form, "LocalDeviceIp").Text = "127.0.0.1";
            Find<TextBox>(form, "LocalDevicePort").Text = port.ToString();
            confirm.Start();
            Find<Button>(form, "StartUpgradeButton").PerformClick();
            string expectedStatus = recoveryState == 4 ? "设备报告本次任务失败" : "结束应答未确认";
            WaitFor(delegate { return Find<Label>(form, "UpgradeStatus").Text.Contains(expectedStatus); },
                "The recovered task state was not reported correctly.");
            string text = Find<Label>(form, "UpgradeStatus").Text;
            if (recoveryState == 4 && text.Contains("未确认"))
                throw new Exception("An explicit device failure must not be described as unconfirmed.");
            if (!peer.Join(3000)) throw new Exception("The unconfirmed-task simulator did not finish.");
            if (!confirmed || extraQuery || failure != null)
                throw new Exception("Unconfirmed or failed task was treated as a verified task: " + failure);
        }
        finally { server.Stop(); }
    }

    private static void CheckRecoveryQueryError(MainForm form, string source, string work)
    {
        string candidate = Path.Combine(work, "recovery-query-error.bin");
        File.Copy(source, candidate);
        byte[] expected = File.ReadAllBytes(candidate);
        byte[] task = new byte[] { 1, 3, 5, 7, 9, 11, 13, 15, 17, 19, 21, 23, 25, 27, 29, 31 };
        TcpListener server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        string failure = null;
        Thread peer = new Thread(delegate()
        {
            try
            {
                using (TcpClient client = server.AcceptTcpClient())
                using (NetworkStream stream = client.GetStream())
                {
                    stream.ReadTimeout = 10000;
                    ReceiveBundle(stream, expected, task, null, new byte[] { 2, 3, 1, 0, 5, 1, 0 });
                }
                using (TcpClient client = server.AcceptTcpClient())
                using (NetworkStream stream = client.GetStream())
                {
                    stream.ReadTimeout = 10000;
                    Reply(stream, ReadRequest(stream, 5), new byte[] { 1 });
                    ReplyError(stream, ReadRequest(stream, 6), 3);
                }
            }
            catch (Exception e) { failure = e.Message; }
        });
        peer.IsBackground = true;
        peer.Start();
        try
        {
            StartTestUpgrade(form, candidate, port);
            WaitFor(delegate { return Find<Label>(form, "UpgradeStatus").Text.Contains("无法受理"); },
                "The version-query error was not displayed.");
            if (Find<Label>(form, "UpgradeStatus").Text.Contains("结束应答未确认"))
                throw new Exception("A later query error must not erase the already confirmed task state.");
            if (!peer.Join(3000) || failure != null) throw new Exception("Recovery-query simulator failed: " + failure);
        }
        finally { server.Stop(); }
    }

    private static void CheckLostEndContinueAfterLookupFailure(MainForm form, string source, string work, bool checkLayout = false)
    {
        string candidate = Path.Combine(work, "lost-end-lookup-unavailable.bin");
        File.Copy(source, candidate);
        byte[] expected = File.ReadAllBytes(candidate);
        byte[] task = new byte[] { 96, 97, 98, 99, 100, 101, 102, 103, 104, 105, 106, 107, 108, 109, 110, 111 };
        TcpListener server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        string failure = null;
        int manualResume = 0;
        Thread peer = new Thread(delegate()
        {
            try
            {
                using (TcpClient client = server.AcceptTcpClient())
                using (NetworkStream stream = client.GetStream())
                {
                    stream.ReadTimeout = 10000;
                    ReceiveBundle(stream, expected, task, null);
                }
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    using (TcpClient client = server.AcceptTcpClient())
                    using (NetworkStream stream = client.GetStream())
                    {
                        stream.ReadTimeout = 10000;
                        Request query = ReadRequest(stream, 5);
                        if (query.Payload.Length != task.Length) throw new Exception("Missing original task ID.");
                        for (int i = 0; i < task.Length; i++)
                            if (query.Payload[i] != task[i]) throw new Exception("A different task ID was queried.");
                        if (attempt == 0) continue; // Disconnect without answering the first lookup.
                        if (Interlocked.CompareExchange(ref manualResume, 0, 0) == 0)
                            throw new Exception("The second lookup was not triggered manually.");
                        Reply(stream, query, new byte[] { 3 });
                        Reply(stream, ReadRequest(stream, 6), MatchingVersions());
                        if (stream.ReadByte() >= 0)
                            throw new Exception("Unexpected traffic after the read-only re-query.");
                    }
                }
            }
            catch (Exception e) { failure = e.Message; }
        });
        peer.IsBackground = true;
        peer.Start();
        try
        {
            StartTestUpgrade(form, candidate, port);
            Label status = Find<Label>(form, "UpgradeStatus");
            Button resume = Find<Button>(form, "ContinueUpgradeButton");
            WaitFor(delegate { return status.Text.Contains("结束应答未确认"); },
                "A failed first lookup must leave the END result unconfirmed.");
            if (!resume.Visible || !resume.Enabled || status.Text.Contains("版本核对通过"))
                throw new Exception("The unresolved END must offer manual continuation without claiming success.");
            if (server.Pending()) throw new Exception("Lookup must not resume before user confirmation.");
            if (checkLayout) CheckSelectedPackageLogLayout(form, work, true);
            Interlocked.Exchange(ref manualResume, 1);
            resume.PerformClick();
            Button readVersions = Find<Button>(form, "ReadFirmwareVersionsButton");
            if (readVersions.Enabled) throw new Exception("Continuing to wait must disable version reading.");
            WaitFor(delegate { return status.Text.Contains("任务已结束") && status.Text.Contains("版本核对通过"); },
                "Manual continuation must finish observing the original task.");
            if (!readVersions.Enabled) throw new Exception("Finishing a continued wait must re-enable version reading.");
            if (!peer.Join(3000) || failure != null)
                throw new Exception("Read-only lost-END continuation failed: " + failure);
        }
        finally { server.Stop(); }
    }

    private static void CheckDeviceTaskFailure(MainForm form, string source, string work)
    {
        string candidate = Path.Combine(work, "task-failure.bin");
        File.Copy(source, candidate);
        byte[] expected = File.ReadAllBytes(candidate);
        byte[] task = new byte[] { 64, 65, 66, 67, 68, 69, 70, 71, 72, 73, 74, 75, 76, 77, 78, 79 };
        TcpListener server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        string failure = null;
        bool confirmed = false, extraQuery = false;
        Thread peer = new Thread(delegate()
        {
            try
            {
                using (TcpClient client = server.AcceptTcpClient())
                using (NetworkStream stream = client.GetStream())
                {
                    stream.ReadTimeout = 10000;
                    ReceiveBundle(stream, expected, task, task, MatchingVersions());
                    Reply(stream, ReadRequest(stream, 5), new byte[] { 4 });
                    stream.ReadTimeout = 1500;
                    try { extraQuery = stream.ReadByte() >= 0; }
                    catch (IOException) { }
                }
            }
            catch (Exception e) { failure = e.Message; }
        });
        peer.IsBackground = true;
        peer.Start();
        Thread confirm = InitialConfirmation(delegate(IntPtr dialog) { confirmed = true; });
        try
        {
            Drop(Find<TextBox>(form, "UpgradePackagePath"), candidate);
            Find<TextBox>(form, "LocalDeviceIp").Text = "127.0.0.1";
            Find<TextBox>(form, "LocalDevicePort").Text = port.ToString();
            RichTextBox log = Find<RichTextBox>(form, "ResultDetails");
            int before = log.TextLength;
            confirm.Start();
            Find<Button>(form, "StartUpgradeButton").PerformClick();
            WaitFor(delegate { return Find<Label>(form, "UpgradeStatus").Text.Contains("设备报告本次任务失败"); },
                "A device-reported failure must stop automatic waiting.");
            AssertCompletedStages(form, 4, 100, showCurrent: false);
            AssertStartLabel(form, false);
            if (!peer.Join(3000)) throw new Exception("The failure simulator did not finish.");
            if (!confirmed || extraQuery || failure != null || log.Text.Substring(before).Contains("版本核对通过"))
                throw new Exception("An old matching version concealed a device-reported failure: " + failure);
        }
        finally { server.Stop(); }
    }

    private static void StartTestUpgrade(MainForm form, string candidate, int port)
    {
        Drop(Find<TextBox>(form, "UpgradePackagePath"), candidate);
        Find<TextBox>(form, "LocalDeviceIp").Text = "127.0.0.1";
        Find<TextBox>(form, "LocalDevicePort").Text = port.ToString();
        Thread confirm = InitialConfirmation(null);
        confirm.Start();
        Find<Button>(form, "StartUpgradeButton").PerformClick();
    }

    private static void CheckLostBeginResponse(MainForm form, string source, string work)
    {
        string candidate = Path.Combine(work, "lost-begin.bin");
        File.Copy(source, candidate);
        TcpListener server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        string failure = null;
        bool extraConnection = false;
        Thread peer = new Thread(delegate()
        {
            try
            {
                using (TcpClient client = server.AcceptTcpClient())
                using (NetworkStream stream = client.GetStream())
                {
                    stream.ReadTimeout = 10000;
                    Reply(stream, ReadRequest(stream, 1), new byte[] { 0 });
                    Reply(stream, ReadRequest(stream, 6), new byte[] { 2, 3, 1, 0, 5, 1, 0 });
                    ReadRequest(stream, 2); // No task ID is returned to the client.
                }
                DateTime until = DateTime.UtcNow.AddSeconds(2);
                while (!server.Pending() && DateTime.UtcNow < until) Thread.Sleep(10);
                extraConnection = server.Pending();
            }
            catch (Exception e) { failure = e.Message; }
        });
        peer.IsBackground = true;
        peer.Start();
        try
        {
            StartTestUpgrade(form, candidate, port);
            WaitFor(delegate { return Find<Label>(form, "UpgradeStatus").Text.Contains("开始应答未确认"); },
                "A lost begin response must be reported as unconfirmed.");
            if (!peer.Join(4000)) throw new Exception("The lost-begin simulator did not finish.");
            if (extraConnection || failure != null) throw new Exception("A lost begin response caused an automatic retry: " + failure);
        }
        finally { server.Stop(); }
    }

    private static void CheckWrongOffsetStops(MainForm form, string source, string work)
    {
        string candidate = Path.Combine(work, "wrong-offset.bin");
        File.Copy(source, candidate);
        byte[] task = new byte[] { 96, 97, 98, 99, 100, 101, 102, 103, 104, 105, 106, 107, 108, 109, 110, 111 };
        TcpListener server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        string failure = null;
        bool extraRequest = false;
        Thread peer = new Thread(delegate()
        {
            try
            {
                using (TcpClient client = server.AcceptTcpClient())
                using (NetworkStream stream = client.GetStream())
                {
                    stream.ReadTimeout = 10000;
                    Reply(stream, ReadRequest(stream, 1), new byte[] { 0 });
                    Reply(stream, ReadRequest(stream, 6), new byte[] { 2, 3, 1, 0, 5, 1, 0 });
                    Reply(stream, ReadRequest(stream, 2), task);
                    Request data = ReadRequest(stream, 3);
                    byte[] ack = new byte[20];
                    Buffer.BlockCopy(task, 0, ack, 0, 16); // The next offset is incorrectly zero.
                    Reply(stream, data, ack);
                    stream.ReadTimeout = 1500;
                    try { extraRequest = stream.ReadByte() >= 0; }
                    catch (IOException) { }
                }
            }
            catch (Exception e) { failure = e.Message; }
        });
        peer.IsBackground = true;
        peer.Start();
        try
        {
            StartTestUpgrade(form, candidate, port);
            WaitFor(delegate { return Find<Label>(form, "UpgradeStatus").Text.Contains("下一偏移"); },
                "An incorrect block acknowledgement must stop the transfer.");
            if (!peer.Join(3000)) throw new Exception("The wrong-offset simulator did not finish.");
            if (extraRequest || failure != null) throw new Exception("A bad acknowledgement allowed more data: " + failure);
        }
        finally { server.Stop(); }
    }

    private static void CheckCancelCloseDuringTransfer(MainForm form, string source, string work)
    {
        string candidate = Path.Combine(work, "close-during-transfer.bin");
        File.Copy(source, candidate);
        byte[] expected = File.ReadAllBytes(candidate);
        byte[] task = new byte[] { 128, 129, 130, 131, 132, 133, 134, 135, 136, 137, 138, 139, 140, 141, 142, 143 };
        TcpListener server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        string failure = null;
        bool firstBlock = false, rejectedClose = false;
        ManualResetEvent resume = new ManualResetEvent(false);
        Thread peer = new Thread(delegate()
        {
            try
            {
                using (TcpClient client = server.AcceptTcpClient())
                using (NetworkStream stream = client.GetStream())
                {
                    stream.ReadTimeout = 10000;
                    Reply(stream, ReadRequest(stream, 1), new byte[] { 0 });
                    Reply(stream, ReadRequest(stream, 6), new byte[] { 2, 3, 1, 0, 5, 1, 0 });
                    Reply(stream, ReadRequest(stream, 2), task);
                    int offset = 0;
                    while (offset < expected.Length)
                    {
                        Request data = ReadRequest(stream, 3);
                        if (ReadNetworkInt(data.Payload, 16) != offset) throw new Exception("Unexpected block offset.");
                        int length = data.Payload.Length - 20;
                        for (int i = 0; i < length; i++)
                            if (data.Payload[20 + i] != expected[offset + i]) throw new Exception("Unexpected package data.");
                        offset += length;
                        if (!firstBlock)
                        {
                            firstBlock = true;
                            if (!resume.WaitOne(10000)) throw new Exception("Close confirmation was not completed.");
                        }
                        byte[] ack = new byte[20];
                        Buffer.BlockCopy(task, 0, ack, 0, 16);
                        Buffer.BlockCopy(NetworkInt(offset), 0, ack, 16, 4);
                        Reply(stream, data, ack);
                    }
                    Reply(stream, ReadRequest(stream, 4), task);
                    Reply(stream, ReadRequest(stream, 5), new byte[] { 3 });
                    Reply(stream, ReadRequest(stream, 6), MatchingVersions());
                }
            }
            catch (Exception e) { failure = e.Message; }
        });
        peer.IsBackground = true;
        peer.Start();
        try
        {
            StartTestUpgrade(form, candidate, port);
            WaitFor(delegate { return firstBlock; }, "The simulated transfer did not begin.");
            Thread closeDialog = new Thread(delegate()
            {
                DateTime until = DateTime.UtcNow.AddSeconds(8);
                while (DateTime.UtcNow < until)
                {
                    IntPtr dialog = FindWindow(null, "本地升级进行中");
                    uint pid;
                    if (dialog != IntPtr.Zero && GetWindowThreadProcessId(dialog, out pid) != 0 &&
                        pid == (uint)System.Diagnostics.Process.GetCurrentProcess().Id)
                    {
                        IntPtr no = GetDlgItem(dialog, 7);
                        if (no != IntPtr.Zero) { rejectedClose = true; SendMessage(no, 0x00F5, IntPtr.Zero, IntPtr.Zero); return; }
                    }
                    Thread.Sleep(20);
                }
            });
            closeDialog.IsBackground = true;
            closeDialog.Start();
            RichTextBox result = Find<RichTextBox>(form, "ResultDetails");
            int previousLength = result.TextLength;
            form.Close(); Application.DoEvents();
            if (!rejectedClose || form.IsDisposed) throw new Exception("Canceling close did not preserve the window.");
            string closeResult = result.Text.Substring(previousLength);
            if (!closeResult.Contains("取消关闭") ||
                !System.Text.RegularExpressions.Regex.IsMatch(closeResult, @"\[\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\]"))
                throw new Exception("Canceling window close must add a timestamped result.");
            resume.Set();
            WaitFor(delegate
            {
                string state = Find<Label>(form, "UpgradeStatus").Text;
                return state.Contains("任务已结束") && state.Contains("版本核对通过");
            }, "The transfer did not continue after canceling close.");
            if (!peer.Join(3000) || failure != null) throw new Exception("Close-cancel transfer failed: " + failure);
        }
        finally { resume.Set(); server.Stop(); resume.Dispose(); }
    }

    private static void CheckConfirmCloseDuringTransfer(string source, string work)
    {
        string candidate = Path.Combine(work, "confirm-close.bin");
        File.Copy(source, candidate);
        byte[] task = new byte[] { 160, 161, 162, 163, 164, 165, 166, 167, 168, 169, 170, 171, 172, 173, 174, 175 };
        TcpListener server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        bool firstBlock = false, socketClosed = false, confirmed = false;
        string failure = null;
        Thread peer = new Thread(delegate()
        {
            try
            {
                using (TcpClient client = server.AcceptTcpClient())
                using (NetworkStream stream = client.GetStream())
                {
                    stream.ReadTimeout = 5000;
                    Reply(stream, ReadRequest(stream, 1), new byte[] { 0 });
                    Reply(stream, ReadRequest(stream, 6), new byte[] { 2, 3, 1, 0, 5, 1, 0 });
                    Reply(stream, ReadRequest(stream, 2), task);
                    ReadRequest(stream, 3);
                    firstBlock = true;
                    try { socketClosed = stream.ReadByte() == -1; }
                    catch (IOException e)
                    {
                        SocketException reset = e.InnerException as SocketException;
                        if (reset == null || (reset.SocketErrorCode != SocketError.ConnectionReset &&
                            reset.SocketErrorCode != SocketError.ConnectionAborted)) throw;
                        socketClosed = true;
                    }
                }
            }
            catch (Exception e) { failure = e.Message; }
        });
        peer.IsBackground = true; peer.Start();
        try
        {
            using (MainForm form = new MainForm())
            {
                form.Show(); Application.DoEvents();
                Find<Button>(form, "UpgradePageTab").PerformClick(); Application.DoEvents();
                StartTestUpgrade(form, candidate, port);
                WaitFor(delegate { return firstBlock; }, "The transfer did not reach the first block.");
                Thread closeDialog = new Thread(delegate()
                {
                    DateTime until = DateTime.UtcNow.AddSeconds(8);
                    while (DateTime.UtcNow < until)
                    {
                        IntPtr dialog = FindWindow(null, "本地升级进行中");
                        uint pid;
                        if (dialog != IntPtr.Zero && GetWindowThreadProcessId(dialog, out pid) != 0 &&
                            pid == (uint)System.Diagnostics.Process.GetCurrentProcess().Id)
                        {
                            IntPtr yes = GetDlgItem(dialog, 6);
                            if (yes != IntPtr.Zero) { confirmed = true; SendMessage(yes, 0x00F5, IntPtr.Zero, IntPtr.Zero); return; }
                        }
                        Thread.Sleep(20);
                    }
                });
                closeDialog.IsBackground = true; closeDialog.Start();
                form.Close(); Application.DoEvents();
                if (!confirmed || !form.IsDisposed) throw new Exception("Confirming close did not close the window.");
            }
            if (!peer.Join(7000) || !socketClosed || failure != null)
                throw new Exception("Confirming close must close the active client connection: " + failure);
        }
        finally { server.Stop(); }
    }


    private static void CheckInvalidEndFails(MainForm form, string source, string work)
    {
        string candidate = Path.Combine(work, "invalid-end.bin");
        File.Copy(source, candidate);
        byte[] expected = File.ReadAllBytes(candidate);
        byte[] task = new byte[] { 48, 49, 50, 51, 52, 53, 54, 55, 56, 57, 58, 59, 60, 61, 62, 63 };
        byte[] wrong = (byte[])task.Clone(); wrong[0] ^= 1;
        TcpListener server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        string failure = null;
        bool confirmed = false, queried = false;
        Thread peer = new Thread(delegate()
        {
            try
            {
                using (TcpClient client = server.AcceptTcpClient())
                using (NetworkStream stream = client.GetStream())
                {
                    stream.ReadTimeout = 10000;
                    ReceiveBundle(stream, expected, task, wrong);
                }
                DateTime until = DateTime.UtcNow.AddSeconds(3);
                while (!server.Pending() && DateTime.UtcNow < until) Thread.Sleep(10);
                if (server.Pending())
                {
                    queried = true;
                    using (TcpClient client = server.AcceptTcpClient())
                    using (NetworkStream stream = client.GetStream())
                    {
                        stream.ReadTimeout = 5000;
                        Reply(stream, ReadRequest(stream, 5), new byte[] { 3 });
                        Reply(stream, ReadRequest(stream, 6), MatchingVersions());
                    }
                }
            }
            catch (Exception e) { failure = e.Message; }
        });
        peer.IsBackground = true;
        peer.Start();
        Thread confirm = InitialConfirmation(delegate(IntPtr dialog) { confirmed = true; });
        try
        {
            Drop(Find<TextBox>(form, "UpgradePackagePath"), candidate);
            Find<TextBox>(form, "LocalDeviceIp").Text = "127.0.0.1";
            Find<TextBox>(form, "LocalDevicePort").Text = port.ToString();
            confirm.Start();
            Find<Button>(form, "StartUpgradeButton").PerformClick();
            WaitFor(delegate { return Find<Label>(form, "UpgradeStatus").Text.Contains("任务标识"); },
                "An end response with the wrong task ID must stop as a protocol error.");
            if (!peer.Join(5000)) throw new Exception("The invalid-end simulator did not finish.");
            if (!confirmed || queried || failure != null)
                throw new Exception("An invalid end response was incorrectly recovered as success: " + failure);
        }
        finally { server.Stop(); }
    }

    private static void CheckTimeoutAndNextPackage(MainForm form, string source, string work, bool samePath)
    {
        string candidate = Path.Combine(work, samePath ? "same-path-A.bin" : "package-A.bin");
        File.Copy(source, candidate);
        byte[] expected = File.ReadAllBytes(candidate);
        byte[] task = new byte[] { 32, 33, 34, 35, 36, 37, 38, 39, 40, 41, 42, 43, 44, 45, 46, 47 };
        TcpListener server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        string failure = null;
        bool confirmed = false, resumedQuery = false;
        Thread peer = new Thread(delegate()
        {
            try
            {
                using (TcpClient client = server.AcceptTcpClient())
                using (NetworkStream stream = client.GetStream())
                {
                    stream.ReadTimeout = 10000;
                    ReceiveBundle(stream, expected, task);
                    Reply(stream, ReadRequest(stream, 5), new byte[] { 1 });
                    Reply(stream, ReadRequest(stream, 6), new byte[] { 2, 3, 1, 0, 5, 1, 0 });
                }
                using (TcpClient client = server.AcceptTcpClient())
                using (NetworkStream stream = client.GetStream())
                {
                    stream.ReadTimeout = 10000;
                    Request query = ReadRequest(stream, 5);
                    if (query.Payload.Length != 16) throw new Exception("Continue did not query the original task.");
                    for (int i = 0; i < task.Length; i++)
                        if (query.Payload[i] != task[i]) throw new Exception("Continue queried another task.");
                    resumedQuery = true;
                    Reply(stream, query, new byte[] { 3 });
                    Reply(stream, ReadRequest(stream, 6), MatchingVersions());
                }
            }
            catch (Exception e) { failure = e.Message; }
        });
        peer.IsBackground = true;
        peer.Start();
        Thread confirm = InitialConfirmation(delegate(IntPtr dialog) { confirmed = true; });
        try
        {
            Drop(Find<TextBox>(form, "UpgradePackagePath"), candidate);
            Find<TextBox>(form, "LocalDeviceIp").Text = "127.0.0.1";
            Find<TextBox>(form, "LocalDevicePort").Text = port.ToString();
            confirm.Start();
            Find<Button>(form, "StartUpgradeButton").PerformClick();
            WaitFor(delegate { return Find<Label>(form, "UpgradeStatus").Text.Contains("设备等待安装"); },
                "Task A did not enter the simulated waiting state.");

            Find<Button>(form, "PackPageTab").PerformClick(); Application.DoEvents();
            string firmwareB = Path.Combine(work, samePath ? "same-M4_V2.bin" : "M4_V2.bin");
            File.WriteAllBytes(firmwareB, TestSupport.WithM4Header(new byte[] { 7, 8, 9, 10 }));
            Drop(Find<TextBox>(form, "Path_M4"), firmwareB);
            Find<TextBox>(form, "Name_M4").Text = "M4_V2";
            Find<TextBox>(form, "Version_M4").Text = "V2";
            string packageB = samePath ? candidate : Path.Combine(work, "package-B.bin");
            Find<TextBox>(form, "OutputPath").Text = packageB;
            if (samePath)
            {
                Thread replace = new Thread(delegate()
                {
                    DateTime until = DateTime.UtcNow.AddSeconds(10);
                    while (DateTime.UtcNow < until)
                    {
                        IntPtr dialog = FindWindow(null, "确认替换");
                        uint pid;
                        if (dialog != IntPtr.Zero && GetWindowThreadProcessId(dialog, out pid) != 0 &&
                            pid == (uint)System.Diagnostics.Process.GetCurrentProcess().Id)
                        {
                            IntPtr yes = GetDlgItem(dialog, 6);
                            if (yes != IntPtr.Zero) { SendMessage(yes, 0x00F5, IntPtr.Zero, IntPtr.Zero); return; }
                        }
                        Thread.Sleep(20);
                    }
                });
                replace.IsBackground = true; replace.Start();
            }
            Find<Button>(form, "BuildButton").PerformClick(); Application.DoEvents();
            if (!File.Exists(packageB)) throw new Exception("The second package was not generated.");
            if (Find<TextBox>(form, "UpgradePackagePath").Text != candidate)
                throw new Exception("Generating B replaced the active A task.");
            Find<Button>(form, "UpgradePageTab").PerformClick(); Application.DoEvents();
            WaitFor(delegate
            {
                return Find<Label>(form, "UpgradeStatus").Text.Contains("等待超时") &&
                    Find<TextBox>(form, "UpgradePackagePath").Text == packageB;
            }, "Timeout must associate B while retaining A.");
            TextBox log = Find<TextBox>(form, "UpgradeOperationLog");
            WaitFor(delegate { return log.Text.Contains("目标版本：M4 V2") && Find<Button>(form, "StartUpgradeButton").Enabled; },
                "The next generated package must be revalidated before it is selectable.");
            Button resume = Find<Button>(form, "ContinueUpgradeButton");
            if (!resume.Enabled || !Find<Label>(form, "UpgradeLastTask").Text.Contains(Path.GetFileName(candidate)))
                throw new Exception("The timed-out A task must remain identifiable and resumable.");
            if (samePath && !Find<Label>(form, "UpgradeLastTask").Text.Contains("路径已用于新包"))
                throw new Exception("A and B at the same path must be identified as separate tasks.");
            Find<TextBox>(form, "LocalDeviceIp").Text = "127.0.0.2";
            Find<TextBox>(form, "LocalDevicePort").Text = "65000";
            string oldEndpoint = new IPEndPoint(IPAddress.Loopback, port).ToString();
            if (!Find<Label>(form, "UpgradeLastTask").Text.Contains(oldEndpoint))
                throw new Exception("The continuation label must expose A's device, not only the next device fields.");
            resume.PerformClick();
            if (!Find<Label>(form, "UpgradeStatus").Text.Contains(oldEndpoint))
                throw new Exception("Starting continuation must identify A's original device.");
            WaitFor(delegate
            {
                string state = Find<Label>(form, "UpgradeStatus").Text;
                return state.Contains("任务已结束") && state.Contains("版本核对通过");
            }, "Continuing A must query its original device.");
            if (Find<TextBox>(form, "UpgradePackagePath").Text != packageB || !Find<Button>(form, "StartUpgradeButton").Enabled)
                throw new Exception("Continuing A changed the selected B package.");
            if (!peer.Join(3000)) throw new Exception("The continue-waiting simulator did not finish.");
            if (!confirmed || !resumedQuery || failure != null) throw new Exception("Continue waiting failed: " + failure);
        }
        finally { server.Stop(); }
    }

    private static void CheckRebootWithUnknownTask(MainForm form, string source, string work)
    {
        string candidate = Path.Combine(work, "reboot-unknown.bin");
        File.Copy(source, candidate);
        byte[] expected = File.ReadAllBytes(candidate);
        byte[] task = new byte[] { 112, 113, 114, 115, 116, 117, 118, 119, 120, 121, 122, 123, 124, 125, 126, 127 };
        TcpListener server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        string failure = null;
        bool queried = false, continued = false;
        Thread peer = new Thread(delegate()
        {
            try
            {
                using (TcpClient client = server.AcceptTcpClient())
                using (NetworkStream stream = client.GetStream())
                {
                    stream.ReadTimeout = 10000;
                    ReceiveBundle(stream, expected, task);
                    // The accepted response was sent; the simulated device then reboots.
                }
                using (TcpClient client = server.AcceptTcpClient())
                using (NetworkStream stream = client.GetStream())
                {
                    stream.ReadTimeout = 10000;
                    Request query = ReadRequest(stream, 5);
                    if (query.Payload.Length != task.Length) throw new Exception("Wrong reboot task ID length.");
                    for (int i = 0; i < task.Length; i++)
                        if (query.Payload[i] != task[i]) throw new Exception("Reboot query used another task ID.");
                    queried = true;
                    ReplyError(stream, query, 11);
                    Reply(stream, ReadRequest(stream, 6), MatchingVersions());
                }
                using (TcpClient client = server.AcceptTcpClient())
                using (NetworkStream stream = client.GetStream())
                {
                    stream.ReadTimeout = 10000;
                    Request query = ReadRequest(stream, 5);
                    if (query.Payload.Length != task.Length) throw new Exception("Wrong continued task ID length.");
                    for (int i = 0; i < task.Length; i++)
                        if (query.Payload[i] != task[i]) throw new Exception("Continue queried another task ID.");
                    continued = true;
                    Reply(stream, query, new byte[] { 3 });
                    Reply(stream, ReadRequest(stream, 6), MatchingVersions());
                }
            }
            catch (Exception e) { failure = e.Message; }
        });
        peer.IsBackground = true;
        peer.Start();
        try
        {
            StartTestUpgrade(form, candidate, port);
            WaitFor(delegate
            {
                string state = Find<Label>(form, "UpgradeStatus").Text;
                return state.Contains("任务状态未知") && state.Contains("当前版本与目标一致") &&
                    state.Contains("本次任务结果未确认") && Find<Button>(form, "StartUpgradeButton").Enabled;
            }, "An unknown task with matching versions must end observation without claiming task success.");
            AssertCompletedStages(form, 4, 100, showCurrent: false);
            Button continueButton = Find<Button>(form, "ContinueUpgradeButton");
            if (!continueButton.Visible || !continueButton.Enabled)
                throw new Exception("An unconfirmed task must remain available for manual re-query.");
            continueButton.PerformClick();
            WaitFor(delegate
            {
                string state = Find<Label>(form, "UpgradeStatus").Text;
                return state.Contains("任务已结束") && state.Contains("版本核对通过");
            }, "Manual continued observation must query the original task.");
            if (!peer.Join(3000)) throw new Exception("The reboot simulator did not finish.");
            if (!queried || !continued || failure != null) throw new Exception("Reboot query failed: " + failure);
        }
        finally { server.Stop(); }
    }

    private static void CheckRejectedNewTaskKeepsPrior(MainForm form, string source, string work)
    {
        string first = Path.Combine(work, "prior-task-A.bin");
        string second = Path.Combine(work, "rejected-task-B.bin");
        File.Copy(source, first); File.Copy(source, second);
        byte[] expected = File.ReadAllBytes(first);
        byte[] task = new byte[] { 192, 193, 194, 195, 196, 197, 198, 199, 200, 201, 202, 203, 204, 205, 206, 207 };
        TcpListener server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        string failure = null;
        bool resumedPrior = false;
        Thread peer = new Thread(delegate()
        {
            try
            {
                using (TcpClient client = server.AcceptTcpClient())
                using (NetworkStream stream = client.GetStream())
                {
                    stream.ReadTimeout = 10000;
                    ReceiveBundle(stream, expected, task);
                    Reply(stream, ReadRequest(stream, 5), new byte[] { 1 });
                    Reply(stream, ReadRequest(stream, 6), new byte[] { 2, 3, 1, 0, 5, 1, 0 });
                }
                using (TcpClient client = server.AcceptTcpClient())
                using (NetworkStream stream = client.GetStream())
                {
                    stream.ReadTimeout = 10000;
                    Reply(stream, ReadRequest(stream, 1), new byte[] { 0 });
                    Reply(stream, ReadRequest(stream, 6), MatchingVersions());
                    ReplyError(stream, ReadRequest(stream, 2), 4);
                }
                using (TcpClient client = server.AcceptTcpClient())
                using (NetworkStream stream = client.GetStream())
                {
                    stream.ReadTimeout = 10000;
                    Request query = ReadRequest(stream, 5);
                    if (query.Payload.Length != task.Length) throw new Exception("Wrong retained task ID length.");
                    for (int i = 0; i < task.Length; i++)
                        if (query.Payload[i] != task[i]) throw new Exception("A different task was resumed.");
                    resumedPrior = true;
                    Reply(stream, query, new byte[] { 3 });
                    Reply(stream, ReadRequest(stream, 6), MatchingVersions());
                }
            }
            catch (Exception e) { failure = e.Message; }
        });
        peer.IsBackground = true; peer.Start();
        try
        {
            StartTestUpgrade(form, first, port);
            WaitFor(delegate { return Find<Label>(form, "UpgradeStatus").Text.Contains("等待超时"); },
                "The first task did not time out while waiting.");
            AssertCompletedStages(form, 4, 100, showCurrent: false);
            AssertStartLabel(form, false);
            if (!Find<Button>(form, "ContinueUpgradeButton").Enabled)
                throw new Exception("The first task must be resumable after timeout.");
            StartTestUpgrade(form, second, port);
            WaitFor(delegate { return Find<Label>(form, "UpgradeStatus").Text.Contains("拔枪"); },
                "The new task's BEGIN rejection was not reported.");
            AssertCompletedStages(form, 2, showCurrent: false);
            Button resume = Find<Button>(form, "ContinueUpgradeButton");
            if (!resume.Visible || !resume.Enabled || !Find<Label>(form, "UpgradeLastTask").Text.Contains("prior-task-A.bin"))
                throw new Exception("A rejected new task must preserve the prior task's continue entry.");
            resume.PerformClick();
            AssertCompletedStages(form, 4, 100);
            AssertStartLabel(form, true);
            WaitFor(delegate { return Find<Label>(form, "UpgradeStatus").Text.Contains("版本核对通过"); },
                "The prior task could not be observed after rejecting the new task.");
            AssertCompletedStages(form, 6, 100);
            AssertStartLabel(form, false);
            if (!peer.Join(3000) || !resumedPrior || failure != null)
                throw new Exception("The prior task was not resumed: " + failure);
        }
        finally { server.Stop(); }
    }

    private static void CheckWaitDeadline(MainForm form, string source, string work)
    {
        string candidate = Path.Combine(work, "wait-deadline.bin");
        File.Copy(source, candidate);
        byte[] expected = File.ReadAllBytes(candidate);
        byte[] task = new byte[] { 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19 };
        TcpListener server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        string failure = null;
        bool querySeen = false;
        Thread peer = new Thread(delegate()
        {
            try
            {
                using (TcpClient client = server.AcceptTcpClient())
                using (NetworkStream stream = client.GetStream())
                {
                    stream.ReadTimeout = 10000;
                    ReceiveBundle(stream, expected, task);
                    ReadRequest(stream, 5);
                    querySeen = true;
                    Thread.Sleep(3500); // Keep the connection open without a response.
                }
            }
            catch (Exception e) { failure = e.Message; }
        });
        peer.IsBackground = true;
        peer.Start();
        try
        {
            StartTestUpgrade(form, candidate, port);
            WaitFor(delegate { return querySeen; }, "The task query was not sent.");
            System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
            WaitFor(delegate { return Find<Label>(form, "UpgradeStatus").Text.Contains("等待超时"); },
                "The configured wait did not time out.");
            if (watch.ElapsedMilliseconds > 2500)
                throw new Exception("A silent query exceeded the configured one-second wait.");
            if (!peer.Join(5000) || failure != null) throw new Exception("Deadline simulator failed: " + failure);
        }
        finally { server.Stop(); }
    }

    private static void CheckEndedWithoutVersionMatchTimesOut(MainForm form, string source, string work, bool disconnect)
    {
        string candidate = Path.Combine(work, disconnect ? "ended-version-disconnected.bin" : "ended-version-mismatch.bin");
        File.Copy(source, candidate);
        byte[] expected = File.ReadAllBytes(candidate);
        byte[] task = new byte[] { 200, 201, 202, 203, 204, 205, 206, 207, 208, 209, 210, 211, 212, 213, 214, 215 };
        TcpListener server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        string failure = null;
        Thread peer = new Thread(delegate()
        {
            try
            {
                using (TcpClient client = server.AcceptTcpClient())
                using (NetworkStream stream = client.GetStream())
                {
                    stream.ReadTimeout = 10000;
                    ReceiveBundle(stream, expected, task);
                    Reply(stream, ReadRequest(stream, 5), new byte[] { 3 });
                    Request versionQuery = ReadRequest(stream, 6);
                    if (!disconnect)
                    {
                        byte[] mismatch = MatchingVersions(); mismatch[4] = (byte)'X';
                        Reply(stream, versionQuery, mismatch);
                        if (stream.ReadByte() >= 0)
                            throw new Exception("Unexpected request before the one-second observation deadline.");
                    }
                }
                if (disconnect)
                {
                    using (TcpClient client = server.AcceptTcpClient())
                    using (NetworkStream stream = client.GetStream())
                    {
                        stream.ReadTimeout = 10000;
                        Request query = ReadRequest(stream, 5);
                        if (query.Payload.Length != task.Length) throw new Exception("Missing original task ID.");
                        for (int i = 0; i < task.Length; i++)
                            if (query.Payload[i] != task[i]) throw new Exception("A different task ID was queried.");
                        // Close before answering so continuing cannot obtain new evidence.
                    }
                }
            }
            catch (Exception e) { failure = e.Message; }
        });
        peer.IsBackground = true;
        peer.Start();
        try
        {
            StartTestUpgrade(form, candidate, port);
            Label status = Find<Label>(form, "UpgradeStatus");
            Button resume = Find<Button>(form, "ContinueUpgradeButton");
            string expectedVersionResult = disconnect ? "版本待核对" : "版本不一致";
            for (int attempt = 0; attempt < (disconnect ? 2 : 1); attempt++)
            {
                if (attempt != 0) resume.PerformClick();
                WaitFor(delegate { return status.Text.Contains("等待超时"); },
                    "An ended task without a version match must wait for verification before timing out.");
                if (!status.Text.Contains("任务已结束") || !status.Text.Contains(expectedVersionResult) ||
                    status.Text.Contains("执行安装") || status.Text.Contains("版本核对通过") || !resume.Enabled)
                    throw new Exception("Timeout must preserve the observed ended state and unresolved version check.");
                if (disconnect && !status.Text.Contains("设备应答不完整或连接已关闭"))
                    throw new Exception("The timeout status must preserve the reason the version or task request failed.");
                AssertCompletedStages(form, 5, 100, showCurrent: false);
                AssertStartLabel(form, false);
            }
            if (!disconnect && !Find<TextBox>(form, "UpgradeOperationLog").Text.Contains("当前：X000B01D15"))
                throw new Exception("Timeout must retain the observed mismatching version.");
            if (!peer.Join(3000) || failure != null)
                throw new Exception("Ended-task version mismatch simulation failed: " + failure);
        }
        finally { server.Stop(); }
    }

    private sealed class MaintenanceFixture : IMaintenanceNetworkSystem
    {
        internal sealed class Adapter
        {
            public Guid Id = Guid.NewGuid();
            public string Name;
            public bool Connected = true;
            public bool Dhcp;
            public string[] Addresses = new string[0];
            public string[] Gateways = new string[0];
            public IPAddress Source = IPAddress.Parse("192.0.2.12");
            public uint AddressMarker;
            public MaintenanceAddressState State;
            public bool ExistingReachable, TemporaryReachable, Duplicate, Interrupt, ConfigurationUnreadable;
            public string Dns = "203.0.113.11";
        }

        internal readonly List<Adapter> Devices = new List<Adapter>();
        internal Guid LastProbe, LastMutation, LastTaskAdapter;
        internal IPEndPoint Peer;
        internal IPAddress LastTaskSource;
        internal Action BeforeProbe;
        internal Action BeforeAdd;
        internal Action BeforeRemove;

        public IList<MaintenanceAdapter> ConnectedAdapters()
        {
            return Devices.Where(device => device.Connected)
                .Select(device => new MaintenanceAdapter(device.Id, device.Name)).ToList();
        }

        public Ipv4Configuration ReadConfiguration(Guid adapter)
        {
            Adapter device = Devices.Single(item => item.Id == adapter);
            if (device.ConfigurationUnreadable) throw new IOException("网卡已断开");
            List<IPAddress> sources = new List<IPAddress> { device.Source };
            List<string> addresses = new List<string>(device.Addresses);
            if (device.State == MaintenanceAddressState.Preferred)
            {
                sources.Add(IPAddress.Parse("192.168.198.51"));
                addresses.Add("192.168.198.51/255.255.255.0");
            }
            return new Ipv4Configuration
            {
                Dhcp = device.Dhcp, StaticAddresses = addresses.ToArray(),
                Gateways = device.Gateways, Sources = sources.ToArray()
            };
        }

        public MaintenanceAddressState ReadMaintenanceAddress(Guid adapter, uint marker)
        {
            Adapter device = Devices.Single(item => item.Id == adapter);
            if (device.State == MaintenanceAddressState.Absent) return device.State;
            return marker != 0 && marker == device.AddressMarker ? device.State : MaintenanceAddressState.OtherOwner;
        }

        public bool AddressInUseElsewhere(Guid adapter)
        {
            return Devices.Any(device => device.Id != adapter && device.State != MaintenanceAddressState.Absent);
        }

        public void AddAddress(Guid adapter, uint marker)
        {
            if (BeforeAdd != null) BeforeAdd();
            Adapter device = Devices.Single(item => item.Id == adapter);
            LastMutation = adapter;
            device.AddressMarker = marker;
            device.State = device.Duplicate ? MaintenanceAddressState.Duplicate : MaintenanceAddressState.Preferred;
            if (device.Interrupt) throw new IOException("模拟系统操作中断");
        }

        public void RemoveAddress(Guid adapter, uint marker)
        {
            if (BeforeRemove != null) BeforeRemove();
            Adapter device = Devices.Single(item => item.Id == adapter);
            if (device.AddressMarker != marker) return;
            LastMutation = adapter;
            device.State = MaintenanceAddressState.Absent;
            device.AddressMarker = 0;
        }

        public bool Probe(Guid adapter, IPAddress source)
        {
            if (BeforeProbe != null) BeforeProbe();
            LastProbe = adapter;
            Adapter device = Devices.Single(item => item.Id == adapter);
            return source.ToString() == "192.168.198.51" ? device.TemporaryReachable : device.ExistingReachable;
        }

        public IAsyncResult BeginConnect(Socket socket, Guid adapter, IPAddress source, IPEndPoint device)
        {
            if (device.Address.ToString() != "192.168.198.50" || device.Port != 8090)
                throw new Exception("Maintenance attempted an unexpected device endpoint.");
            LastTaskAdapter = adapter;
            LastTaskSource = source;
            Adapter selected = Devices.Single(item => item.Id == adapter);
            if (!selected.Connected || Peer == null) throw new SocketException((int)SocketError.NetworkDown);
            return socket.BeginConnect(Peer, null, null);
        }
    }

    private static MainForm OpenMaintenancePage(MaintenanceFixture system, string snapshots)
    {
        MainForm form = new MainForm(new MaintenanceNetwork(system, snapshots));
        form.Show();
        Find<Button>(form, "UpgradePageTab").PerformClick();
        Application.DoEvents();
        return form;
    }

    private static void MaintenanceAction(MainForm form, bool restore, string expected)
    {
        Button action = Find<Button>(form, restore ? "RestoreMaintenanceIpButton" : "ConfigureMaintenanceIpButton");
        if (!action.Visible || !action.Enabled) throw new Exception("Maintenance action unavailable: " + action.Text);
        Label status = Find<Label>(form, "MaintenanceIpStatus");
        TextBox log = Find<TextBox>(form, "UpgradeOperationLog");
        int previousLog = log.TextLength;
        action.PerformClick();
        WaitFor(delegate
        {
            return Find<Button>(form, "ConfigureMaintenanceIpButton").Enabled &&
                status.Text.Contains(expected);
        }, "Maintenance did not report " + expected + ". State: " + status.Text);
        if (!log.Text.Substring(previousLog).Contains(expected))
            throw new Exception("Maintenance did not log " + expected);
    }

    private static void CheckMaintenanceFeedback(string work)
    {
        MaintenanceFixture system = new MaintenanceFixture();
        system.Devices.Add(new MaintenanceFixture.Adapter { Name = "USB Ethernet", ExistingReachable = true });
        using (MainForm form = OpenMaintenancePage(system, Path.Combine(work, "maintenance-feedback")))
        using (ManualResetEventSlim release = new ManualResetEventSlim())
        {
            system.BeforeProbe = delegate { release.Wait(5000); };
            Button configure = Find<Button>(form, "ConfigureMaintenanceIpButton");
            configure.PerformClick();
            try
            {
                Control settings = Find<Control>(form, "UpgradeSettingsCard");
                Label adapter = Find<Label>(settings, "MaintenanceAdapterStatus");
                Label status = Find<Label>(settings, "MaintenanceIpStatus");
                WaitFor(delegate
                {
                    return adapter.Visible && adapter.Text.Contains("USB Ethernet") && status.Visible &&
                        status.Text.Contains("正在探测") && status.Text.Contains("192.0.2.12") &&
                        status.Text.Contains("192.168.198.50:8090");
                }, "The selected adapter, source IPv4 and active port probe must be visible beside the maintenance buttons.");
                release.Set();
                WaitFor(delegate { return configure.Enabled; }, "The maintenance probe did not complete.");
                string log = Find<TextBox>(form, "UpgradeOperationLog").Text;
                foreach (string result in new[] { "沿用现有地址", "192.0.2.12", "192.168.198.50:8090", "已连通" })
                    if (!status.Text.Contains(result) || !log.Contains(result))
                        throw new Exception("The reused address and probe result must appear in the maintenance area and log: " + result);
                if (!log.Contains("USB Ethernet")) throw new Exception("The log omitted the selected maintenance adapter.");
            }
            finally { release.Set(); }
        }
        Console.WriteLine("PASS maintenance feedback: visible adapter and active probe, reused IPv4 and port result in place and in the log");
    }

    private static void CheckMaintenanceTemporaryFeedback(string work)
    {
        MaintenanceFixture system = new MaintenanceFixture();
        system.Devices.Add(new MaintenanceFixture.Adapter { Name = "Service Ethernet" });
        using (MainForm form = OpenMaintenancePage(system, Path.Combine(work, "maintenance-temporary-feedback")))
        using (ManualResetEventSlim release = new ManualResetEventSlim())
        {
            system.BeforeAdd = delegate { release.Wait(5000); };
            Button configure = Find<Button>(form, "ConfigureMaintenanceIpButton");
            Label status = Find<Label>(form, "MaintenanceIpStatus");
            configure.PerformClick();
            try
            {
                WaitFor(delegate
                {
                    return !configure.Enabled && status.Text.Contains("正在设置临时地址 192.168.198.51/24");
                }, "The maintenance IP area must report the temporary IPv4 while Windows is adding it.");
                release.Set();
                WaitFor(delegate { return configure.Enabled; }, "The temporary IPv4 probe did not complete.");
                string log = Find<TextBox>(form, "UpgradeOperationLog").Text;
                foreach (string result in new[] { "192.168.198.51/24", "无法连接 192.168.198.50:8090", "可一键还原" })
                    if (!status.Text.Contains(result) || !log.Contains(result))
                        throw new Exception("The temporary IPv4, failed probe and recovery hint must appear in the maintenance area and log: " + result);
                if (!Find<Button>(form, "RestoreMaintenanceIpButton").Enabled)
                    throw new Exception("An unreachable port must leave the temporary IPv4 available for restoration.");
            }
            finally { release.Set(); }
        }
        Console.WriteLine("PASS temporary IPv4 setting, unreachable endpoint and available restore in maintenance feedback and log");
    }

    private static void CheckMaintenanceRestoreFeedback(string work)
    {
        MaintenanceFixture system = new MaintenanceFixture();
        MaintenanceFixture.Adapter wired = new MaintenanceFixture.Adapter
        {
            Name = "Service Ethernet", Gateways = new[] { "192.0.2.1" },
            Addresses = new[] { "192.0.2.12/255.255.255.0" }
        };
        system.Devices.Add(wired);
        using (MainForm form = OpenMaintenancePage(system, Path.Combine(work, "maintenance-restore-feedback")))
        using (ManualResetEventSlim release = new ManualResetEventSlim())
        {
            MaintenanceAction(form, false, "可一键还原");
            wired.Dhcp = true;
            wired.Addresses = new string[0];
            wired.Gateways = new[] { "192.0.2.2" };
            system.BeforeRemove = delegate { release.Wait(5000); };
            Button restore = Find<Button>(form, "RestoreMaintenanceIpButton");
            Label status = Find<Label>(form, "MaintenanceIpStatus");
            TextBox log = Find<TextBox>(form, "UpgradeOperationLog");
            int previousLog = log.TextLength;
            restore.PerformClick();
            try
            {
                WaitFor(delegate { return !restore.Enabled && status.Text.Contains("正在移除临时地址 192.168.198.51"); },
                    "The maintenance area must show the temporary IPv4 being removed.");
                release.Set();
                WaitFor(delegate { return restore.Enabled; }, "Restore must stay available after an original configuration mismatch.");
                string mismatchLog = log.Text.Substring(previousLog);
                foreach (string result in new[] { "临时地址 192.168.198.51 已清除", "DHCP 状态", "静态 IPv4 地址", "IPv4 网关", "保留还原记录" })
                    if (!status.Text.Contains(result) || !mismatchLog.Contains(result))
                        throw new Exception("Restore must show and log removal, each changed setting and the retained snapshot: " + result);
                if (TextRenderer.MeasureText(status.Text, status.Font).Width > status.ClientSize.Width)
                    throw new Exception("The configuration mismatch must fit in the default window beside the maintenance controls.");
            }
            finally { release.Set(); }

            wired.Dhcp = false;
            wired.Addresses = new[] { "192.0.2.12/255.255.255.0" };
            wired.Gateways = new[] { "192.0.2.1" };
            previousLog = log.TextLength;
            MaintenanceAction(form, true, "原静态 IPv4 配置核对通过");
            if (restore.Enabled || !status.Text.Contains("临时地址 192.168.198.51 已清除") ||
                !log.Text.Substring(previousLog).Contains("原静态 IPv4 配置核对通过"))
                throw new Exception("Rechecking the original configuration must show address removal, confirm the result and clear the restore entry.");
        }
        Console.WriteLine("PASS restore feedback: temporary IPv4 removal, configuration differences, retained record and successful recheck");
    }

    private static void CheckMaintenanceRestoreReadFailure(string work)
    {
        MaintenanceFixture system = new MaintenanceFixture();
        MaintenanceFixture.Adapter adapter = new MaintenanceFixture.Adapter { Name = "Service Ethernet" };
        system.Devices.Add(adapter);
        using (MainForm form = OpenMaintenancePage(system, Path.Combine(work, "maintenance-restore-read-failure")))
        {
            MaintenanceAction(form, false, "可一键还原");
            system.BeforeRemove = delegate { adapter.ConfigurationUnreadable = true; };
            Button restore = Find<Button>(form, "RestoreMaintenanceIpButton");
            Label status = Find<Label>(form, "MaintenanceIpStatus");
            TextBox log = Find<TextBox>(form, "UpgradeOperationLog");
            int logStart = log.TextLength;
            MaintenanceAction(form, true, "网卡已断开");
            foreach (string outcome in new[] { "临时地址 192.168.198.51 已清除", "无法核对原网卡配置", "保留还原记录" })
                if (!status.Text.Contains(outcome) || !log.Text.Substring(logStart).Contains(outcome))
                    throw new Exception("Restore must keep the confirmed IPv4 removal, failed check and retry visible: " + outcome);
            if (!restore.Enabled)
                throw new Exception("An unreadable original configuration must leave the restore record available.");

            system.BeforeRemove = null;
            adapter.ConfigurationUnreadable = false;
            MaintenanceAction(form, true, "原静态 IPv4 配置核对通过");
            if (restore.Enabled) throw new Exception("A verified retry must clear the restore record.");
        }
        Console.WriteLine("PASS restore read error keeps confirmed address removal, retry record and successful recheck");
    }

    private static void CheckMaintenanceIp(string package, string work)
    {
        string snapshots = Path.Combine(work, "maintenance-snapshots");
        MaintenanceFixture system = new MaintenanceFixture();
        MaintenanceFixture.Adapter wired = new MaintenanceFixture.Adapter
        {
            Name = "USB Ethernet", Dhcp = true, Gateways = new[] { "192.0.2.1" }
        };
        system.Devices.Add(wired);
        using (MainForm form = OpenMaintenancePage(system, snapshots))
        {
            Button restore = Find<Button>(form, "RestoreMaintenanceIpButton");
            if (restore.Enabled) throw new Exception("Restore requires a persisted snapshot.");
            wired.Connected = false;
            MaintenanceAction(form, false, "未找到已接线");
            wired.Connected = true;
            wired.ExistingReachable = true;
            MaintenanceAction(form, false, "沿用现有地址");
            if (system.LastProbe != wired.Id || restore.Enabled || wired.State != MaintenanceAddressState.Absent)
                throw new Exception("An already reachable configuration was changed.");

            wired.ExistingReachable = false;
            MaintenanceFixture.Adapter other = new MaintenanceFixture.Adapter { Name = "Other Ethernet" };
            system.Devices.Add(other);
            using (System.Windows.Forms.Timer chooser = new System.Windows.Forms.Timer { Interval = 25 })
            {
                bool selected = false;
                chooser.Tick += delegate
                {
                    Form modal = Application.OpenForms["MaintenanceAdapterDialog"];
                    if (modal == null) return;
                    ComboBox list = Find<ComboBox>(modal, "MaintenanceAdapterChoice");
                    Button ok = Find<Button>(modal, "ConfirmMaintenanceAdapter");
                    selected = list.Items.Count == 2 && list.SelectedIndex == -1 && !ok.Enabled;
                    list.SelectedIndex = 0;
                    ok.PerformClick();
                    chooser.Stop();
                };
                chooser.Start();
                MaintenanceAction(form, false, "无法连接 192.168.198.50:8090");
                if (!selected || !Find<Label>(form, "MaintenanceAdapterStatus").Text.Contains(wired.Name) ||
                    !restore.Enabled || system.LastMutation != wired.Id ||
                    other.State != MaintenanceAddressState.Absent)
                    throw new Exception("Multiple candidates require deliberate selection and touch only that adapter.");
            }
            string[] records = Directory.GetFiles(snapshots);
            if (records.Length != 1) throw new Exception("Exactly one original configuration must be retained.");
            byte[] saved = File.ReadAllBytes(records[0]);
            other.Connected = false;
            wired.Gateways = new[] { "192.0.2.2" };
            wired.TemporaryReachable = true;
            MaintenanceAction(form, false, "已连通 192.168.198.50:8090");
            if (!saved.SequenceEqual(File.ReadAllBytes(records[0])) ||
                Find<TextBox>(form, "LocalDeviceIp").Text != "192.168.198.50" ||
                Find<TextBox>(form, "LocalDevicePort").Text != "8090")
                throw new Exception("Repeat configuration replaced the original snapshot or changed the maintenance endpoint.");

            CheckCompleteTransfer(form, package, work, true, system);
            IPAddress temporarySource = IPAddress.Parse("192.168.198.51");
            if (system.LastTaskAdapter != wired.Id || !temporarySource.Equals(system.LastTaskSource))
                throw new Exception("The initial maintenance task did not use the selected adapter and source IPv4.");

            system.Peer = null;
            wired.Connected = false;
            other.Connected = true;
            other.ExistingReachable = true;
            MaintenanceAction(form, false, "沿用现有地址");
            system.LastTaskAdapter = Guid.Empty;
            system.LastTaskSource = null;
            Find<Button>(form, "ContinueUpgradeButton").PerformClick();
            Button endWait = Find<Button>(form, "EndUpgradeWaitButton");
            WaitFor(delegate
            {
                return endWait.Enabled && endWait.Visible &&
                    Find<Label>(form, "UpgradeStatus").Text.Contains("等待重新查询");
            }, "A disconnected original adapter did not enter retryable observation.");
            if (system.LastTaskAdapter != wired.Id || !temporarySource.Equals(system.LastTaskSource))
                throw new Exception("A later adapter selection changed the original maintenance task's adapter or source IPv4.");
            endWait.PerformClick();
            WaitFor(delegate { return restore.Enabled; }, "Ending the pinned wait did not release restore.");
            wired.Connected = true;
            other.Connected = false;

            MaintenanceAction(form, true, "原 DHCP 配置核对通过");
            if (restore.Enabled || Directory.GetFiles(snapshots).Length != 0 || !wired.Dhcp ||
                wired.Gateways[0] != "192.0.2.2" || wired.Dns != "203.0.113.11")
                throw new Exception("DHCP restoration must preserve lease changes and DNS, then clear the snapshot.");

            other.State = MaintenanceAddressState.Preferred;
            MaintenanceAction(form, false, "已被占用");
            if (restore.Enabled || wired.State != MaintenanceAddressState.Absent)
                throw new Exception("A locally occupied address must not change the selected NIC.");
            other.State = MaintenanceAddressState.Absent;

            wired.Duplicate = true;
            MaintenanceAction(form, false, "维护地址 192.168.198.51 冲突");
            MaintenanceAction(form, true, "原 DHCP 配置核对通过");
            wired.Duplicate = false;

            wired.Dhcp = false;
            wired.Addresses = new[] { "192.0.2.12/255.255.255.0", "203.0.113.12/255.255.255.128" };
            wired.Interrupt = true;
            MaintenanceAction(form, false, "模拟系统操作中断");
            if (!restore.Enabled || wired.State != MaintenanceAddressState.Preferred)
                throw new Exception("An interrupted mutation lost the rollback entry.");
            form.Close();
        }

        using (MainForm reopened = OpenMaintenancePage(system, snapshots))
        {
            wired.Connected = false;
            MaintenanceAction(reopened, true, "请重新连接");
            wired.Connected = true;
            wired.Name = "USB Ethernet after replug";
            wired.Interrupt = false;
            wired.AddressMarker = 0;
            MaintenanceAction(reopened, true, "配置与原配置有差异");
            if (wired.State != MaintenanceAddressState.Preferred || Directory.GetFiles(snapshots).Length != 1)
                throw new Exception("Restore removed or took ownership of an externally replaced address.");
            wired.State = MaintenanceAddressState.Absent;
            MaintenanceAction(reopened, true, "原静态 IPv4 配置核对通过");
            if (wired.State != MaintenanceAddressState.Absent || wired.Dhcp || wired.Addresses.Length != 2 ||
                wired.Gateways[0] != "192.0.2.2" || Directory.GetFiles(snapshots).Length != 0)
                throw new Exception("Original static configuration was not verified after the same adapter reconnected.");
        }
        Console.WriteLine("PASS maintenance UI: adapter choice, reuse, conflict, unreachable port, GUID snapshots, DHCP/static restore, pinned reconnect and client end-wait");
    }

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            string work = Path.Combine(Path.GetTempPath(), "secc-local-upgrade-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            Environment.SetEnvironmentVariable("SECC_PACKAGER_SETTINGS_DIR", Path.Combine(work, "settings"));
            Application.EnableVisualStyles();
            StartVersionConfirmationHelper();
            if (args.Length < 2 || String.IsNullOrEmpty(args[1]) || args[1] == "upgrade-log-layout")
            {
                CheckUpgradeLogLayout(Path.GetFullPath(args[0]), work);
                if (args.Length > 1 && args[1] == "upgrade-log-layout") return 0;
            }
            if (args.Length < 2 || String.IsNullOrEmpty(args[1]) || args[1] == "maintenance-ip-feedback")
            {
                CheckMaintenanceFeedback(work);
                CheckMaintenanceTemporaryFeedback(work);
                CheckMaintenanceRestoreFeedback(work);
                CheckMaintenanceRestoreReadFailure(work);
                if (args.Length > 1 && args[1] == "maintenance-ip-feedback") return 0;
            }
            if (args.Length < 2 || String.IsNullOrEmpty(args[1]) || args[1] == "maintenance-ip")
            {
                CheckMaintenanceIp(Path.GetFullPath(args[0]), work);
                if (args.Length > 1 && args[1] == "maintenance-ip") return 0;
            }
            using (MainForm form = new MainForm())
            {
                form.Show(); Application.DoEvents();
                Find<Button>(form, "UpgradePageTab").PerformClick(); Application.DoEvents();
                if (args.Length > 1 && args[1] == "read-firmware-versions")
                {
                    CheckReadFirmwareVersionsWithoutPackage(form, false);
                    CheckReadFirmwareVersionsWithoutPackage(form, true);
                    CheckReadFirmwareVersionsConnectionFailure(form);
                    form.Close();
                    Console.WriteLine("PASS local UI: standalone version read, mixed target states and connection failure");
                    return 0;
                }
                if (args.Length > 1 && args[1] == "review-reboot")
                {
                    CheckRebootWithUnknownTask(form, Path.GetFullPath(args[0]), work);
                    form.Close();
                    Console.WriteLine("PASS reboot unknown task, version match and manual re-query");
                    return 0;
                }
                if (args.Length > 1 && args[1] == "review-preflight")
                {
                    CheckPlcVersionWarnings(form, work);
                    CheckCompleteTransfer(form, Path.GetFullPath(args[0]), work);
                    form.Close();
                    Console.WriteLine("PASS preflight versions and evidence limitation");
                    return 0;
                }
                if (args.Length > 1 && args[1] == "review-same-path")
                {
                    SetWaitSeconds(form, 6, false);
                    CheckTimeoutAndNextPackage(form, Path.GetFullPath(args[0]), work, true);
                    form.Close();
                    Console.WriteLine("PASS same-path A/B handoff");
                    return 0;
                }
                if (args.Length > 1 && args[1] == "review-long-version")
                {
                    CheckLongVersionLayout(form, work);
                    form.Close();
                    Console.WriteLine("PASS long-version visibility");
                    return 0;
                }
                if (args.Length > 1 && args[1] == "review-close")
                {
                    form.Hide();
                    CheckConfirmCloseDuringTransfer(Path.GetFullPath(args[0]), work);
                    form.Close();
                    Console.WriteLine("PASS confirmed close disconnects the client");
                    return 0;
                }
                if (args.Length > 1 && args[1] == "review-versions")
                {
                    CheckCancelVersionConfirmation(form, Path.GetFullPath(args[0]), work);
                    CheckAdmissionChanges(form, Path.GetFullPath(args[0]), work);
                    CheckObservedVersionStates(form, Path.GetFullPath(args[0]), work);
                    form.Close();
                    Console.WriteLine("PASS final admission and unavailable, unsupported and mismatching versions");
                    return 0;
                }
                if (args.Length > 1 && args[1] == "review-rejected-new")
                {
                    SetWaitSeconds(form, 1, true);
                    CheckRejectedNewTaskKeepsPrior(form, Path.GetFullPath(args[0]), work);
                    form.Close();
                    Console.WriteLine("PASS prior task retained when a new BEGIN is rejected");
                    return 0;
                }
                if (args.Length > 1 && args[1] == "recovery-query-error")
                {
                    CheckRecoveryQueryError(form, Path.GetFullPath(args[0]), work);
                    CheckLostEndContinueAfterLookupFailure(form, Path.GetFullPath(args[0]), work);
                    form.Close();
                    Console.WriteLine("PASS recovery query preserves confirmed receipt and permits read-only manual re-query");
                    return 0;
                }
                if (args.Length > 1 && args[1] == "wait-deadline")
                {
                    SetWaitSeconds(form, 1, true);
                    CheckEndedWithoutVersionMatchTimesOut(form, Path.GetFullPath(args[0]), work, false);
                    CheckEndedWithoutVersionMatchTimesOut(form, Path.GetFullPath(args[0]), work, true);
                    CheckWaitDeadline(form, Path.GetFullPath(args[0]), work);
                    form.Close();
                    Console.WriteLine("PASS waiting deadline bounds a silent query");
                    return 0;
                }
                CheckReadFirmwareVersionsWithoutPackage(form, false);
                CheckReadFirmwareVersionsWithoutPackage(form, true);
                CheckReadFirmwareVersionsConnectionFailure(form);
                CheckPlcVersionWarnings(form, work);
                TextBox path = Find<TextBox>(form, "UpgradePackagePath");
                TextBox upgradeLog = Find<TextBox>(form, "UpgradeOperationLog");
                Button start = Find<Button>(form, "StartUpgradeButton");
                int upgradeLogStart = upgradeLog.TextLength;
                DropWithoutPump(path, Path.GetFullPath(args[0]));
                if (path.Text != Path.GetFullPath(args[0]) || start.Enabled || upgradeLog.TextLength != upgradeLogStart)
                    throw new Exception("Package validation must run in the background before enabling start.");
                WaitFor(delegate { return upgradeLog.Text.IndexOf("目标版本：M4", upgradeLogStart, StringComparison.Ordinal) >= 0; },
                    "Valid package was not logged.");
                if (!start.Enabled) throw new Exception("A valid local upgrade bundle must enable the start action.");
                string invalid = Path.Combine(work, "invalid.bin");
                File.WriteAllBytes(invalid, new byte[] { 1, 2, 3 });
                RichTextBox selectionLog = Find<RichTextBox>(form, "ResultDetails");
                int logStart = selectionLog.TextLength;
                upgradeLogStart = upgradeLog.TextLength;
                DropWithoutPump(path, Path.GetFullPath(args[0]));
                DropWithoutPump(path, invalid);
                WaitFor(delegate { return upgradeLog.Text.IndexOf("无法识别", upgradeLogStart, StringComparison.Ordinal) >= 0; },
                    "Invalid package was not reported.");
                Thread.Sleep(100); Application.DoEvents();
                if (start.Enabled) throw new Exception("An invalid replacement must revoke the previous package's send eligibility.");
                if (upgradeLog.Text.IndexOf("已选择升级文件", upgradeLogStart, StringComparison.Ordinal) >= 0)
                    throw new Exception("A stale validation added a success entry after the latest error.");
                string selectionResult = selectionLog.Text.Substring(logStart);
                if (!selectionResult.Contains("升级文件") ||
                    !System.Text.RegularExpressions.Regex.IsMatch(selectionResult, @"\[\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\]"))
                    throw new Exception("A failed upgrade-file selection must be recorded with a timestamp.");
                if (args.Length > 1 && args[1] == "selection-async")
                {
                    form.Close();
                    Console.WriteLine("PASS background validation and stale-result protection");
                    return 0;
                }
                CheckRejectedDeviceState(form, Path.GetFullPath(args[0]), 1);
                CheckRejectedDeviceState(form, Path.GetFullPath(args[0]), 2);
                Console.WriteLine("PASS local UI: valid/invalid selection and plugged/unknown admission");
                CheckCompleteTransfer(form, Path.GetFullPath(args[0]), work);
                CheckLongVersionLayout(form, work);
                CheckCancelVersionConfirmation(form, Path.GetFullPath(args[0]), work);
                CheckAdmissionChanges(form, Path.GetFullPath(args[0]), work);
                CheckObservedVersionStates(form, Path.GetFullPath(args[0]), work);
                Console.WriteLine("PASS local UI: immutable snapshot, acknowledged transfer and version waiting");
                CheckLostEndResponse(form, Path.GetFullPath(args[0]), work, 1);
                CheckLostEndResponse(form, Path.GetFullPath(args[0]), work, 2);
                CheckLostEndResponse(form, Path.GetFullPath(args[0]), work, 3);
                CheckInvalidEndFails(form, Path.GetFullPath(args[0]), work);
                CheckDeviceTaskFailure(form, Path.GetFullPath(args[0]), work);
                CheckLostEndUnconfirmed(form, Path.GetFullPath(args[0]), work, 0);
                CheckLostEndUnconfirmed(form, Path.GetFullPath(args[0]), work, 11);
                CheckLostEndUnconfirmed(form, Path.GetFullPath(args[0]), work, 4);
                CheckRecoveryQueryError(form, Path.GetFullPath(args[0]), work);
                CheckLostEndContinueAfterLookupFailure(form, Path.GetFullPath(args[0]), work);
                CheckLostBeginResponse(form, Path.GetFullPath(args[0]), work);
                CheckWrongOffsetStops(form, Path.GetFullPath(args[0]), work);
                Console.WriteLine("PASS local UI: lost responses, task states, explicit failure and bad offset");
                CheckCancelCloseDuringTransfer(form, Path.GetFullPath(args[0]), work);
                Console.WriteLine("PASS local UI: canceling window close preserves the transfer");
                CheckTimeoutSettings(form);
                CheckRebootWithUnknownTask(form, Path.GetFullPath(args[0]), work);
                CheckTimeoutAndNextPackage(form, Path.GetFullPath(args[0]), work, false);
                CheckTimeoutAndNextPackage(form, Path.GetFullPath(args[0]), work, true);
                SetWaitSeconds(form, 1, false);
                CheckRejectedNewTaskKeepsPrior(form, Path.GetFullPath(args[0]), work);
                CheckEndedWithoutVersionMatchTimesOut(form, Path.GetFullPath(args[0]), work, false);
                CheckEndedWithoutVersionMatchTimesOut(form, Path.GetFullPath(args[0]), work, true);
                CheckWaitDeadline(form, Path.GetFullPath(args[0]), work);
                Console.WriteLine("PASS local UI: timeout settings, reboot, A/B handoff and continue waiting");
                if (!Find<Button>(form, "ContinueUpgradeButton").Visible)
                    throw new Exception("A timed-out session must expose continued waiting before exit.");
                form.Close();
            }
            using (MainForm reopened = new MainForm())
            {
                reopened.Show(); Application.DoEvents();
                Find<Button>(reopened, "UpgradePageTab").PerformClick(); Application.DoEvents();
                if (Find<Button>(reopened, "ContinueUpgradeButton").Visible)
                    throw new Exception("Reopening must not restore the previous local task.");
                reopened.Close();
            }
            CheckConfirmCloseDuringTransfer(Path.GetFullPath(args[0]), work);
            Console.WriteLine("PASS local UI: confirmed close and session-only task state");
            Console.WriteLine("PASS local upgrade UI and loopback simulator");
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
    }
}
