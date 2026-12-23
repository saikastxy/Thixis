using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using LanDesktop.Direct;

internal static class FileWindowTests
{
    private static int checks;
    private static Exception uiError;
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static void Check(bool result, string message)
    {
        if (!result) throw new Exception(message);
        checks++;
    }

    private static void Until(Func<bool> ready, string description)
    {
        Stopwatch clock = Stopwatch.StartNew();
        do
        {
            Application.DoEvents();
            if (uiError != null) throw new InvalidOperationException("Unhandled file window callback", uiError);
            if (ready()) return;
            Thread.Sleep(5);
        } while (clock.ElapsedMilliseconds < 5000);
        throw new TimeoutException(description);
    }

    private static T Find<T>(Control parent, Func<T, bool> match) where T : Control
    {
        foreach (Control child in parent.Controls)
        {
            T control = child as T;
            if (control != null && match(control)) return control;
            T nested = Find(child, match);
            if (nested != null) return nested;
        }
        return null;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr mode, uint flags, uint access, IntPtr security);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetThreadDesktop(IntPtr desktop);
    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll")]
    private static extern IntPtr GetActiveWindow();
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    // Runs only on the private test desktop, alongside the receive dialog.
    private static void TestActivityOverlay()
    {
        IntPtr before = GetActiveWindow();
        using (var overlay = new DesktopEdgeOverlay())
        {
            var strips = (NativeWindow[])typeof(DesktopEdgeOverlay).GetField("strips", Private).GetValue(overlay);
            overlay.Update(new DesktopPresence(3, 0, 0, 0));
            Check(strips.All(s => s == null), "an idle connection must not open an overlay");
            overlay.Update(new DesktopPresence(3, 1, 3, 0));
            Check(strips.Length == 4 && strips.All(s => s != null && IsWindowVisible(s.Handle)),
                "four visible edge strips");
            IntPtr[] handles = strips.Select(s => s.Handle).ToArray();
            foreach (IntPtr handle in handles)
            {
                // NOACTIVATE | LAYERED | TOOLWINDOW | TRANSPARENT | TOPMOST
                Check((GetWindowLong(handle, -20) & 0x080800a8) == 0x080800a8 &&
                    SendMessage(handle, 0x84, IntPtr.Zero, IntPtr.Zero).ToInt64() == -1 &&
                    SendMessage(handle, 0x21, IntPtr.Zero, IntPtr.Zero).ToInt64() == 3,
                    "overlay cannot take focus or consume clicks");
            }
            overlay.Update(new DesktopPresence(1, 0, 1, 0));
            Check(handles.SequenceEqual(strips.Select(s => s.Handle)) && GetActiveWindow() == before,
                "roster changes update existing windows without activating them");
            overlay.Update(null);
            Check(strips.All(s => s == null) && handles.All(h => !IsWindowVisible(h)),
                "disconnect destroys the overlay");
        }
    }

    private static void CheckCursor(Button accept, HostWindow owner)
    {
        Point location = accept.PointToScreen(new Point(4, 4));
        var screen = new Rectangle(location.X - 8, location.Y - 8, 64, 64);
        using (var bitmap = new Bitmap(64, 64))
        using (Graphics graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(Color.Fuchsia);
            IntPtr dc = graphics.GetHdc();
            try
            {
                Check(!DesktopCapture.PaintCapturedCursor(dc, screen, 1, location, IntPtr.Zero, owner.Handle),
                    "a hidden pointer in another window is left alone");
                Check(DesktopCapture.PaintCapturedCursor(dc, screen, 1, location, IntPtr.Zero, owner.TransferWindowHandle),
                    "the captured Host receive button has a pointer even when Windows hides it");
            }
            finally { graphics.ReleaseHdc(dc); }
            Check(Enumerable.Range(0, 64).Any(y => Enumerable.Range(0, 64).Any(x =>
                bitmap.GetPixel(x, y).ToArgb() != Color.Fuchsia.ToArgb())), "the arrow was actually painted into the frame");
        }
    }

