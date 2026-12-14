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
            tools.Update("1365 × 767", true, true, false, false);
            var files = tools.BoundsOf(GlassAction.Files);
            Point file = Center(files);
            Point away = Center(surface.FrameBounds);
            Check(surface.FrameBounds.Contains(files) && tools.Hit(file) == GlassAction.Files &&
                tools.Hit(files.Location) == GlassAction.None, "toolbar anchored to frame, rounded hit area");
            Check(surface.LocalCursorAt(file) == Cursors.Hand, "local hand over glass");
            Point screen = surface.PointToScreen(file);
            AccessibleObject peer = surface.AccessibilityObject.HitTest(screen.X, screen.Y);
            Check(peer != null && peer.Role == AccessibleRole.PushButton && peer.Name == "文件传输" &&
                surface.AccessibilityObject.GetChildCount() == 8, "painted buttons expose names and hit targets");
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
                tools.Paint(g, image);
                var sample = new Point(file.X, files.Top + 6);
                var lake = canvas.GetPixel(sample.X, sample.Y);
                Check(lake.B > lake.R && canvas.GetPixel(away.X, away.Y).ToArgb() == Color.Fuchsia.ToArgb(),
                    "lens samples underlying frame only inside the overlay");
                using (var red = Graphics.FromImage(image)) red.Clear(Color.Maroon);
                tools.Paint(g, image);
                var rose = canvas.GetPixel(sample.X, sample.Y);
                Check(rose.R > lake.R && rose.B < lake.B && image.GetPixel(10, 10).R == 128,
                    "optics follow live frame changes without altering remote pixels");
            }

            Point fold = Center(tools.BoundsOf(GlassAction.Fold));
            Mouse(surface, 0x0201, fold, 1);
            Mouse(surface, 0x0202, fold);
            Check(tools.Folded && tools.Hit(file) == GlassAction.None && tools.BoundsOf(GlassAction.Status).IsEmpty,
                "folding frees previously covered pixels");
            Check(surface.AccessibilityObject.GetChildCount() == 2 &&
                surface.AccessibilityObject.GetChild(0).Name.StartsWith("展开工具") &&
                surface.AccessibilityObject.GetChild(1).Name.StartsWith("重置键鼠"), "reset remains accessible when folded");
            Point reset = Center(tools.BoundsOf(GlassAction.ResetInput));
            Mouse(surface, 0x0201, reset, 1);
            Mouse(surface, 0x0202, reset);
            Check(actions.Count == 2 && actions[1] == GlassAction.ResetInput, "folded reset button invokes its local action");
            Mouse(surface, 0x0204, fold, 2);
            Mouse(surface, 0x0205, fold);
            Check(tools.Hit(fold) == GlassAction.None && Center(tools.BoundsOf(GlassAction.Fold)).Y > away.Y,
                "right-click relocates the last remaining control");
            tools.Run(GlassAction.Fold);
            surface.OriginalPixels = true;
            surface.AutoScrollPosition = new Point(70, 65);
            Check(surface.ClientRectangle.Contains(tools.BoundsOf(GlassAction.Disconnect)), "controls stay in view at 1:1");
            surface.ClientSize = new Size(420, 260);
            Check(surface.ClientRectangle.Contains(tools.BoundsOf(GlassAction.Pixels)) &&
                tools.BoundsOf(GlassAction.Pixels).Right < tools.BoundsOf(GlassAction.Terminal).Left &&
                surface.ClientRectangle.Contains(tools.BoundsOf(GlassAction.ResetInput)),
                "compact tools fit the minimum window without overlap");
            tools.Update("disconnected", false, false, false, true);
            surface.ShowFrame(null);
            Check(tools.BoundsOf(GlassAction.Pixels).IsEmpty && tools.BoundsOf(GlassAction.ResetInput).IsEmpty &&
                !tools.BoundsOf(GlassAction.Disconnect).IsEmpty,
                "session end removes desktop-only actions");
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

    [STAThread]
    private static void Main()
    {
        TestCoordinates();
        TestPointerMessages();
        TestOriginalPixels();
        TestImage();
        TestPainting();
        TestAcrylicPainting();
        TestGlass();
        TestSshTerminal();
        TestTerminalPairing();
        TestLocalCursor();
        TestDialogReleasesMouse();
        TestFileWindowActivation();
        TestReset();
        TestResetDuringTransfer();
        TestInput();
        TestAgentActions();
        Console.WriteLine("Passed {0} desktop viewer checks.", checks);
    }
}
