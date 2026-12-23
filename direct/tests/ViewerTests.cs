using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using LanDesktop.Controller;
using LanDesktop.Direct;

internal static class ViewerTests
{
    private static int checks;

    private static void Check(bool condition, string name)
    {
        checks++;
        if (!condition) throw new Exception(name);
    }

    private static void TestCoordinates()
    {
        Rectangle wide = ViewerSurface.Fit(new Size(1200, 600), new Size(800, 600));
        Rectangle tall = ViewerSurface.Fit(new Size(800, 1000), new Size(1920, 1080));
        Check(wide == new Rectangle(200, 0, 800, 600), "center in wide window");
        Check(tall == new Rectangle(0, 275, 800, 450), "center in tall window");
        Point position;
        Check(!ViewerSurface.Map(wide, new Point(30, 30), false, out position), "ignore side margin");
        Check(!ViewerSurface.Map(tall, new Point(120, 20), false, out position), "ignore top margin");
        Check(ViewerSurface.Map(wide, wide.Location, false, out position) && position == Point.Empty, "first pixel");
        Check(ViewerSurface.Map(tall, new Point(799, 724), false, out position) &&
            position == new Point(65535, 65535), "last pixel");
        Check(ViewerSurface.Map(tall, new Point(900, 0), true, out position) &&
            position == new Point(65535, 0), "drag outside frame");
        Check(ViewerSurface.Map(new Rectangle(2, 3, 1, 1), new Point(2, 3), false, out position) &&
            position == Point.Empty, "one pixel");
        Check(!ViewerSurface.Map(Rectangle.Empty, Point.Empty, true, out position), "zero area");

        // Include a 16:10 laptop, odd-width window, ultrawide and portrait monitor.
        Size[] modes = { new Size(1280, 720), new Size(1920, 1080), new Size(2560, 1440),
            new Size(2560, 1600), new Size(2559, 1439), new Size(3440, 1440), new Size(1440, 2560), new Size(3840, 2160) };
        foreach (Size source in modes)
        foreach (Size viewport in modes)
        {
            Rectangle fit = ViewerSurface.Fit(viewport, source);
            Check(new Rectangle(Point.Empty, viewport).Contains(fit) &&
                (fit.Width == viewport.Width || fit.Height == viewport.Height) &&
                Math.Abs(fit.Right + fit.Left - viewport.Width) <= 1 &&
                Math.Abs(fit.Bottom + fit.Top - viewport.Height) <= 1 &&
                Math.Abs(fit.Width * source.Height - fit.Height * source.Width) <= Math.Max(source.Width, source.Height) &&
                ViewerSurface.Map(fit, fit.Location, false, out position) && position == Point.Empty &&
                ViewerSurface.Map(fit, new Point(fit.Right - 1, fit.Bottom - 1), false, out position) &&
                position == new Point(65535, 65535), "aspect, centering and mapped edges " + source + " to " + viewport);
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr window);

    // Paint each child into a dirty buffer. Drawing the entire form to a
    // bitmap first can hide missing background paints on transparent buttons.
    private static Bitmap PaintClient(Control control)
    {
        var image = new Bitmap(control.Width, control.Height);
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.Magenta);
            IntPtr dc = g.GetHdc();
            try { SendMessage(control.Handle, 0x0318, dc, (IntPtr)4); } // WM_PRINTCLIENT, PRF_CLIENT
            finally { g.ReleaseHdc(dc); }
        }
        return image;
    }

    private static void TestBrandArtwork()
    {
        foreach (Color accent in new[] { Art.LightTeal, Art.DarkTeal })
        using (var image = new Bitmap(96, 96))
        using (var g = Graphics.FromImage(image))
        {
            bool dark = accent == Art.DarkTeal;
            Color canvas = Art.Gray(dark ? 23 : 250);
            g.Clear(canvas);
            Art.Mark(g, 6, 6, 84, Art.Gray(dark ? 242 : 35), accent);
            Check(image.GetPixel(84, 12).ToArgb() == accent.ToArgb() &&
                IsGrayscale(image, new Rectangle(0, 0, 76, 96)) &&
                IsGrayscale(image, new Rectangle(76, 20, 20, 76)), "only the upper-right diamond is teal");
            g.Clear(canvas);
            Thixis.DotMatrix(g, 24, 72, 48, 3, 1);
            Check(image.GetPixel(42, 48).ToArgb() == canvas.ToArgb(), "omit decoration in a narrow gap");
            Thixis.DotMatrix(g, 12, 84, 48, 3, 1);
            Check(image.GetPixel(6, 48).ToArgb() == canvas.ToArgb() &&
                image.GetPixel(90, 48).ToArgb() == canvas.ToArgb() &&
                (image.GetPixel(42, 48).ToArgb() == canvas.ToArgb()) == SystemInformation.HighContrast,
                "keep the matrix between labels and hide it in high contrast");
        }
    }

    private static void TestAcrylicPainting()
    {
        using (var parent = new Panel { Size = new Size(600, 250), BackColor = Color.Bisque })
        {
            var tabs = new SegmentBar("A", Glyph.Desktop, "B", Glyph.Users) {
                Dock = DockStyle.None, Bounds = new Rectangle(8, 8, 550, 60) };
            var button = new AcrylicButton("Connect", Glyph.Connect, true) {
                Bounds = new Rectangle(8, 80, 200, 48) };
            var toggle = new AcrylicCheckBox { Text = "Auto", Location = new Point(8, 140) };
            parent.Controls.AddRange(new Control[] { tabs, button, toggle });
            parent.CreateControl();
            using (var track = PaintClient(tabs))
            {
                foreach (Control child in new Control[] { button, toggle, tabs.First, tabs.Second })
                using (var face = PaintClient(child))
                {
                    Check(face.GetPixel(0, 0).ToArgb() == parent.BackColor.ToArgb(),
                        child.GetType().Name + " repaints uncovered corners");
                    if (child.Parent != tabs) continue;
                    int x = child.Width / 5, y = child.Height / 2;
                    Check(face.GetPixel(x, y).ToArgb() == track.GetPixel(child.Left + x, child.Top + y).ToArgb(),
                        "tab inherits the correct part of the selection track");
                }
            }
        }

        // Use a symbol alone so the system's subpixel font rendering cannot add color.
        using (var button = new AcrylicButton("", Glyph.Connect) { Size = new Size(120, 48), BackColor = Thixis.Card })
        {
            button.CreateControl();
            using (var face = PaintClient(button))
                Check(IsGrayscale(face, button.ClientRectangle), "secondary action uses neutral colors");
            button.Primary = true;
            using (var face = PaintClient(button))
                Check(SystemInformation.HighContrast || !IsGrayscale(face, button.ClientRectangle),
                    "primary action keeps its accent or uses the system contrast theme");
            button.Enabled = false;
            using (var face = PaintClient(button))
                Check(IsGrayscale(face, button.ClientRectangle), "disabled action uses neutral colors");
        }

        if (!Thixis.Dark) return;
        var editor = new TextBox { UseSystemPasswordChar = true };
        using (var field = new Field(editor, Glyph.Key, "Enter the control code") { Width = 350 })
        {
            field.CreateControl();
            Check(editor.TextLength == 0 && HasHint(editor), "empty password field paints a readable hint");
            editor.Text = "X";
            Check(!HasHint(editor), "a typed character clears the entire hint");
            editor.Clear();
            editor.UseSystemPasswordChar = false;
            editor.ReadOnly = true;
            field.SetHint("Waiting for a code");
            Check(editor.TextLength == 0 && HasHint(editor), "read-only field shows the new hint after switching modes");
        }
    }

    private static bool HasHint(TextBox editor)
    {
        // Skip the first character cell so a single password bullet cannot pass.
        using (var image = PaintClient(editor))
        {
            for (int y = 0; y < image.Height; y++)
                for (int x = editor.Font.Height; x < image.Width; x++)
                    if (image.GetPixel(x, y).G > 135) return true;
        }
        return false;
    }

    private static void TestPointerMessages()
    {
        var sent = new List<DesktopInput>();
        using (ViewerSurface surface = new ViewerSurface(sent.Add))
        {
            surface.ClientSize = new Size(300, 100);
            surface.CreateControl();
            surface.ShowFrame(new Bitmap(200, 100));
            Check(!surface.Focused, "hover fixture has no keyboard focus");
            SendMessage(surface.Handle, 0x0200, IntPtr.Zero, (IntPtr)(40 << 16 | 10));
            Check(sent.Count == 0, "window margin sends no motion");
            SendMessage(surface.Handle, 0x0200, IntPtr.Zero, (IntPtr)(99 << 16 | 249));
            Check(sent.Count == 1 && sent[0].Kind == InputKind.Move && sent[0].X == 65535 && sent[0].Y == 65535,
                "unfocused image forwards native mouse movement at the painted corner");
            SendMessage(surface.Handle, 0x0201, (IntPtr)1, (IntPtr)(10 << 16 | 75));
            SendMessage(surface.Handle, 0x0202, IntPtr.Zero, (IntPtr)(10 << 16 | 75));
            DesktopInput down = sent.Find(input => input.Kind == InputKind.ButtonDown);
            DesktopInput up = sent.Find(input => input.Kind == InputKind.ButtonUp);
            Check(down != null && up != null && down.Value == 1 && up.Value == 1 && down.X == up.X &&
                down.Y == up.Y && down.X == (int)Math.Round(25 * 65535.0 / 199) &&
                down.Y == (int)Math.Round(10 * 65535.0 / 99), "click uses the same fitted frame as hover");
        }
    }

    private static void TestTerminalPairing()
    {
        Check(TerminalPairingDialog.InputError(false, "192.168.1.2", "") == null &&
            TerminalPairingDialog.InputError(false, "", "") != null &&
            TerminalPairingDialog.InputError(false, "1.1.1.1", "") != null,
            "direct connection requires a private target and no password");
        string secret = " 实验终端🔑42 ";
        Check(TerminalPairingDialog.InputError(true, "192.168.1.2", secret) == null &&
            TerminalPairingDialog.InputError(false, "192.168.1.2", secret) == null, "both forms accept the same password");
        Check(TerminalPairingDialog.InputError(false, "", secret) != null &&
            TerminalPairingDialog.InputError(false, "8.8.8.8", secret) != null, "password requires a LAN address");
        Check(TerminalPairingDialog.InputError(true, "192.168.1.2", "short") != null, "short code is rejected");
        string old = "LANT1-" + new string('A', 70);
        Check(TerminalPairingDialog.InputError(false, "", old) == null && TerminalPairingDialog.InputError(true,
            "192.168.1.2", old) != null, "only a controller can submit a complete legacy invitation");
    }

    private static void TestDesktopServices()
    {
        int starts = 0;
        var stopped = new System.Threading.ManualResetEventSlim();
        DesktopAttachment service = null;
        service = new DesktopAttachment(false, tag => {
            if (tag == DesktopProtocol.StartAgentTerminal) service.Ready("key" + ++starts);
            else if (tag == DesktopProtocol.StopAgentTerminal) stopped.Set();
        });
        var first = Task.Run(() => service.Acquire());
        var second = Task.Run(() => service.Acquire());
        Task.WaitAll(first, second);
        Check(starts == 1 && first.Result.Key == second.Result.Key, "interactive shell and Agent share one start");
        first.Result.Dispose();
        first.Result.Dispose();
        Check(!stopped.Wait(100), "closing one window keeps the other terminal live");
        second.Result.Dispose();
        Check(stopped.Wait(2500), "last terminal releases its host listener");
        using (var next = service.Acquire())
        {
            Check(starts == 2 && next.Key == "key2", "restart gets a fresh credential");
            stopped.Reset();
            Check(next.Active && service.ServiceEnded() && !next.Active, "a helper failure invalidates all terminal leases");
            using (var fresh = service.Acquire())
            {
                next.Dispose();
                Check(starts == 3 && fresh.Key == "key3" && fresh.Active && !stopped.Wait(100),
                    "a late close from a crashed helper cannot stop its replacement");
            }
            Check(stopped.Wait(2500), "replacement closes normally");
            service.Close();
            Reject<IOException>(() => service.Acquire(), "cannot reuse a closed desktop");
        }
        var started = new System.Threading.ManualResetEventSlim();
        var clip = new DesktopAttachment(true, tag => { if (tag == DesktopProtocol.StartClipboard) started.Set(); });
        Reject<InvalidDataException>(() => clip.Ready("unsolicited"), "clipboard requires a pending request");
        var waiting = Task.Run(() => {
            try { clip.Acquire(); return false; }
            catch (IOException) { return true; }
        });
        Check(started.Wait(2500), "clipboard sends its own request");
        clip.Close();
        Check(waiting.Wait(2500) && waiting.Result, "disconnect cancels a pending clipboard request");

        started.Reset();
        clip = new DesktopAttachment(true, tag => { if (tag == DesktopProtocol.StartClipboard) started.Set(); });
        var loading = Task.Run(() => {
            try { clip.Acquire(); return false; }
            catch (IOException) { return true; }
        });
        Check(started.Wait(2500), "clipboard request started before handoff");
        clip.SetControl(false);
        Check(loading.Wait(2500) && loading.Result, "handoff cancels pending grants");
        Reject<IOException>(() => clip.Acquire(), "watcher cannot obtain a clipboard key");
        clip.SetControl(true);
        Reject<IOException>(() => clip.Acquire(), "a late grant cannot satisfy the next request");
        clip.Ready("stale");
        started.Reset();
        var resume = Task.Run(() => clip.Acquire());
        Check(started.Wait(2500) && clip.ShouldStart(), "control recovery issues a fresh request");
        clip.Ready("fresh");
        using (var lease = resume.Result)
            Check(lease.Key == "fresh", "a revoked grant is never reused");
        clip.Close();
    }

    private static void TestWorkspace()
    {
        using (var workspace = new AgentWorkspace { ShowInTaskbar = false, Opacity = 0 })
        using (var first = new ControllerProjectWindow("192.168.1.20"))
        using (var second = new ControllerProjectWindow("192.168.1.21"))
        {
            workspace.Show();
            workspace.AddSession(first);
            workspace.AddSession(second);
            Application.DoEvents();
            Check(first.Padding.Top == 0 && second.Padding.Top == 0, "embedded tab pages have no second caption");
            Check(!first.Visible && second.Visible && !first.IsDisposed && second.Text.Contains("192.168.1.21"),
                "new device is selected and the previous project remains open");
            workspace.AddSession(first);
            Application.DoEvents();
            Check(first.Visible && !second.Visible && first.Text.Contains("192.168.1.20"), "reactivate existing device");
            first.Close();
            Application.DoEvents();
            Check(first.IsDisposed && !workspace.IsDisposed && second.Visible, "closing one tab keeps the other live");
            workspace.Close();
            Check(second.IsDisposed, "workspace close disposes each remaining connection");
        }
    }

    private sealed class FrameFixture : AcrylicWindow
    {
        public Control FindCaption(string name)
        {
            foreach (Control button in Controls)
                if (button is Button && button.AccessibleName == name) return button;
            throw new Exception("Missing caption button " + name);
        }

        public void ClickCaption(string name)
        {
            // A transparent fixture cannot receive a real mouse-up hit test.
            // Reproduce the capture WinForms still holds when it raises Click.
            Control button = FindCaption(name);
            button.Capture = true;
            Check(button.Capture, "caption button captures the press");
            InvokeOnClick(button, EventArgs.Empty);
            Application.DoEvents();
        }
    }

    private static void TestWindowFrame()
    {
        if (SystemInformation.HighContrast) return; // Use system-native chrome for high contrast.
        using (var form = new FrameFixture { ShowInTaskbar = false, Opacity = 0, ClientSize = new Size(540, 340) })
        {
            var body = new ViewerSurface(delegate { }, delegate { }) { Dock = DockStyle.Fill };
            form.Controls.Add(body);
            form.Show();
            body.ShowFrame(new Bitmap(640, 360));
            body.Focus();
            Application.DoEvents();
            Check(body.Top == form.Padding.Top && body.Top >= 30 && body.Left > 0, "frame outside docked content");
            int w = form.ClientSize.Width, h = form.ClientSize.Height;
            Check(form.FrameHit(new Point(1, 1)) == 13 && form.FrameHit(new Point(w - 1, 1)) == 14 &&
                form.FrameHit(new Point(1, h - 1)) == 16 && form.FrameHit(new Point(w - 1, h - 1)) == 17,
                "four corner resize zones");
            Check(form.FrameHit(new Point(w / 2, 1)) == 12 && form.FrameHit(new Point(w / 2, h - 1)) == 15 &&
                form.FrameHit(new Point(1, h / 2)) == 10 && form.FrameHit(new Point(w - 1, h / 2)) == 11,
                "four edge resize zones");
            Check(form.FrameHit(new Point(w / 2, form.Padding.Top / 2)) == 2 &&
                form.FrameHit(body.Location) == 1, "drag caption does not overlap content");
            SendMessage(form.Handle, 0xa3, (IntPtr)2, IntPtr.Zero);
            Application.DoEvents();
            Check(form.WindowState == FormWindowState.Maximized && form.FrameHit(new Point(1, h / 2)) == 1,
                "double click maximizes and disables resize zones");
            SendMessage(form.Handle, 0xa3, (IntPtr)2, IntPtr.Zero);
            Application.DoEvents();
            Check(form.WindowState == FormWindowState.Normal && form.ClientSize == new Size(w,h), "restore keeps original size");
            form.ClickCaption("最大化");
            Check(form.WindowState == FormWindowState.Maximized && body.Focused, "maximize while viewing the desktop");
            var corner = new Point(form.ClientSize.Width - 1, 0);
            Check(form.FindCaption("关闭").Bounds.Contains(corner) && form.FrameHit(corner) == 1,
                "maximized close reaches the screen corner");
            form.ClickCaption("还原");
            Check(form.WindowState == FormWindowState.Normal && form.ClientSize == new Size(w,h), "caption restores viewer size");
            form.ClickCaption("最小化");
            Check(form.WindowState == FormWindowState.Minimized, "minimize through caption button");
            SendMessage(form.Handle, 0x112, (IntPtr)0xf120, IntPtr.Zero);
            Application.DoEvents();
            Check(form.WindowState == FormWindowState.Normal && form.ClientSize == new Size(w,h),
                "restore from minimized keeps original size");
            int count = 0;
            foreach (Control button in form.Controls)
                if (button is Button)
                {
                    Check(button.Bottom <= body.Top && button.Right <= form.ClientSize.Width &&
                        !String.IsNullOrEmpty(button.AccessibleName), "caption button bounds and accessibility");
                    Check(form.FrameHit(Center(button.Bounds)) == 1, "caption buttons excluded from drag area");
                    count++;
                }
            Check(count == 3, "all window controls available");
            form.ClickCaption("关闭");
            Check(form.IsDisposed && body.IsDisposed, "caption close disposes the viewer");
        }
        using (var dialog = new TerminalPairingDialog("192.168.1.10", true, _ => true)
            { ShowInTaskbar = false, Opacity = 0 })
        {
            dialog.Show();
            Application.DoEvents();
            Check(dialog.FrameHit(new Point(1,1)) == 2 && dialog.FrameHit(new Point(1,dialog.Height - 1)) == 1 &&
                dialog.Controls.Count == 2 && dialog.Controls[0].Top == dialog.Padding.Top, "fixed dialog has only close and no resize");
        }
    }

    private static void TestImage()
    {
        using (Bitmap original = new Bitmap(31, 19))
        using (MemoryStream bytes = new MemoryStream())
        {
            using (Graphics canvas = Graphics.FromImage(original)) canvas.Clear(Color.Blue);
            original.Save(bytes, ImageFormat.Jpeg);
            byte[] jpeg = bytes.ToArray();
            using (Bitmap decoded = DesktopViewer.Decode(new DesktopFrame(31, 19, jpeg)))
            {
                Color pixel = decoded.GetPixel(15, 9);
                Check(decoded.Size == original.Size && pixel.B > 240 && pixel.R < 15, "renderable JPEG copy");
            }
            bool rejected = false;
            try { using (DesktopViewer.Decode(new DesktopFrame(32, 19, jpeg))) { } }
            catch (InvalidDataException) { rejected = true; }
            Check(rejected, "mismatched decoded dimensions");
        }
    }

    private static void TestOriginalPixels()
    {
        using (ViewerSurface surface = new ViewerSurface(delegate { }))
        {
            surface.Size = new Size(240, 160);
            surface.CreateControl();
            surface.ShowFrame(new Bitmap(640, 480));
            Check(surface.RequestedViewport == new Size(240, 160), "fit requests the visible area from the host");
            surface.OriginalPixels = true;
            surface.PerformLayout();
            Check(surface.RequestedViewport == new Size(DesktopProtocol.MaxDimension, DesktopProtocol.MaxDimension),
                "100% restores native capture, independent of the scroll bars");
            Check(surface.HorizontalScroll.Visible && surface.VerticalScroll.Visible,
                "scroll bars let the user pan a large desktop at 100%");
            Check(surface.FrameBounds.Size == new Size(640, 480), "one remote pixel per local pixel");
            surface.AutoScrollPosition = new Point(37, 89);
            Point position;
            Check(surface.FrameBounds.Location == new Point(-37, -89), "scrolled frame origin");
            Check(surface.MapPointer(Point.Empty, false, out position) &&
                position == new Point((int)Math.Round(37 * 65535.0 / 639), (int)Math.Round(89 * 65535.0 / 479)),
                "input accounts for horizontal and vertical pan");
            Check(!surface.MapPointer(new Point(-1, 10), false, out position), "ignore clicks outside scrolled viewport");
            Point clamped;
            Check(surface.MapPointer(new Point(-20, 10), true, out clamped) &&
                surface.MapPointer(new Point(0, 10), false, out position) && clamped == position,
                "drag outside the viewport clamps to its visible edge");
            surface.AutoScrollPosition = new Point(640, 480);
            Check(surface.MapPointer(new Point(surface.ClientSize.Width - 1, surface.ClientSize.Height - 1),
                false, out position) && position == new Point(65535, 65535), "can reach last remote pixel");
            surface.OriginalPixels = false;
            surface.PerformLayout();
            Check(!surface.HorizontalScroll.Visible && !surface.VerticalScroll.Visible &&
                surface.FrameBounds == ViewerSurface.Fit(surface.ClientSize, new Size(640, 480)),
                "fit mode restores full view after panning");
            surface.OriginalPixels = true;
            surface.ShowFrame(new Bitmap(40, 24));
            Check(surface.FrameBounds == new Rectangle((surface.ClientSize.Width - 40) / 2,
                (surface.ClientSize.Height - 24) / 2, 40, 24), "small frame stays centered at 100%");
        }
    }

    private static void TestPainting()
    {
        // Odd source width exercises DWORD row padding. Asymmetric colors catch inverted DIBs.
        using (Bitmap source = new Bitmap(31, 19, PixelFormat.Format24bppRgb))
        using (Bitmap target = new Bitmap(80, 50, PixelFormat.Format24bppRgb))
        {
            using (Graphics canvas = Graphics.FromImage(source))
            {
                canvas.Clear(Color.Red);
                canvas.FillRectangle(Brushes.Blue, 0, 9, 31, 10);
            }
            using (Graphics canvas = Graphics.FromImage(target))
            {
                canvas.Clear(Color.White);
                ViewerSurface.PaintFrame(canvas, source, new Rectangle(9, 5, 62, 38));
            }
            Check(target.GetPixel(40, 9).R > 240 && target.GetPixel(40, 39).B > 240,
                "scaled frame keeps row order and colors");
            Check(target.GetPixel(3, 3).ToArgb() == Color.White.ToArgb(), "letterbox is preserved");
            using (Graphics canvas = Graphics.FromImage(target))
            {
                canvas.Clear(Color.Lime);
                ViewerSurface.PaintFrame(canvas, source, new Rectangle(9, 5, 62, 38),
                    damage: new Rectangle(38, 37, 4, 4));
            }
            Check(target.GetPixel(40, 39).B > 240 && target.GetPixel(37, 39).G > 240 &&
                target.GetPixel(40, 9).G > 240, "partial redraw keeps the scale and only restores dirty pixels");
        }
        using (Bitmap source = new Bitmap(160, 64, PixelFormat.Format32bppRgb))
        using (Bitmap target = new Bitmap(80, 32, PixelFormat.Format24bppRgb))
        {
            for (int y = 0; y < source.Height; y++)
                for (int x = 0; x < source.Width; x++)
                    source.SetPixel(x, y, (x & 1) == 0 ? Color.Black : Color.White);
            using (Graphics canvas = Graphics.FromImage(target))
                ViewerSurface.PaintFrame(canvas, source, new Rectangle(0, 0, target.Width, target.Height));
            int gray = target.GetPixel(15, 10).R;
            Check(gray > 90 && gray < 165, "filtered downscale preserves one-pixel strokes");
            using (Graphics canvas = Graphics.FromImage(target))
                ViewerSurface.PaintFrame(canvas, source, new Rectangle(-23, -9, source.Width, source.Height));
            Check(target.GetPixel(0, 10).R == 255 && target.GetPixel(1, 10).R == 0,
                "cropped native view preserves individual pixels");
            using (Graphics canvas = Graphics.FromImage(target))
            {
                canvas.Clear(Color.Lime);
                ViewerSurface.PaintFrame(canvas, source, new Rectangle(-23, -9, source.Width, source.Height),
                    damage: new Rectangle(4, 8, 12, 3));
            }
            Check(target.GetPixel(4, 9).R == 255 && target.GetPixel(5, 9).R == 0 &&
                target.GetPixel(3, 9).ToArgb() == Color.Lime.ToArgb() &&
                target.GetPixel(16, 9).ToArgb() == Color.Lime.ToArgb(),
                "native cursor damage restores exact alternating pixels with a scroll offset");
        }
    }

    private static void TestRemotePointer()
    {
        var prior = new DesktopFrame(120, 120, new byte[] { 1, 2, 3 });
        Check(DesktopViewer.SameImage(prior, new DesktopFrame(120, 120, new byte[] { 1, 2, 3 })) &&
            !DesktopViewer.SameImage(prior, new DesktopFrame(120, 120, new byte[] { 1, 2, 4 })) &&
            !DesktopViewer.SameImage(prior, new DesktopFrame(120, 120, new byte[] { 1, 2 })) &&
            !DesktopViewer.SameImage(prior, new DesktopFrame(120, 121, prior.Jpeg)),
            "skip only byte-identical keepalives with unchanged geometry");
        using (var surface = new ViewerSurface(delegate { }))
        {
            surface.ClientSize = new Size(240, 120);
            surface.CreateControl();
            var shape = new PointerShape(3, 1, 1, 0, new byte[] {
                0, 0, 255, 255, 255, 255, 255, 0, 0, 128, 0, 128 });
            var pointer = new DesktopPointer(30, 22, 120, 120, shape);
            surface.ShowPointer(pointer); // May arrive while the first JPEG is decoding.
            var desktop = new Bitmap(120, 120, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(desktop)) g.Clear(Color.FromArgb(20, 40, 80));
            surface.ShowFrame(desktop);
            using (Bitmap painted = PaintClient(surface))
            {
                Color xor = painted.GetPixel(90, 22), blend = painted.GetPixel(91, 22);
                Check(painted.GetPixel(89, 22).R == 255 && xor.R == 235 && xor.G == 215 && xor.B == 175,
                    "separate pointer uses the hotspot, fitted origin and monochrome inversion");
                Check(Math.Abs(blend.G - 148) <= 1 && Math.Abs(blend.B - 40) <= 1,
                    "pointer composites premultiplied alpha");
                Check(desktop.GetPixel(89, 22).R == 20 && desktop.GetPixel(90, 22).R == 20 &&
                    shape.Pixels[7] == 0, "pointer does not mutate the desktop or shared shape");
            }
            var dirty = new List<Rectangle>();
            surface.Invalidated += delegate(object sender, InvalidateEventArgs e) { dirty.Add(e.InvalidRect); };
            surface.ShowPointer(new DesktopPointer(0, 0, 120, 120, shape));
            Check(dirty.Count == 2 && dirty.Contains(new Rectangle(89, 22, 3, 1)) &&
                dirty.Contains(new Rectangle(60, 0, 2, 1)), "only the clipped old and new pointer areas are dirty");
            using (Bitmap painted = PaintClient(surface))
            {
                Check(painted.GetPixel(89, 22).R == 20 && painted.GetPixel(60, 0).R == 235 &&
                    painted.GetPixel(59, 0) == painted.GetPixel(58, 0), "no trail or drawing in the margin");
            }
            var paints = typeof(ViewerSurface).GetField("paintedFrames",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            Check((int)paints.GetValue(surface) == 1, "pointer-only repaint does not inflate desktop FPS");
            var next = new Bitmap(120, 120);
            using (var g = Graphics.FromImage(next)) g.Clear(Color.White);
            using (var retired = surface.ExchangeFrame(next))
            {
                Check(retired == desktop && retired.GetPixel(0, 0).R == 20,
                    "retire only the old bitmap for reuse by the decoder");
                retired.SetPixel(0, 0, Color.Black);
            }
            using (Bitmap painted = PaintClient(surface))
                Check(painted.GetPixel(60, 0).R == 0, "stationary XOR pointer follows background changes");
            Check((int)paints.GetValue(surface) == 2, "a new desktop image contributes one painted frame");
            surface.ShowPointer(new DesktopPointer(0, 0, 120, 120, null));
            using (Bitmap painted = PaintClient(surface))
                Check(painted.GetPixel(60, 0).R == 255, "hide restores the pointer background");

            var red = new byte[4 * 4 * 4];
            for (int i = 0; i < red.Length; i += 4) red[i + 2] = red[i + 3] = 255;
            surface.ShowPointer(new DesktopPointer(239, 239, 240, 240, new PointerShape(4, 4, 2, 2, red)));
            using (Bitmap painted = PaintClient(surface))
                Check(painted.GetPixel(179, 119).G < 100 && painted.GetPixel(177, 119).G == 255,
                    "native pointer is scaled with the display and reaches the last fitted pixel");
            surface.ShowFrame(null);
            surface.ShowFrame(new Bitmap(120, 120));
            using (Bitmap painted = PaintClient(surface))
                Check(painted.GetPixel(179, 119).R == 0, "disconnect clears the sprite");
            surface.ShowFrame(new Bitmap(640, 480));
            surface.OriginalPixels = true;
            surface.PerformLayout();
            surface.AutoScrollPosition = new Point(37, 89);
            surface.ShowPointer(new DesktopPointer(80, 110, 640, 480, shape));
            using (Bitmap painted = PaintClient(surface))
                Check(painted.GetPixel(42, 21).R == 255 && painted.GetPixel(42, 21).G == 0,
                    "one-to-one pointer position includes both scroll offsets");
        }
    }

    private static Point Center(Rectangle r)
    {
        return new Point(r.X + r.Width / 2, r.Y + r.Height / 2);
    }

    private static void Mouse(ViewerSurface surface, int message, Point p, int buttons = 0)
    {
        SendMessage(surface.Handle, message, (IntPtr)buttons, (IntPtr)((p.Y << 16) | (p.X & 65535)));
    }

    private static void CheckToolColumn(ViewerSurface surface, int expected, bool left = false)
    {
        var tools = surface.Tools;
        Rectangle view = Rectangle.Intersect(surface.FrameBounds, surface.ClientRectangle);
        Rectangle status = tools.BoundsOf(GlassAction.Status);
        var buttons = new List<Rectangle>();
        Rectangle column = Rectangle.Empty;
        for (int i = 1; i < (int)GlassAction.Status; i++)
        {
            GlassAction action = (GlassAction)i;
            Rectangle box = tools.BoundsOf(action);
            if (box.IsEmpty) continue;
            Check(view.Contains(box) && tools.Hit(Center(box)) == action && !box.IntersectsWith(status),
                action + " is visible, clickable and clear of the status display");
            Check(!buttons.Exists(other => box.Right != other.Right || box.IntersectsWith(other)),
                action + " shares a single column without overlap");
            buttons.Add(box);
            column = column.IsEmpty ? box : Rectangle.Union(column, box);
        }
        int margin = left ? column.Left - view.Left : view.Right - column.Right;
        Check(buttons.Count == expected && margin <= view.Width / 20 &&
            Math.Abs((column.Top - view.Top) - (view.Bottom - column.Bottom)) <= 1,
            "tools stay centered on the " + (left ? "left" : "right") + " edge of the visible desktop");
    }

    private static bool IsGrayscale(Bitmap image, Rectangle area)
    {
        for (int y = area.Top; y < area.Bottom; y++)
        for (int x = area.Left; x < area.Right; x++)
        {
            Color color = image.GetPixel(x, y);
            if (color.R != color.G || color.G != color.B) return false;
        }
        return true;
    }

    private static void CheckToolContrast(Bitmap canvas, Rectangle button)
    {
        // The chevron occupies the middle of the first square, with or without a label.
        // Exclude the translucent rim so it cannot be mistaken for a bright glyph.
        int inset = button.Height / 4, side = button.Height - 2 * inset;
        int low = 255, high = 0, darkPixels = 0;
        for (int y = 0; y < side; y++)
        for (int x = 0; x < side; x++)
        {
            int value = canvas.GetPixel(button.Left + inset + x, button.Top + inset + y).G;
            low = Math.Min(low, value);
            high = Math.Max(high, value);
            if (value < 128) darkPixels++;
        }
        Check((darkPixels > side * side / 2) == Thixis.Dark && high - low >= 125,
            "toolbar keeps the themed background and a contrasting glyph");
    }

    private static void TestGlass()
    {
        Check(GlassLens.Distance(0, 0, 90, 42) > 0 && GlassLens.Distance(45, 21, 90, 42) == -21 &&
            GlassLens.Distance(45, 0, 90, 42) == 0, "signed distance follows the capsule boundary");
        var sent = new List<DesktopInput>();
        var actions = new List<GlassAction>();
        using (var surface = new ViewerSurface(sent.Add, actions.Add))
        {
            surface.ClientSize = new Size(920, 640);
            surface.CreateControl();
            var image = new Bitmap(1365, 767, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(image)) g.Clear(Color.Navy);
            surface.ShowFrame(image);
            var tools = surface.Tools;
            tools.Update("1365 × 767", true, false, false, false);
            Check(tools.BoundsOf(GlassAction.Files).IsEmpty, "unsupported file transfer stays hidden");
            Check(tools.BoundsOf(GlassAction.Performance).IsEmpty, "no polling controls on a legacy host");
            CheckToolColumn(surface, 6);
            tools.Update("1365 × 767", true, true, false, false);
            CheckToolColumn(surface, 7);
            tools.Update("1365 × 767", true, true, false, false, true);
            CheckToolColumn(surface, 8);
            Point performance = Center(tools.BoundsOf(GlassAction.Performance));
            Mouse(surface, 0x0201, performance, 1);
            Mouse(surface, 0x0202, performance);
            Check(actions.Count == 1 && actions[0] == GlassAction.Performance && sent.Count == 0 &&
                tools.Description(GlassAction.Performance) == "被控端性能", "performance is a local action");
            actions.Clear();
            var files = tools.BoundsOf(GlassAction.Files);
            Point file = Center(files);
            Point away = Center(surface.FrameBounds);
            Check(surface.FrameBounds.Contains(files) && tools.Hit(file) == GlassAction.Files &&
                tools.Hit(files.Location) == GlassAction.None, "toolbar anchored to frame, rounded hit area");
            Check(surface.LocalCursorAt(file) == Cursors.Hand, "local hand over glass");
            Point screen = surface.PointToScreen(file);
            AccessibleObject peer = surface.AccessibilityObject.HitTest(screen.X, screen.Y);
            Check(peer != null && peer.Role == AccessibleRole.PushButton && peer.Name == "文件传输" &&
                surface.AccessibilityObject.GetChildCount() == 9, "painted buttons expose names and hit targets");
            Mouse(surface, 0x0200, file);
            Mouse(surface, 0x0201, file, 1);
            Mouse(surface, 0x0202, file);
            Mouse(surface, 0x020a, surface.PointToScreen(file), 120 << 16);
            Check(sent.Count == 0 && actions.Count == 1 && actions[0] == GlassAction.Files,
                "glass hover, click and wheel stay local");
            Mouse(surface, 0x0201, file, 1);
            Mouse(surface, 0x0200, away, 1);
            Mouse(surface, 0x0202, away);
            Check(actions.Count == 1 && sent.Count == 0 && !surface.Capture, "cancel toolbar press on drag out");
            Mouse(surface, 0x0201, away, 1);
            Mouse(surface, 0x0200, file, 1);
            Mouse(surface, 0x0202, file);
            Check(actions.Count == 1 && sent.Count == 3 && sent[0].Kind == InputKind.ButtonDown &&
                sent[1].Kind == InputKind.Move && sent[2].Kind == InputKind.ButtonUp && !surface.Capture,
                "remote drag can cross and end on glass without getting stuck");

            using (var canvas = new Bitmap(surface.Width, surface.Height))
            using (var g = Graphics.FromImage(canvas))
            {
                g.Clear(Color.Fuchsia);
                tools.Paint(g, image, new Rectangle(away, new Size(16, 16)));
                Check(canvas.GetPixel(file.X, file.Y).ToArgb() == Color.Fuchsia.ToArgb(),
                    "pointer damage outside the toolbar skips its glass effects");
                tools.Paint(g, image);
                // Sample the thinner rim at the same relative inset across DPIs.
                var sample = new Point(file.X, files.Top + files.Height / 14);
                var lake = canvas.GetPixel(sample.X, sample.Y);
                Check(canvas.GetPixel(away.X, away.Y).ToArgb() == Color.Fuchsia.ToArgb(),
                    "the toolbar leaves the rest of the desktop alone");
                Check(SystemInformation.HighContrast || lake.B - lake.R > 64,
                    "the glass lets at least half the navy background contrast through near the edge");
                using (var red = Graphics.FromImage(image)) red.Clear(Color.Maroon);
                tools.Paint(g, image);
                var rose = canvas.GetPixel(sample.X, sample.Y);
                Check(image.GetPixel(10, 10).R == 128, "optics do not alter remote pixels");
                if (SystemInformation.HighContrast)
                    Check(rose == lake, "high contrast uses an opaque system button");
                else
                {
                    Check(rose.R > lake.R && rose.B < lake.B, "optics follow live frame changes");
                    foreach (Color background in new[] { Color.White, Color.Black, Color.Gray })
                    {
                        using (var neutral = Graphics.FromImage(image)) neutral.Clear(background);
                        g.Clear(background);
                        tools.Paint(g, image);
                        CheckToolContrast(canvas, tools.BoundsOf(GlassAction.Fold));
                    }
                    Check(IsGrayscale(canvas, files), "ordinary tools add no color to a gray desktop");
                    Check(!IsGrayscale(canvas, tools.BoundsOf(GlassAction.Disconnect)), "disconnect stays distinct");
                }
            }

            sent.Clear();
            Point fold = Center(tools.BoundsOf(GlassAction.Fold));
            Mouse(surface, 0x0201, fold, 1);
            Mouse(surface, 0x0202, fold);
            Check(tools.Folded && tools.BoundsOf(GlassAction.Files).IsEmpty && tools.BoundsOf(GlassAction.Status).IsEmpty,
                "folding hides file transfer and status");
            CheckToolColumn(surface, 2);
            Check(surface.AccessibilityObject.GetChildCount() == 2 &&
                surface.AccessibilityObject.GetChild(0).Name.StartsWith("展开工具") &&
                surface.AccessibilityObject.GetChild(1).Name.StartsWith("重置键鼠"), "reset remains accessible when folded");
            Point reset = Center(tools.BoundsOf(GlassAction.ResetInput));
            Mouse(surface, 0x0201, reset, 1);
            Mouse(surface, 0x0202, reset);
            Check(actions.Count == 2 && actions[1] == GlassAction.ResetInput, "folded reset button invokes its local action");
            fold = Center(tools.BoundsOf(GlassAction.Fold));
            Mouse(surface, 0x0204, fold, 2);
            Mouse(surface, 0x0205, fold);
            CheckToolColumn(surface, 2, left: true);
            Check(tools.Folded && tools.Hit(fold) == GlassAction.None, "switching sides frees the covered pixels");
            Point moved = Center(tools.BoundsOf(GlassAction.Fold));
            Mouse(surface, 0x0204, moved, 2);
            Mouse(surface, 0x0205, moved);
            Check(tools.Folded && tools.Hit(fold) == GlassAction.Fold && sent.Count == 0,
                "right-click restores the folded tools without sending input to the desktop");
            tools.Run(GlassAction.Fold);
            surface.ClientSize = new Size(1600, 720); // Side margins around the fitted frame.
            CheckToolColumn(surface, 8);
            var corner = new Point(surface.FrameBounds.Right - 24, surface.FrameBounds.Top + 20);
            Mouse(surface, 0x0201, corner, 1);
            Mouse(surface, 0x0202, corner);
            Check(sent.Count == 2 && sent[0].Kind == InputKind.ButtonDown && sent[1].Kind == InputKind.ButtonUp,
                "clicks on remote title bar buttons reach the desktop");
            surface.ClientSize = new Size(920, 640);
            surface.OriginalPixels = true;
            surface.AutoScrollPosition = new Point(70, 65);
            CheckToolColumn(surface, 8);
            surface.ClientSize = new Size(420, 260);
            CheckToolColumn(surface, 8);
            surface.OriginalPixels = false;
            CheckToolColumn(surface, 8);
            fold = Center(tools.BoundsOf(GlassAction.Fold));
            Mouse(surface, 0x0204, fold, 2);
            Mouse(surface, 0x0205, fold);
            CheckToolColumn(surface, 8, left: true);
            tools.Update("disconnected", false, false, false, true);
            surface.ShowFrame(null);
            Check(tools.BoundsOf(GlassAction.Performance).IsEmpty &&
                tools.BoundsOf(GlassAction.Pixels).IsEmpty && tools.BoundsOf(GlassAction.ResetInput).IsEmpty &&
                !tools.BoundsOf(GlassAction.Disconnect).IsEmpty,
                "session end removes desktop-only actions");
        }
    }

    private static bool Shows(Control parent, string text)
    {
        if ((parent.AccessibleName ?? "").Contains(text) || parent.Text.Contains(text)) return true;
        foreach (Control child in parent.Controls) if (Shows(child, text)) return true;
        return false;
    }

    private static void TestPerformance()
    {
        var queue = new ViewerInputQueue();
        queue.Enqueue(new DesktopInput(InputKind.RequestPerformance, 1));
        queue.Approve();
        Check(queue.TryTake() == null, "no performance poll before consent");
        queue.Enqueue(new DesktopInput(InputKind.RequestPerformance, 1));
        queue.Enqueue(new DesktopInput(InputKind.RequestPerformance, 2));
        queue.Reset();
        Expect(queue, InputKind.ReleaseAll, 0, 0, 0);
        Expect(queue, InputKind.RequestPerformance, 2, 0, 0);
        queue.Enqueue(new DesktopInput(InputKind.RequestPerformance, 3));
        queue.CancelPerformance();
        Check(queue.TryTake() == null, "closing the panel cancels unsent polls");
        queue.Stop();

        int polls = 0;
        using (var panel = new PerformanceWindow("fixture", () => ++polls))
        {
            panel.Tick(null, 0);
            panel.Tick(new PerformanceSample { RequestId = 7, CpuPercent = 99 }, 50);
            Check(polls == 1 && !Shows(panel, "99%"), "ignore a previous window's reply");
            var sample = new PerformanceSample { RequestId = 1, CpuPercent = 31,
                TotalMemory = 16L << 30, AvailableMemory = 4L << 30, TotalDisk = 2L << 40, FreeDisk = 0,
                ReceiveBytesPerSecond = 0, SendBytesPerSecond = 1024, UptimeSeconds = 90061,
                Gpus = new[] { new GpuSample { Name = "GPU-A", Percent = 76, DedicatedUsed = 2L << 30,
                    DedicatedTotal = 8L << 30 }, new GpuSample { Name = "GPU-B", Percent = 0, SharedUsed = 512L << 20 } } };
            panel.Tick(sample, 100);
            Check(Shows(panel, "31%") && Shows(panel, "75%") && Shows(panel, "12 GB / 16 GB") &&
                Shows(panel, "0 B / 2 TB") && Shows(panel, "0 B/s") && Shows(panel, "1 KB/s") &&
                Shows(panel, "1 天 01:01:01"), "display host counters and distinguish zero from unavailable");
            Check(Shows(panel, "GPU-A 使用率 76%") && Shows(panel, "GPU-B 使用率 0%") &&
                Shows(panel, "2 GB / 8 GB") && Shows(panel, "512 MB"), "GPU readings stay separate");
            panel.Tick(null, 1999);
            Check(polls == 1, "rate-limited performance polling");
            panel.Tick(null, 2000);
            panel.Tick(null, 6100);
            Check(polls == 2 && Shows(panel, "更新超时") && !Shows(panel, "31%") && !Shows(panel, "512 MB"),
                "hide stale readings while a reply is missing");
            panel.Tick(new PerformanceSample { RequestId = 2, CpuPercent = 88 }, 8000);
            Check(polls == 3 && !Shows(panel, "88%"), "retry expired polls without showing late data");
            panel.Tick(new PerformanceSample { RequestId = 3, CpuPercent = 10 }, 8200);
            Check(Shows(panel, "10%") && Shows(panel, "暂无可用") && !Shows(panel, "GPU-A") &&
                !Shows(panel, "更新超时"), "recover independently of GPU support");
        }
    }

    private static void TestSshTerminal()
    {
        uint address = 0xc0a82a8e;
        string interactive = SshTerminal.Arguments(address, " desk-01 ", false);
        string batch = SshTerminal.Arguments(address, "desk-01", true);
        Check(interactive.EndsWith("-l desk-01 192.168.42.142") &&
            interactive.Contains("-o StrictHostKeyChecking=ask"), "interactive verifies the host");
        Check(batch.EndsWith("-l desk-01 192.168.42.142 whoami") &&
            batch.Contains("-o StrictHostKeyChecking=yes") && batch.Contains("-o BatchMode=yes") &&
            batch.Contains("-o PreferredAuthentications=publickey"), "agent uses authenticated batch login");
        foreach (string user in new[] { "", "-V", "user@host", "a & b", "a\"b", "user\n", new string('a', 65) })
        {
            bool rejected = false;
            try { SshTerminal.Arguments(address, user, true); }
            catch (ArgumentException) { rejected = true; }
            Check(rejected, "reject invalid SSH user");
        }
        bool privateOnly = false;
        try { SshTerminal.Arguments(0x08080808, "desk01", false); }
        catch (ArgumentException) { privateOnly = true; }
        Check(privateOnly, "reject public terminal address");
    }

    private static void TestLocalCursor()
    {
        using (ViewerSurface surface = new ViewerSurface(delegate { }))
        {
            surface.ClientSize = new Size(200, 100);
            Point center = new Point(100, 50);
            Point left = new Point(49, 50);
            Check(surface.LocalCursorAt(center) == surface.Cursor, "visible cursor while waiting for a frame");
            surface.ShowFrame(new Bitmap(100, 100));
            Check(surface.LocalCursorAt(center) == null, "host draws the cursor inside the frame");
            surface.SetLocalDialogOpen(true);
            Check(surface.LocalCursorAt(center) == surface.Cursor, "pairing dialog immediately restores the local pointer");
            surface.SetLocalDialogOpen(false);
            Check(surface.LocalCursorAt(center) == null, "remote cursor resumes after the local dialog");
            Check(surface.LocalCursorAt(left) == surface.Cursor, "visible cursor in the side margin");
            surface.ShowFrame(new Bitmap(200, 100));
            Check(surface.LocalCursorAt(left) == null, "frame dimensions change the cursor area");
            surface.ClientSize = new Size(400, 100);
            Check(surface.LocalCursorAt(left) == surface.Cursor, "resize updates the cursor area");
            surface.ShowFrame(null);
            Check(surface.LocalCursorAt(center) == surface.Cursor, "disconnect restores the cursor");
        }
    }

    private static void TestDialogReleasesMouse()
    {
        var sent = new List<DesktopInput>();
        using (var viewer = new Form())
        using (var surface = new ViewerSurface(sent.Add))
        {
            viewer.Controls.Add(surface);
            surface.ClientSize = new Size(120, 80);
            // A returning viewer can own keyboard focus before ActiveForm reports it.
            SetFocus(surface.Handle);
            Check(surface.Focused && Form.ActiveForm != viewer, "viewer has focus before foreground activation");
            surface.ShowFrame(new Bitmap(120, 80));
            IntPtr location = (IntPtr)(30 << 16 | 40);
            SendMessage(surface.Handle, 0x0201, (IntPtr)1, location);
            surface.SetLocalDialogOpen(true);
            Check(!surface.Capture && sent[sent.Count - 1].Kind == InputKind.ReleaseAll, "local prompt releases a held button");
            sent.Clear();
            SendMessage(surface.Handle, 0x0200, IntPtr.Zero, location);
            SendMessage(surface.Handle, 0x0202, IntPtr.Zero, location);
            SendMessage(surface.Handle, 0x0100, (IntPtr)65, IntPtr.Zero);
            Check(sent.Count == 0, "prompt mouse and keystrokes stay on the controller");
            surface.SetLocalDialogOpen(false);
            SendMessage(surface.Handle, 0x0200, IntPtr.Zero, location);
            Check(sent.Count == 1 && sent[0].Kind == InputKind.Move, "cancelling prompt resumes desktop input");
        }
    }

    private static void TestFileWindowActivation()
    {
        // Keep the viewer unshown so the test never starts a network connection.
        using (var viewer = new DesktopViewer("192.168.1.42", "fixture-code", false, delegate { }))
        {
            var surface = (ViewerSurface)viewer.Controls[0];
            surface.ClientSize = new Size(160, 100);
            surface.ShowFrame(new Bitmap(160, 100));
            SetFocus(surface.Handle);
            var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            Point center = new Point(80, 50);
            typeof(Form).GetMethod("OnDeactivate", flags).Invoke(viewer, new object[] { EventArgs.Empty });
            Check(surface.LocalCursorAt(center) == surface.Cursor && !surface.Capture,
                "switching from the viewer to its file window gives the local UI a visible cursor");
            typeof(Form).GetMethod("OnActivated", flags).Invoke(viewer, new object[] { EventArgs.Empty });
            Check(surface.LocalCursorAt(center) == null, "reactivating the viewer restores the Host pointer");
            SendMessage(surface.Handle, 0x0201, (IntPtr)1, (IntPtr)(50 << 16 | 80));
            Check(surface.Capture, "the next click can start a remote drag after returning from file transfer");
            SendMessage(surface.Handle, 0x0202, IntPtr.Zero, (IntPtr)(50 << 16 | 80));
        }
    }

    private static void Expect(ViewerInputQueue queue, InputKind kind, int x, int y, int value)
    {
        Task<bool> read = Task.Factory.StartNew<bool>(queue.WaitForInput);
        Check(read.Wait(2000) && read.Result, "input writer woke up");
        DesktopInput input = queue.TryTake();
        Check(input != null && input.Kind == kind && input.X == x && input.Y == y && input.Value == value,
            "expected " + kind);
    }

    private static void TestReset()
    {
        using (var viewer = new DesktopViewer("192.168.1.42", "fixture-code", false, delegate { }))
        {
            var surface = (ViewerSurface)viewer.Controls[0];
            var queue = (ViewerInputQueue)typeof(DesktopViewer).GetField("inputs",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(viewer);
            Check(!queue.Reset(), "cannot reset an unapproved session");
            queue.Approve();
            surface.Tools.Update("waiting", true, false, false, false);
            surface.Tools.Run(GlassAction.ResetInput);
            Expect(queue, InputKind.ReleaseAll, 0, 0, 0);
            surface.ClientSize = new Size(640, 420);
            surface.ShowFrame(new Bitmap(640, 420));
            Mouse(surface, 0x0201, Center(surface.FrameBounds), 1);
            Check(surface.Capture, "remote drag started");
            queue.Enqueue(new DesktopInput(InputKind.Viewport, 640, 420));
            queue.Enqueue(new DesktopInput(InputKind.Viewport, 800, 600));
            for (int i = 0; i < 255; i++) queue.Enqueue(new DesktopInput(InputKind.KeyDown, value: 65));
            Check(!surface.HandleResetKey(Keys.None, true) &&
                surface.HandleResetKey(Keys.Control | Keys.Shift, true) && !surface.Capture,
                "shortcut releases a drag with a full queue, ordinary F12 remains remote");
            Expect(queue, InputKind.ReleaseAll, 0, 0, 0);
            Check(surface.HandleResetKey(Keys.None, true) && surface.HandleResetKey(Keys.None, false),
                "reset consumes repeat and up even if modifiers were released first");
            Expect(queue, InputKind.Viewport, 800, 600, 0);
            for (int i = 0; i < 257; i++) queue.Enqueue(new DesktopInput(InputKind.KeyDown, value: 66));
            Expect(queue, InputKind.ReleaseAll, 0, 0, 0);
            queue.Enqueue(new DesktopInput(InputKind.Move, 12, 34));
            Expect(queue, InputKind.Move, 12, 34, 0);
            queue.Stop();
            Check(!queue.Reset(), "reset cannot reopen a closed queue");
        }
    }

    private static void TestResetDuringTransfer()
    {
        var queue = new ViewerInputQueue();
        queue.Approve();
        object writeGate = new object();
        using (var wire = new MemoryStream())
        using (var transfer = new FileTransfer(wire, writeGate, delegate { }, beforePacket: queue.WriteNext))
        {
            lock (writeGate)
            {
                // Only an offer header is emitted into memory. No peer accepts the file.
                transfer.Send(Application.ExecutablePath);
                queue.Enqueue(new DesktopInput(InputKind.ButtonDown, 10, 20, 1));
                queue.Reset();
            }
            Check(System.Threading.SpinWait.SpinUntil(delegate {
                lock (writeGate) return wire.Length > 7;
            }, 3000), "file writer never sent the offer");
            wire.Position = 0;
            Check(DesktopProtocol.ReadInput(wire).Kind == InputKind.ReleaseAll &&
                FileTransfer.IsPacket(DesktopProtocol.ReadTag(wire)) && queue.TryTake() == null,
                "release wins the next packet boundary without replaying an unsent press");
        }
    }

    private static void TestViewOnly()
    {
        var queue = new ViewerInputQueue();
        queue.Approve(false);
        queue.Enqueue(new DesktopInput(InputKind.Move, 90, 90));
        Check(!queue.Reset() && queue.TryTake() == null, "no input before the first ownership update");
        queue.Approve(true);
        queue.Enqueue(new DesktopInput(InputKind.KeyDown, value: 65));
        queue.EnqueueAgent(new[] { new DesktopInput(InputKind.ButtonUp, 1, 1, 1) }, () => { throw new Exception("stale click"); });
        queue.Enqueue(new DesktopInput(InputKind.Viewport, 2560, 1440));
        queue.Approve(false);
        queue.Enqueue(new DesktopInput(InputKind.RequestPerformance, 34));
        queue.Enqueue(new DesktopInput(InputKind.ButtonDown, 30, 50, 1));
        Reject<InvalidOperationException>(() => queue.EnqueueAgent(new[] { new DesktopInput(InputKind.Move, 1, 2) }),
            "view-only Agent input is rejected");
        Expect(queue, InputKind.Viewport, 2560, 1440, 0);
        Expect(queue, InputKind.RequestPerformance, 34, 0, 0);
        Check(!queue.Reset() && queue.TryTake() == null, "held input dropped without dropping view options");
        queue.Approve(true);
        queue.Enqueue(new DesktopInput(InputKind.Move, 77, 88));
        Expect(queue, InputKind.Move, 77, 88, 0);
        queue.Stop();

        var sent = new List<DesktopInput>();
        using (var surface = new ViewerSurface(sent.Add, delegate { }))
        {
            surface.ClientSize = new Size(960, 540);
            surface.CreateControl();
            surface.ShowFrame(new Bitmap(960, 540));
            surface.Tools.Update("test", true, true, false, false, true);
            var point = Center(surface.FrameBounds);
            Mouse(surface, 0x0201, point, 1);
            Check(surface.Capture, "drag before handoff");
            surface.Access = new DesktopAccess(false, 3, false);
            Check(!surface.Capture && surface.LocalCursorAt(point) == surface.Cursor, "handoff releases local drag and shows cursor");
            sent.Clear();
            Mouse(surface, 0x0202, point, 0);
            Mouse(surface, 0x0200, point, 0);
            Mouse(surface, 0x0201, point, 1);
            Mouse(surface, 0x0202, point, 0);
            Check(sent.Count == 0 && !surface.Capture, "watcher click does not capture or control");
            foreach (var tool in new[] { GlassAction.Files, GlassAction.Clipboard, GlassAction.Terminal, GlassAction.ResetInput })
                Check(surface.Tools.BoundsOf(tool).IsEmpty, "watcher hides " + tool);
            foreach (var tool in new[] { GlassAction.Disconnect, GlassAction.Pixels, GlassAction.Performance })
                Check(!surface.Tools.BoundsOf(tool).IsEmpty, "watcher keeps " + tool);
            surface.Access = new DesktopAccess(true, 1, false);
            Mouse(surface, 0x0200, point, 0);
            Check(sent.Count == 1 && sent[0].Kind == InputKind.Move &&
                !surface.Tools.BoundsOf(GlassAction.Terminal).IsEmpty, "controller tools and pointer resume");
            sent.Clear();
            Mouse(surface, 0x0201, point, 1);
            surface.Access = new DesktopAccess(false, 2, true);
            surface.Access = new DesktopAccess(false, 3, true);
            Check(surface.Capture && !surface.Access.ViewOnly && !surface.Access.CanManage &&
                surface.Tools.Description(GlassAction.Status).Contains("同时操作时后加入者优先"),
                "shared input remains live through lower priority and count updates");
            foreach (var tool in new[] { GlassAction.Files, GlassAction.Clipboard, GlassAction.Terminal })
                Check(surface.Tools.BoundsOf(tool).IsEmpty, "legacy host hides " + tool);
            surface.Access = new DesktopAccess(false, 3, true, true);
            Check(surface.Access.CanUseTerminal && !surface.Tools.BoundsOf(GlassAction.Terminal).IsEmpty &&
                surface.Tools.BoundsOf(GlassAction.Files).IsEmpty && surface.Tools.BoundsOf(GlassAction.Clipboard).IsEmpty,
                "per-desktop terminal stays available without borrowing clipboard or file permissions");
            Check(!surface.Tools.BoundsOf(GlassAction.ResetInput).IsEmpty, "shared users can reset their own input");
            Mouse(surface, 0x0202, point, 0);
            Check(sent.Count == 2 && sent[0].Kind == InputKind.ButtonDown && sent[1].Kind == InputKind.ButtonUp,
                "shared handoff preserved the input pair");
            surface.Access = new DesktopAccess(true, 2, true);
            Check(surface.Access.CanManage && !surface.Tools.BoundsOf(GlassAction.Files).IsEmpty &&
                surface.Access.Label == "最高优先 2/4", "service access restored with highest priority");
        }
    }

    private static void TestInput()
    {
        ViewerInputQueue queue = new ViewerInputQueue();
        try
        {
            queue.Enqueue(new DesktopInput(InputKind.KeyDown, 0, 0, 65));
            queue.Approve();
            queue.Enqueue(new DesktopInput(InputKind.ButtonDown, 20, 30, 1));
            queue.Enqueue(new DesktopInput(InputKind.Move, 22, 32));
            queue.Enqueue(new DesktopInput(InputKind.Move, 24, 35));
            queue.Enqueue(new DesktopInput(InputKind.ButtonUp, 24, 35, 1));
            queue.Enqueue(new DesktopInput(InputKind.KeyDown, 0, 0, 162));
            // Exercise the release path without creating a window handle or generating system input.
            using (ViewerSurface surface = new ViewerSurface(queue.Enqueue))
            {
                surface.ShowFrame(new Bitmap(1, 1));
                surface.ReleaseInput();
            }
            Expect(queue, InputKind.ButtonDown, 20, 30, 1);
            Expect(queue, InputKind.Move, 24, 35, 0);
            Expect(queue, InputKind.ButtonUp, 24, 35, 1);
            Expect(queue, InputKind.KeyDown, 0, 0, 162);
            Expect(queue, InputKind.ReleaseAll, 0, 0, 0);
            Task<bool> waiting = Task.Factory.StartNew<bool>(queue.WaitForInput);
            queue.Stop();
            Check(waiting.Wait(2000) && !waiting.Result, "disconnect wakes writer");
            queue.Approve();
            queue.Enqueue(new DesktopInput(InputKind.Wheel, 2, 3, 120));
            Check(queue.TryTake() == null, "closed queue cannot resume");
        }
        finally { queue.Stop(); }
    }

    private static void Reject<T>(Action action, string name) where T : Exception
    {
        try { action(); }
        catch (T) { Check(true, name); return; }
        throw new Exception(name);
    }

    private static void TestAgentActions()
    {
        var queue = new ViewerInputQueue();
        var frame = new DesktopFrame(41, 25, new byte[0]);
        var click = new Dictionary<string, object> { { "x", 40 }, { "y", 24 }, { "button", "right" } };
        var chord = new Dictionary<string, object> { { "keys", new[] { 17, 67 } } };
        Action<string, Dictionary<string, object>> call = delegate(string name, Dictionary<string, object> args) {
            DesktopAgentActions.Run(name, args, "192.168.1.42", frame, queue);
        };
        try
        {
            Reject<InvalidOperationException>(() => call("desktop_click", click), "agent input before approval");
            queue.Approve();
            Reject<InvalidOperationException>(() => DesktopAgentActions.Run("desktop_click", click, "192.168.1.42",
                null, queue), "agent input before first valid frame");
            call("desktop_click", click);
            Expect(queue, InputKind.ButtonDown, 65535, 65535, 2);
            Expect(queue, InputKind.ButtonUp, 65535, 65535, 2);
            click["x"] = 41;
            Reject<ArgumentException>(() => call("desktop_click", click), "reject off-screen click");
            click["x"] = "40";
            Reject<ArgumentException>(() => call("desktop_click", click), "reject string coordinate");
            call("desktop_key", chord);
            Expect(queue, InputKind.KeyDown, 0, 0, 17);
            Expect(queue, InputKind.KeyDown, 0, 0, 67);
            Expect(queue, InputKind.KeyUp, 0, 0, 67);
            Expect(queue, InputKind.KeyUp, 0, 0, 17);
            chord["keys"] = new[] { 65, 65 };
            Reject<ArgumentException>(() => call("desktop_key", chord), "reject duplicate chord keys");
            var scroll = new Dictionary<string, object> { { "x", 0 }, { "y", 0 }, { "delta", -120 } };
            call("desktop_scroll", scroll);
            Expect(queue, InputKind.Wheel, 0, 0, -120);
            scroll["delta"] = 32768;
            Reject<ArgumentException>(() => call("desktop_scroll", scroll), "reject out-of-range scroll delta");
            Reject<ArgumentException>(() => call("desktop_move", scroll), "reject unexpected fields");
            var pixel = new Dictionary<string, object> { { "x", 20 }, { "y", 12 } };
            call("desktop_move", pixel);
            Expect(queue, InputKind.Move, 32768, 32768, 0);

            for (int i = 0; i < 255; i++) queue.Enqueue(new DesktopInput(InputKind.ReleaseAll));
            Reject<InvalidOperationException>(() => call("desktop_click", pixel), "reject entire click on full queue");
            call("desktop_move", pixel);
            bool preserved = true;
            for (int i = 0; i < 255; i++) preserved &= queue.TryTake().Kind == InputKind.ReleaseAll;
            Check(preserved, "rejected click preserves the pending input queue");
            Expect(queue, InputKind.Move, 32768, 32768, 0);
            queue.Stop();
            Reject<InvalidOperationException>(() => call("desktop_click", pixel), "agent input after disconnect");
        }
        finally { queue.Stop(); }
    }

    private static void TestDesktopPresence()
    {
        var queue = new ViewerInputQueue();
        queue.EnablePresence();
        queue.AgentObservation();
        queue.Approve();
        using (var wire = new MemoryStream())
        {
            queue.WriteNext(wire);
            Check(wire.Length == 0, "no activity before consent");
            queue.AgentObservation();
            queue.AgentObservation();
            queue.EnqueueAgent(new[] { new DesktopInput(InputKind.Move, 1, 2) });
            queue.Enqueue(new DesktopInput(InputKind.Move, 3, 4));
            queue.Enqueue(new DesktopInput(InputKind.Move, 5, 6));
            for (int i = 0; i < 4; i++) queue.WriteNext(wire);
            wire.Position = 0;
            Check(DesktopProtocol.ReadTag(wire) == DesktopProtocol.AgentInput &&
                DesktopProtocol.ReadInput(wire).X == 1 && DesktopProtocol.ReadInput(wire).X == 5 &&
                DesktopProtocol.ReadTag(wire) == DesktopProtocol.AgentActivity && wire.Position == wire.Length,
                "manual movement cannot overwrite agent movement or inherit its origin, observations coalesce");
        }
        queue.Stop();

        var active = new DesktopPresence(15, 1, 4, 1);
        var idle = new DesktopPresence(15, 0, 0, 1);
        var both = new DesktopPresence(15, 3, 6, 0,
            new[] { "192.168.200.221", "192.168.200.221", "192.168.1.32", "192.168.1.33" });
        var style = new DesktopEdgeStyle(both);
        Check(style.Colors.Length == 4 && style.Dotted == 12 && new HashSet<Color>(style.Colors).Count == 4,
            "manual and agent on the same controller have independent sectors and distinct colors");
        var full = new DesktopEdgeStyle(new DesktopPresence(15, 15, 15, 0));
        Check(full.Dotted == 170 && new HashSet<Color>(full.Colors).Count == 8, "four controllers and four agents");
        using (var header = new BrandHeader { Role = "被控端", Size = new Size(570, 88) })
        {
            header.Connected(both);
            Check(header.AccessibleName.Contains("4 个控制端") && header.AccessibleName.Contains("192.168.200.221") &&
                header.AccessibleName.Contains("手动 + Agent") && header.AccessibleName.Contains("Agent 作业中"),
                "address, controller count and separate activity are available to screen readers");
            using (var image = PaintClient(header))
                Check(!IsGrayscale(image, new Rectangle(260, 20, 230, 48)), "header draws colored participants");
            header.State("等待连接", Thixis.Muted);
            Check(!header.AccessibleName.Contains("Agent"), "disconnect clears the member legend");
        }
        using (var surface = new ViewerSurface(delegate { }, delegate { }))
        {
            surface.ClientSize = new Size(900, 600);
            surface.CreateControl();
            var frame = new Bitmap(800, 400, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(frame)) g.Clear(Color.FromArgb(40, 40, 40));
            surface.ShowFrame(frame);
            surface.Tools.Update("共享操作", true, true, false, false, true);
            surface.Presence = active;
            CheckToolColumn(surface, 8);
            Check(surface.Tools.Description(GlassAction.Status).Contains("3 号 · 橙色") &&
                surface.Tools.Description(GlassAction.Status).Contains("Agent 作业中"), "glass legend announces agents");
            var bounds = surface.FrameBounds;
            using (var image = PaintClient(surface))
            {
                Check(!IsGrayscale(image, new Rectangle(200, bounds.Top, 200, 10)) &&
                    IsGrayscale(image, new Rectangle(200, 0, 200, bounds.Top)) &&
                    IsGrayscale(image, new Rectangle(200, 180, 200, 100)) &&
                    frame.GetPixel(0, 0).R == 40, "indicators stay on the fitted edge and out of the decoded image");
            }
            surface.Presence = idle;
            using (var image = PaintClient(surface))
                Check(IsGrayscale(image, new Rectangle(200, bounds.Top, 200, 10)), "no edge for idle sessions");
            surface.Presence = null;
            Check(!surface.Tools.Description(GlassAction.Status).Contains("号"), "legend cleared on disconnect");
        }
    }

    [STAThread]
    private static void Main()
    {
        TestCoordinates();
        TestPointerMessages();
        TestOriginalPixels();
        TestImage();
        TestPainting();
        TestRemotePointer();
        TestBrandArtwork();
        TestAcrylicPainting();
        TestGlass();
        TestPerformance();
        TestSshTerminal();
        TestTerminalPairing();
        TestDesktopServices();
        TestWindowFrame();
        TestWorkspace();
        TestLocalCursor();
        TestDialogReleasesMouse();
        TestFileWindowActivation();
        TestReset();
        TestResetDuringTransfer();
        TestViewOnly();
        TestInput();
        TestAgentActions();
        TestDesktopPresence();
        Console.WriteLine("Passed {0} desktop viewer checks.", checks);
    }
}