    private static FileTransferWindow OpenHostFiles(HostWindow host)
    {
        // Exercise the actual Host button handler. The owner stays hidden so its
        // Shown handler never reads user settings or starts a real LAN share.
        var button = Find<Button>(host, b => b.Text.StartsWith("文件传输"));
        typeof(Button).GetMethod("OnClick", Private).Invoke(button, new object[] { EventArgs.Empty });
        return host.OwnedForms.OfType<FileTransferWindow>().Single();
    }

    private static void TestParentNavigation(LocalFileBrowser browser, string directory)
    {
        var parent = Directory.CreateDirectory(Path.Combine(directory, "导航"));
        var many = parent.CreateSubdirectory("A-长列表");
        var empty = parent.CreateSubdirectory("B-空目录");
        for (int i = 0; i < 180; i++) File.WriteAllText(Path.Combine(many.FullName, i.ToString("D3") + ".txt"), "");

        var list = Find<ListView>(browser, b => b.AccessibleName == "本机文件");
        var up = Find<Button>(browser, b => b.Text == "上一级");
        var reload = Find<Button>(browser, b => b.Text == "刷新");
        browser.Navigate(many.FullName);
        Until(() => browser.CurrentDirectory == many.FullName, "large directory did not load");
        list.EnsureVisible(list.Items.Count - 1);
        Check(list.TopItem != null && list.TopItem.Index > 2, "old top row lies beyond the parent listing");
        up.PerformClick();
        Until(() => browser.CurrentDirectory == parent.FullName, "up from a scrolled directory failed");
        Check(list.Items.Count == 2 && list.Items[0].Text == many.Name && list.Items[1].Text == empty.Name,
            "the shorter parent lists both of its own entries");
        var top = list.TopItem;
        Check(top != null && top.Index == 0,
            "the shorter parent opens at the first row (actual top " + (top == null ? "null" : top.Index.ToString()) + ")");

        browser.Navigate(many.FullName);
        Until(() => browser.CurrentDirectory == many.FullName, "could not reenter the large directory");
        int last = list.Items.Count - 1;
        list.SelectedIndices.Add(last);
        list.EnsureVisible(last);
        string selected = browser.SelectedFile;
        reload.PerformClick();
        Until(() => browser.CurrentDirectory == many.FullName, "refresh in a scrolled directory failed");
        Check(selected != null && browser.SelectedFile == selected && list.TopItem.Index > 0,
            "refreshing the same listing retains selection and scroll position");
        int firstVisible = list.TopItem.Index;
        string added = Path.Combine(many.FullName, "新增.txt");
        File.WriteAllText(added, "");
        reload.PerformClick();
        Until(() => browser.CurrentDirectory == many.FullName && list.Items.Count == last + 2, "refresh after growth failed");
        Check(list.TopItem != null && list.TopItem.Index == firstVisible && browser.SelectedFile == selected,
            "a new file arriving leaves the current view and selection in place");
        File.Delete(added);
        for (int i = 2; i <= last; i++) File.Delete(Path.Combine(many.FullName, i.ToString("D3") + ".txt"));
        reload.PerformClick();
        Until(() => browser.CurrentDirectory == many.FullName && list.Items.Count == 2, "refresh after shrink failed");
        Check(browser.SelectedFile == null && list.TopItem != null && list.TopItem.Index == 0,
            "refresh after the selected file disappears leaves a usable list");

        browser.Navigate(empty.FullName);
        Until(() => browser.CurrentDirectory == empty.FullName, "empty directory did not load");
        Check(list.Items.Count == 0 && up.Enabled, "an empty directory still supports navigation");
        up.PerformClick();
        Until(() => browser.CurrentDirectory == parent.FullName, "up from an empty folder failed");

        // Scroll a real directory on the system drive, then go up to its root without writing there.
        var child = new DirectoryInfo(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        while (child.Parent.Parent != null) child = child.Parent;
        browser.Navigate(child.FullName);
        Until(() => browser.CurrentDirectory == child.FullName, "drive root's child did not load");
        if (list.Items.Count != 0) list.EnsureVisible(list.Items.Count - 1);
        up.PerformClick();
        string root = child.Root.FullName;
        Until(() => browser.CurrentDirectory == root, "drive root did not load");
        Check(!up.Enabled && reload.Enabled && (list.Items.Count == 0 || list.TopItem != null && list.TopItem.Index == 0),
            "the root opens at the top with upward navigation disabled");
        reload.PerformClick();
        Until(() => browser.CurrentDirectory == root, "refreshing the drive root failed");
        Check(!up.Enabled, "refreshing the root leaves upward navigation disabled");
    }

    private static void InitializeUI()
    {
        Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e) { uiError = e.Exception; };
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
    }

