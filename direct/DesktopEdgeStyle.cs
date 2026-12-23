using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

namespace LanDesktop.Direct
{
    // The Host assigns a slot for the lifetime of a connection. Never derive a
    // color from join order, input priority, the local theme or the IP address.
    internal sealed class DesktopEdgeStyle
    {
        private static readonly Color[] Palette = {
            Art.DarkTeal, Color.FromArgb(172, 140, 255), Color.FromArgb(255, 179, 71), Color.FromArgb(244, 117, 165)
        };
        private static readonly Color[] AgentPalette = {
            Color.FromArgb(67, 186, 255), Color.FromArgb(218, 133, 255),
            Color.FromArgb(255, 216, 80), Color.FromArgb(255, 116, 96)
        };
        private static readonly string[] Names = { "青绿", "紫色", "橙色", "粉色" };
        private static readonly string[] AgentNames = { "天蓝", "浅紫", "金黄", "珊瑚红" };
        public readonly Color[] Colors;
        public readonly int Dotted;

        public DesktopEdgeStyle(DesktopPresence state)
        {
            var colors = new List<Color>();
            for (int i = 0; i < Palette.Length; i++)
            {
                int bit = 1 << i;
                if ((state.Manual & bit) != 0) colors.Add(Palette[i]);
                if ((state.Agents & bit) == 0) continue;
                Dotted |= 1 << colors.Count;
                colors.Add(AgentPalette[i]);
            }
            Colors = colors.ToArray();
        }

        public static double Turns { get { return Stopwatch.GetTimestamp() / (18.0 * Stopwatch.Frequency) % 1; } }

        public static int Count(int mask)
        {
            int count = 0;
            while (mask != 0) { mask &= mask - 1; count++; }
            return count;
        }

        public static string Activity(DesktopPresence state, int bit)
        {
            bool manual = (state.Manual & bit) != 0;
            if ((state.Agents & bit) != 0) return manual ? "手动 + Agent" : "Agent 作业中";
            return manual ? "手动操作中" : "已连接";
        }

        public static string Describe(DesktopPresence state)
        {
            var lines = new List<string>();
            for (int i = 0; i < Palette.Length; i++)
            {
                int bit = 1 << i;
                if ((state.Connected & bit) == 0) continue;
                string who = state.Addresses != null ? "　" + state.Addresses[i] : state.Self == bit ? "（我）" : "";
                string agent = (state.Agents & bit) != 0 ? "（" + AgentNames[i] + "点阵）" : "";
                lines.Add((i + 1) + " 号 · " + Names[i] + who + "　" + Activity(state, bit) + agent);
            }
            return String.Join("\n", lines);
        }

        // The host uses up to two rows of two entries. Viewers see the same
        // numbers without addresses. A ring marks human input, a diamond the Agent.
        public static void DrawMembers(Graphics g, DesktopPresence state, float left, float cy, float size,
            float column = 0)
        {
            bool roster = column > 0;
            int count = Count(state.Connected), index = 0;
            float scale = size / 22f;
            using (var font = new Font("Segoe UI", size * .57f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var address = roster ? new Font("Segoe UI", size * .60f, FontStyle.Bold, GraphicsUnit.Pixel) : null)
            using (var label = roster ? new Font("Microsoft YaHei UI", size * .53f, GraphicsUnit.Pixel) : null)
            using (var brush = new SolidBrush(Thixis.Canvas))
            using (var pen = new Pen(Thixis.Canvas, Math.Max(1, size / 16)))
            {
                for (int i = 0; i < Palette.Length; i++)
                {
                    int bit = 1 << i;
                    if ((state.Connected & bit) == 0) continue;
                    bool active = (state.Manual & bit) != 0;
                    Color accent = Palette[i];
                    float x = left + size * .5f + (roster ? (index % 2) * column : index * size * 1.5f);
                    float y = cy + (roster && count > 2 ? (index < 2 ? -20 : 20) * scale : 0);
                    index++;
                    RectangleF disc = new RectangleF(x - size * .5f, y - size * .5f, size, size);
                    brush.Color = active ? accent : Art.Mix(Thixis.Canvas, accent, Thixis.Dark ? .22f : .18f);
                    g.FillEllipse(brush, disc);
                    pen.Color = Thixis.Dark ? accent : Art.Mix(accent, Color.Black, .22f);
                    float inset = active ? size * .11f : 0;
                    g.DrawEllipse(pen, RectangleF.Inflate(disc, inset, inset));
                    TextRenderer.DrawText(g, (i + 1).ToString(), font, Rectangle.Round(disc),
                        active ? Art.Ink : Thixis.Ink, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                        TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
                    if ((state.Agents & bit) != 0)
                    {
                        float dx = x + .43f * size, dy = y - .43f * size, r = .25f * size;
                        PointF[] diamond = { new PointF(dx, dy - r), new PointF(dx + r, dy),
                            new PointF(dx, dy + r), new PointF(dx - r, dy) };
                        pen.Color = Thixis.Canvas;
                        brush.Color = AgentPalette[i];
                        g.FillPolygon(brush, diamond);
                        g.DrawPolygon(pen, diamond);
                    }
                    if (!roster) continue;
                    var line = Rectangle.Round(new RectangleF(x + 22 * scale, y - 17 * scale,
                        column - 38 * scale, 17 * scale));
                    const TextFormatFlags flags = TextFormatFlags.Left | TextFormatFlags.NoPadding |
                        TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter |
                        TextFormatFlags.EndEllipsis;
                    TextRenderer.DrawText(g, state.Addresses[i], address, line, Thixis.Ink, flags);
                    line.Offset(0, line.Height);
                    Color ink = (state.Agents & bit) != 0 ? AgentPalette[i] : accent;
                    if (!Thixis.Dark) ink = Art.Mix(ink, Color.Black, .49f);
                    if ((state.Active & bit) == 0) ink = Thixis.Muted;
                    TextRenderer.DrawText(g, Activity(state, bit), label, line,
                        SystemInformation.HighContrast ? SystemColors.WindowText : ink, flags);
                }
            }
        }
    }
}
