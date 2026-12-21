using System;
using System.Drawing;
using System.Windows.Forms;
using LanDesktop.Direct;

namespace LanDesktop.Controller
{
    // One UI thread owns the workspace. Each tab keeps its own authorization,
    // transport and MCP pipe alive independently of the selected tab.
    internal sealed class AgentWorkspace : AcrylicWindow
    {
        private static AgentWorkspace current;
        private readonly TabControl tabs = new DeviceTabs { Dock = DockStyle.Fill, AccessibleName = "设备连接",
            Padding = new Point(16, 8) };

        internal AgentWorkspace()
        {
            Text = "Thixis · 多设备协作";
            Font = new Font("Microsoft YaHei UI", 10);
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(790, 693);
            MinimumSize = new Size(690, 660);
            StartPosition = FormStartPosition.CenterScreen;
            Padding = new Padding(12);
            var actions = Thixis.Row(-145, -145, 100, -160);
            actions.Dock = DockStyle.Top;
            actions.Height = 48;
            var terminal = new AcrylicButton("添加终端", Glyph.Terminal) { Dock = DockStyle.Fill };
            var project = new AcrylicButton("添加项目", Glyph.Folder) { Dock = DockStyle.Fill };
            var close = new AcrylicButton("关闭当前连接", Glyph.Stop) { Dock = DockStyle.Fill, Danger = true };
            actions.Controls.Add(terminal, 0, 0);
            actions.Controls.Add(project, 1, 0);
            actions.Controls.Add(close, 3, 0);
            Controls.Add(tabs);
            Controls.Add(actions);
            terminal.Click += delegate { TerminalLauncher.Open(this, ""); };
            project.Click += delegate { AddSession(new ControllerProjectWindow("")); };
            close.Click += delegate {
                if (tabs.SelectedTab != null) ((Form)tabs.SelectedTab.Tag).Close();
            };
        }

        // Keep native navigation, accessibility and overflow scrolling. In high
        // contrast let Windows paint the strip, including its focus cues.
        private sealed class DeviceTabs : TabControl
        {
            public DeviceTabs()
            {
                ApplyTabStyle();
                SelectedIndexChanged += delegate { Invalidate(); };
                GotFocus += delegate { Invalidate(); };
                LostFocus += delegate { Invalidate(); };
            }

            private void ApplyTabStyle()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                    ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, !SystemInformation.HighContrast);
            }

            protected override void OnSystemColorsChanged(EventArgs e)
            {
                ApplyTabStyle();
                base.OnSystemColorsChanged(e);
                Invalidate();
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                float scale = e.Graphics.DpiX / 96f;
                int inset = (int)Math.Round(14 * scale);
                e.Graphics.Clear(Thixis.Canvas);
                e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                for (int i = 0; i < TabCount; i++)
                {
                    Rectangle bounds = GetTabRect(i);
                    if (bounds.Width <= inset || !bounds.IntersectsWith(e.ClipRectangle)) continue;
                    bool selected = i == SelectedIndex;
                    if (selected)
                    {
                        var tile = RectangleF.Inflate(bounds, -scale, -scale);
                        Art.Tile(e.Graphics, tile, 4 * scale, Thixis.Selection,
                            Focused ? Thixis.Focus : Color.Transparent, scale);
                        using (var dot = new SolidBrush(Thixis.Teal))
                            e.Graphics.FillEllipse(dot, bounds.Left + 8 * scale,
                                bounds.Top + bounds.Height / 2f - 3 * scale, 6 * scale, 6 * scale);
                    }
                    bounds.X += inset;
                    bounds.Width -= inset;
                    TextRenderer.DrawText(e.Graphics, TabPages[i].Text, Font, bounds,
                        selected ? Thixis.Ink : Thixis.Muted, TextFormatFlags.SingleLine | TextFormatFlags.HorizontalCenter |
                        TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.HidePrefix);
                }
            }
        }

        public static void Open(Form owner, Form session)
        {
            if (current == null || current.IsDisposed)
            {
                current = new AgentWorkspace();
                current.Show(owner);
            }
            current.AddSession(session);
            if (current.WindowState == FormWindowState.Minimized) current.WindowState = FormWindowState.Normal;
            current.Activate();
        }

        internal void AddSession(Form child)
        {
            foreach (TabPage existing in tabs.TabPages)
            {
                if (existing.Tag != child) continue;
                tabs.SelectedTab = existing;
                return;
            }
            var page = new TabPage { Tag = child, BackColor = Thixis.Canvas };
            child.TopLevel = false;
            child.FormBorderStyle = FormBorderStyle.None;
            child.MinimumSize = Size.Empty;
            child.Dock = DockStyle.Fill;
            Action update = delegate {
                page.Text = child.Text.Replace("Thixis · ", "").Replace("&", "&&");
                tabs.Invalidate();
            };
            child.TextChanged += delegate { update(); };
            update();
            child.FormClosed += delegate {
                if (Disposing || IsDisposed) return;
                page.Controls.Remove(child);
                tabs.TabPages.Remove(page);
                page.Dispose();
                if (tabs.TabCount == 0) Close();
            };
            page.Controls.Add(child);
            tabs.TabPages.Add(page);
            tabs.SelectedTab = page;
            child.Show();
        }
    }
}