    private static void TestOverwrite(HostWindow host, FileTransfer files, string expected, bool confirm, string preview)
    {
        // Run the actual receiver's timer callback on the isolated test desktop.
        bool seen = false;
        Exception failure = null;
        using (var tick = new System.Windows.Forms.Timer { Interval = 60 })
        {
            tick.Tick += delegate {
                var dialog = Application.OpenForms.OfType<AgentOverwriteDialog>().SingleOrDefault();
                if (dialog == null || !dialog.Visible) return;
                tick.Stop();
                try
                {
                    Check((bool)typeof(HostWindow).GetField("overwriteDialogOpen", Private).GetValue(host),
                        "Host did not engage the local-only overwrite prompt");
                    Check(Find<TextBox>(dialog, b => b.AccessibleName == "Agent 更新说明").Text == expected &&
                        Find<TextBox>(dialog, b => b.AccessibleName == "目标文件").Text == files.PendingOverwrite.Target,
                        "overwrite dialog path and summary");
                    var keep = Find<Button>(dialog, b => b.Text == "保留原文件");
                    var replace = Find<Button>(dialog, b => b.Text == "确认覆盖");
                    Check(keep.Visible && replace.Visible && dialog.CancelButton == keep && dialog.AcceptButton == keep,
                        "overwrite must be explicit");
                    if (confirm && !String.IsNullOrEmpty(preview))
                    {
                        using (var bitmap = new Bitmap(dialog.Width, dialog.Height))
                        {
                            dialog.DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
                            bitmap.Save(Path.ChangeExtension(preview, "overwrite.png"), System.Drawing.Imaging.ImageFormat.Png);
                        }
                    }
                    seen = true;
                    (confirm ? replace : keep).PerformClick();
                }
                catch (Exception ex) { failure = ex; dialog.Close(); }
            };
            tick.Start();
            typeof(HostWindow).GetMethod("RefreshOfferNotice", Private).Invoke(host, new object[0]);
        }
        if (failure != null) throw failure;
        Check(seen && !(bool)typeof(HostWindow).GetField("overwriteDialogOpen", Private).GetValue(host) &&
            files.PendingOverwrite == null, "overwrite decision did not close the dialog and release input");
    }

