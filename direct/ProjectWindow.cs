using System;
using System.Drawing;
using System.Windows.Forms;

namespace LanDesktop.Direct
{
    internal class ProjectWindow : AcrylicWindow
    {
        protected readonly Label Status = new Label();
        protected readonly ListBox Projects = new ListBox { Dock = DockStyle.Fill, Margin = Padding.Empty,
            BorderStyle = BorderStyle.None, IntegralHeight = false, DrawMode = DrawMode.OwnerDrawFixed,
            ItemHeight = 50, AccessibleName = "项目及访问权限" };
        protected readonly Timer RefreshTimer = new Timer { Interval = 500 };
        protected readonly TableLayoutPanel Card;
        protected readonly Label Empty;

        protected sealed class Row
        {
            public readonly string Name, Detail;
            public readonly bool ReadOnly;
            public Row(string name, string detail, bool readOnly) { Name = name; Detail = detail; ReadOnly = readOnly; }
            public override string ToString() { return Name + (ReadOnly ? "　只读" : "　读写"); }
        }

        protected ProjectWindow(string title, int listRow, string hint, params int[] heights)
        {
            Card = MainLayout(title, Status);
            StartPosition = FormStartPosition.CenterParent;
            Card.RowCount = heights.Length;
            foreach (int h in heights)
                Card.RowStyles.Add(h == 0 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.Absolute, h));
            Empty = Caption(hint);
            Empty.TextAlign = ContentAlignment.MiddleCenter;
            var well = new ListWell { Margin = Padding.Empty };
            well.Controls.AddRange(new Control[] { Empty, Projects });
            Card.Controls.Add(well, 0, listRow);
            Projects.DrawItem += DrawProject;
            Projects.SizeChanged += delegate { Projects.ItemHeight = Math.Max(50, Font.Height * 2 + 10); };
            FormClosed += delegate { RefreshTimer.Dispose(); };
        }

        protected void ShowProjects()
        {
            Projects.Visible = Projects.Items.Count != 0;
            Empty.Visible = Projects.Items.Count == 0;
        }

        protected Label Caption(string text, bool bold = false)
        {
            return new Label { Text = text, UseMnemonic = false, Margin = Padding.Empty, Dock = DockStyle.Fill,
                ForeColor = bold ? Thixis.Ink : Thixis.Muted, TextAlign = ContentAlignment.MiddleLeft,
                Font = bold ? new Font(Font, FontStyle.Bold) : Font, AutoEllipsis = true };
        }

        protected static TableLayoutPanel Actions(params Button[] buttons)
        {
            float[] sizes = Array.ConvertAll(buttons, b => 100f / buttons.Length);
            var bar = Thixis.Row(sizes);
            for (int i = 0; i < buttons.Length; i++)
            {
                buttons[i].Dock = DockStyle.Fill;
                buttons[i].Margin = new Padding(i == 0 ? 0 : 8, 8, 0, 0);
                bar.Controls.Add(buttons[i], i, 0);
            }
            return bar;
        }

        protected void Report(string text, bool error = false)
        {
            Status.Text = text;
            Status.ForeColor = error ? Thixis.Alert : Thixis.Muted;
        }

        private void DrawProject(object sender, DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= Projects.Items.Count) return;
            var row = (Row)Projects.Items[e.Index];
            bool selected = (e.State & DrawItemState.Selected) != 0;
            var bounds = e.Bounds;
            float scale = e.Graphics.DpiX / 96f;
            int left = (int)(44 * scale), right = (int)(76 * scale);
            using (var background = new SolidBrush(Thixis.Input)) e.Graphics.FillRectangle(background, bounds);
            if (selected)
            {
                e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                Art.Tile(e.Graphics, Rectangle.Inflate(bounds, -1, -1), 4 * scale,
                    Thixis.Selection, Thixis.Line, scale);
            }
            Art.Icon(e.Graphics, Glyph.Folder, 12 * scale, bounds.Top + bounds.Height / 2 - 10 * scale, 21 * scale,
                selected ? Thixis.Teal : Thixis.Accent);
            var flags = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix;
            var line = new Rectangle(left, bounds.Top, Math.Max(1, bounds.Width - left - right), bounds.Height / 2);
            TextRenderer.DrawText(e.Graphics, row.Name, Font, line, Thixis.Ink, flags | TextFormatFlags.EndEllipsis);
            line.Y += line.Height;
            TextRenderer.DrawText(e.Graphics, row.Detail, Font, line, Thixis.Muted, flags | TextFormatFlags.PathEllipsis);
            TextRenderer.DrawText(e.Graphics, row.ReadOnly ? "只读" : "读写", Font,
                new Rectangle(bounds.Right - right, bounds.Top, right, bounds.Height),
                row.ReadOnly ? Thixis.Muted : Thixis.Accent, flags | TextFormatFlags.HorizontalCenter);
            if (Projects.Focused) e.DrawFocusRectangle();
        }
    }
}