    private static void Exercise(string directory, string preview)
    {
        string source = Path.Combine(directory, "项目说明.txt");
        string target = Path.Combine(directory, "收到的说明.txt");
        File.WriteAllText(source, "传输窗口回归测试");
        using (var toHost = new BlockingCollection<byte[]>())
        using (var toViewer = new BlockingCollection<byte[]>())
        using (var hostWire = new ProtocolTests.TestPipe(toHost, toViewer))
        using (var viewerWire = new ProtocolTests.TestPipe(toViewer, toHost))
        using (var hostFiles = new FileTransfer(hostWire, new object(), delegate { }, agentRoot: directory))
        using (var viewerFiles = new FileTransfer(viewerWire, new object(), delegate { }, agentClient: true))
        using (var host = new HostWindow())
        {
            viewerFiles.Send(source);
            hostFiles.ReadPacket(DesktopProtocol.ReadTag(hostWire));
            typeof(HostWindow).GetMethod("SetFiles", Private).Invoke(host, new object[] { hostFiles });
            var form = OpenHostFiles(host);
            var browser = Find<LocalFileBrowser>(form, b => true);
            var name = Find<TextBox>(form, b => b.AccessibleName == "保存文件名");
            var accept = Find<Button>(form, b => b.Text == "← 接收");
            var jobs = Find<ListView>(form, b => b.AccessibleName == "传输列表");
            Until(() => name.Text == Path.GetFileName(source), "offer never displayed");
            TestParentNavigation(browser, directory);
            browser.Navigate(directory);
            Until(() => browser.CurrentDirectory == directory && accept.Enabled, "receive actions never became available");
            Check(host.Enabled && !form.Modal && host.TransferWindowHandle == form.Handle,
                "the Host receive form leaves the shared desktop interactive");
            Check(OpenHostFiles(host) == form, "opening the Host shortcut twice reuses the same window");
            TestActivityOverlay();
            CheckCursor(accept, host);
            accept.PerformClick();
            Check(hostFiles.IncomingOffer != null && name.Enabled && accept.Enabled,
                "an existing file keeps the offer editable without a blocking dialog");
            name.Text = @"..\outside.txt";
            accept.PerformClick();
            Check(hostFiles.IncomingOffer != null, "an edited name must stay inside the displayed folder");
            name.Text = Path.GetFileName(target);
            accept.PerformClick();
            Check(hostFiles.IncomingOffer == null && hostFiles.CanCancelReceive, "explicit receive accepts the displayed offer");
            Check(!(bool)typeof(HostWindow).GetField("localDialogOpen", Private).GetValue(host),
                "accepting in the captured Host window does not engage the remote-input pause");
            form.Close();
            Check(host.TransferWindowHandle == IntPtr.Zero && host.Enabled, "closing releases the capture-window reference");
            viewerFiles.ReadPacket(DesktopProtocol.ReadTag(viewerWire)); // Accept
            while (!File.Exists(target)) hostFiles.ReadPacket(DesktopProtocol.ReadTag(hostWire));
            viewerFiles.ReadPacket(DesktopProtocol.ReadTag(viewerWire)); // Saved
            Check(File.ReadAllBytes(source).SequenceEqual(File.ReadAllBytes(target)), "file completes with the window closed");
            form = OpenHostFiles(host);
            browser = Find<LocalFileBrowser>(form, b => true);
            jobs = Find<ListView>(form, b => b.AccessibleName == "传输列表");
            Until(() => jobs.Items.Count == 1, "history not restored on reopen");
            Check(jobs.Items[0].SubItems[2].Text == "已保存" && jobs.Items[0].SubItems[4].Text == target,
                "the receiving path and receipt survive reopening");
            browser.Navigate(directory);
            Until(() => browser.CurrentDirectory == directory, "sender directory never loaded");
            var localFiles = Find<ListView>(browser, b => b.AccessibleName == "本机文件");
            for (int i = 0; i < localFiles.VirtualListSize; i++)
                if (localFiles.Items[i].Text == Path.GetFileName(target)) localFiles.SelectedIndices.Add(i);
            var send = Find<Button>(form, b => b.Text == "发送 →");
            Check(send.Enabled, "a real local file can be selected for a return transfer");
            send.PerformClick();
            viewerFiles.ReadPacket(DesktopProtocol.ReadTag(viewerWire));
            FileOffer offer = viewerFiles.IncomingOffer;
            Check(offer.Name == Path.GetFileName(target), "the Host sends the selected file");
            viewerFiles.Decline(offer.Id);
            hostFiles.ReadPacket(DesktopProtocol.ReadTag(hostWire));
            form.RefreshTransfers();
            Check(jobs.Items.Count == 2 && jobs.Items[0].SubItems[2].Text == "对方已拒收", "both directions have distinct task results");
            if (!String.IsNullOrEmpty(preview))
            {
                using (var bitmap = new Bitmap(form.Width, form.Height))
                {
                    form.DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
                    bitmap.Save(preview, System.Drawing.Imaging.ImageFormat.Png);
                }
            }
            Find<Button>(form, b => b.Text == "清除已结束任务").PerformClick();
            Check(jobs.Items.Count == 0 && File.Exists(target), "clearing history leaves the received file in place");
            const string reason = "补充上一版缺失的交付说明，请用新版本替换旧文件。";
            File.WriteAllText(target, "旧版");
            foreach (bool confirm in new[] { false, true })
            {
                viewerFiles.StartAgentFile(true, source, Path.GetFileName(target), reason);
                hostFiles.ReadPacket(DesktopProtocol.ReadTag(hostWire));
                viewerFiles.ReadPacket(DesktopProtocol.ReadTag(viewerWire)); // Awaiting local approval
                TestOverwrite(host, hostFiles, reason, confirm, preview);
                viewerFiles.ReadPacket(DesktopProtocol.ReadTag(viewerWire)); // Accept or keep
                if (confirm)
                {
                    while (hostFiles.CanCancelReceive) hostFiles.ReadPacket(DesktopProtocol.ReadTag(hostWire));
                    viewerFiles.ReadPacket(DesktopProtocol.ReadTag(viewerWire));
                }
                Check(viewerFiles.CanSend && File.ReadAllText(target) == (confirm ? File.ReadAllText(source) : "旧版"),
                    "dialog choice must control the final file");
            }
            typeof(HostWindow).GetMethod("SetFiles", Private).Invoke(host, new object[] { null });
            Check(form.IsDisposed && host.TransferWindowHandle == IntPtr.Zero, "disconnect disposes the old session's file window");
        }
    }

    public static int Main(string[] args)
    {
        string directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),
            "LanDesktop-FileWindow-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            if (args.Length == 1 && args[0] == "--navigation")
            {
                // A parentless UserControl has native child handles without showing a form.
                InitializeUI();
                using (var browser = new LocalFileBrowser { Size = new Size(480, 240) })
                {
                    browser.CreateControl();
                    TestParentNavigation(browser, directory);
                }
                Console.WriteLine("Passed {0} file navigation checks.", checks);
                return 0;
            }
            // Never activate windows on the user's desktop or move the system mouse.
            IntPtr desktop = CreateDesktop("LanDesktop-Test-" + Guid.NewGuid().ToString("N"),
                IntPtr.Zero, IntPtr.Zero, 0, 0x00c7, IntPtr.Zero);
            if (desktop == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
            try
            {
                Exception failure = null;
                var thread = new Thread(delegate() {
                    try
                    {
                        if (!SetThreadDesktop(desktop)) throw new System.ComponentModel.Win32Exception();
                        InitializeUI();
                        Exercise(directory, args.Length == 1 ? args[0] : null);
                    }
                    catch (Exception ex) { failure = ex; }
                });
                // Starting an STA can create an OLE message window before the
                // delegate runs. Bind the MTA thread to the test desktop first.
                thread.SetApartmentState(ApartmentState.MTA);
                thread.Start();
                thread.Join();
                if (failure != null) throw new Exception("File window regression", failure);
            }
            finally { CloseDesktop(desktop); }
        }
        catch (Exception ex)
        {
            for (Exception cause = ex; cause != null; cause = cause.InnerException)
                Console.Error.WriteLine("{0} after {1} checks: {2}", cause.GetType().Name, checks, cause.Message);
            return 1;
        }
        finally { Directory.Delete(directory, true); }
        Console.WriteLine("Passed {0} Host file window checks.", checks);
        return 0;
    }
}
