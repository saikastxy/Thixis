using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using LanDesktop.Direct;

namespace LanDesktop.Controller
{
    // Owned by one viewer. Its existing UI timer drives polling, even when the
    // remote desktop is idle. No history or timer survives closing this window.
    internal sealed class PerformanceWindow : AcrylicWindow
    {
        private const int PollMs = 2000, TimeoutMs = 6000;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly Func<int> request;
        private readonly UsageChart cpu = new UsageChart("CPU"), memory = new UsageChart("内存");
        private readonly Panel gpuArea = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Margin = Padding.Empty };
        private readonly List<UsageChart> gpuCharts = new List<UsageChart>();
        private readonly TableLayoutPanel layout = Thixis.Row(-128, 100);
        private readonly Label noGpu = new Label { Text = "GPU · 正在采样…", Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft, ForeColor = Thixis.Muted };
        private readonly Label status, ram, disk, receive, send, uptime;
        private long lastPoll = -TimeoutMs, lastUpdate;
        private int waitingFor;
        private bool stale;

        public PerformanceWindow(string target, Func<int> requestSample)
        {
            request = requestSample;
            Text = "被控端性能 · " + target;
            Font = new Font("Microsoft YaHei UI", 10F);
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = MaximizeBox = ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            ClientSize = new Size(426, 382);

            layout.Padding = new Padding(24, 18, 24, 18);
            layout.RowCount = 8;
            layout.RowStyles.Clear();
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 114));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
            for (int i = 0; i < 5; i++) layout.RowStyles.Add(new RowStyle(SizeType.Percent, 20));
            status = AddRow(layout, 0, "使用率 · 近 60 秒");
            status.ForeColor = Thixis.Muted;
            status.Text = "正在采样…";
            var graphs = Thixis.Row(50, 50);
            cpu.Margin = new Padding(0, 5, 11, 14);
            memory.Margin = new Padding(11, 5, 0, 14);
            graphs.Controls.Add(cpu, 0, 0);
            graphs.Controls.Add(memory, 1, 0);
            layout.Controls.Add(graphs, 0, 1);
            layout.SetColumnSpan(graphs, 2);
            gpuArea.Controls.Add(noGpu);
            layout.Controls.Add(gpuArea, 0, 2);
            layout.SetColumnSpan(gpuArea, 2);
            ram = AddRow(layout, 3, "已用内存 / 总量");
            disk = AddRow(layout, 4, "系统盘可用 / 总量");
            receive = AddRow(layout, 5, "网卡接收");
            send = AddRow(layout, 6, "网卡发送");
            uptime = AddRow(layout, 7, "系统运行时间");
            Controls.Add(layout);
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            if (Owner == null) return;
            Rectangle work = Screen.FromControl(Owner).WorkingArea;
            Point corner = Owner.PointToScreen(new Point(16, 16));
            Location = new Point(Math.Max(work.Left, Math.Min(corner.X, work.Right - Width)),
                Math.Max(work.Top, Math.Min(corner.Y, work.Bottom - Height)));
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData != Keys.Escape) return base.ProcessCmdKey(ref msg, keyData);
            Close();
            return true;
        }

        private static Label AddRow(TableLayoutPanel layout, int row, string name)
        {
            var caption = new Label { Text = name, ForeColor = Thixis.Muted, Dock = DockStyle.Fill,
                Margin = Padding.Empty, TextAlign = ContentAlignment.MiddleLeft };
            var value = new Label { Text = "—", Dock = DockStyle.Fill, Margin = Padding.Empty,
                TextAlign = ContentAlignment.MiddleRight, AutoEllipsis = true, UseMnemonic = false };
            layout.Controls.Add(caption, 0, row);
            layout.Controls.Add(value, 1, row);
            return value;
        }

        private static string Capacity(long amount, long total)
        {
            return total <= 0 ? "—" : FileTransferWindow.FileSize(amount) + " / " + FileTransferWindow.FileSize(total);
        }

        private static string Rate(long value)
        {
            return value < 0 ? "—" : FileTransferWindow.FileSize(value) + "/s";
        }

        private static string Duration(long seconds)
        {
            if (seconds < 0) return "—";
            string days = seconds < 86400 ? "" : (seconds / 86400) + " 天 ";
            return days + String.Format("{0:00}:{1:00}:{2:00}", seconds / 3600 % 24, seconds / 60 % 60, seconds % 60);
        }

        private void ShowGpus(GpuSample[] gpus, long now)
        {
            noGpu.Text = now < TimeoutMs ? "GPU · 等待显卡数据…" : "GPU · 暂无可用的性能数据";
            if (gpuCharts.Count != gpus.Length)
            {
                int scale = DeviceDpi;
                int rowHeight = 104 * scale / 96;
                Rectangle work = Screen.FromControl(this).WorkingArea;
                int baseHeight = ClientSize.Height - (int)layout.RowStyles[2].Height;
                int desired = gpus.Length == 0 ? 36 * scale / 96 : Math.Min(2, gpus.Length) * rowHeight;
                int available = work.Height - (Height - ClientSize.Height) - baseHeight;
                int areaHeight = Math.Min(desired, Math.Max(rowHeight, available));
                SuspendLayout();
                foreach (UsageChart chart in gpuCharts) chart.Dispose();
                gpuCharts.Clear();
                noGpu.Visible = gpus.Length == 0;
                for (int i = 0; i < gpus.Length; i++)
                {
                    var chart = new UsageChart("") { Dock = DockStyle.Top, Height = rowHeight };
                    gpuCharts.Add(chart);
                    gpuArea.Controls.Add(chart);
                    chart.BringToFront();
                }
                layout.RowStyles[2].Height = areaHeight;
                Height += baseHeight + areaHeight - ClientSize.Height;
                Top = Math.Max(work.Top, Math.Min(Top, work.Bottom - Height));
                ResumeLayout(true);
            }
            for (int i = 0; i < gpus.Length; i++) gpuCharts[i].AddGpu(now, gpus[i]);
        }

        public void Tick(PerformanceSample sample) { Tick(sample, clock.ElapsedMilliseconds); }

        internal void Tick(PerformanceSample sample, long now)
        {
            // Accept only a fresh reply to this window's outstanding request.
            // A delayed reply from a previous window must not revive old values.
            if (sample != null && waitingFor != 0 && sample.RequestId == waitingFor && now - lastPoll < TimeoutMs)
            {
                waitingFor = 0;
                lastUpdate = now;
                stale = false;
                status.Text = DateTime.Now.ToString("HH:mm:ss") + " 更新";
                cpu.Add(now, sample.CpuPercent);
                long used = sample.TotalMemory - sample.AvailableMemory;
                memory.Add(now, sample.TotalMemory <= 0 ? -1 : (int)Math.Round(100.0 * used / sample.TotalMemory));
                ShowGpus(sample.Gpus, now);
                ram.Text = Capacity(used, sample.TotalMemory);
                disk.Text = Capacity(sample.FreeDisk, sample.TotalDisk);
                receive.Text = Rate(sample.ReceiveBytesPerSecond);
                send.Text = Rate(sample.SendBytesPerSecond);
                uptime.Text = Duration(sample.UptimeSeconds);
            }
            if (!stale && now - lastUpdate >= TimeoutMs)
            {
                stale = true;
                status.Text = "更新超时，正在重试…";
                noGpu.Text = "GPU · 等待更新…";
                cpu.Add(now, -1);
                memory.Add(now, -1);
                foreach (UsageChart gpu in gpuCharts) gpu.AddGpu(now, null);
                ram.Text = disk.Text = receive.Text = send.Text = uptime.Text = "—";
            }
            if (now - lastPoll >= (waitingFor == 0 ? PollMs : TimeoutMs))
            {
                lastPoll = now;
                waitingFor = request();
            }
        }

        private sealed class UsageChart : Control
        {
            private const int HistoryMs = 60000;
            private readonly List<KeyValuePair<long, int>> points = new List<KeyValuePair<long, int>>();
            private string value = "—";
            private string dedicated, shared;

            public UsageChart(string caption)
            {
                Text = caption;
                Dock = DockStyle.Fill;
                DoubleBuffered = ResizeRedraw = true;
                BackColor = Thixis.Card;
                AccessibleRole = AccessibleRole.Chart;
                AccessibleName = caption + " 使用率";
            }

            public void AddGpu(long now, GpuSample gpu)
            {
                if (gpu != null && Text != "GPU · " + gpu.Name)
                {
                    Text = "GPU · " + gpu.Name;
                    points.Clear();
                }
                dedicated = "专用显存  " + (gpu == null || gpu.DedicatedUsed < 0 ? "—" :
                    FileTransferWindow.FileSize(gpu.DedicatedUsed));
                if (gpu != null && gpu.DedicatedTotal > 0) dedicated += " / " + FileTransferWindow.FileSize(gpu.DedicatedTotal);
                shared = "共享  " + (gpu == null || gpu.SharedUsed < 0 ? "—" : FileTransferWindow.FileSize(gpu.SharedUsed));
                Add(now, gpu == null ? -1 : gpu.Percent);
                AccessibleName += "，" + dedicated + "，" + shared;
            }

            public void Add(long now, int percent)
            {
                points.RemoveAll(p => now - p.Key > HistoryMs);
                points.Add(new KeyValuePair<long, int>(now, percent));
                value = percent < 0 ? "—" : percent + "%";
                AccessibleName = Text + " 使用率 " + value;
                Invalidate();
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                float scale = g.DpiX / 96f;
                var title = new Rectangle(0, 0, Width, (int)(37 * scale));
                const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.VerticalCenter |
                    TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;
                var caption = new Rectangle(0, 0, Width - (int)(78 * scale), title.Height);
                TextRenderer.DrawText(g, Text, Font, caption, Thixis.Ink, flags);
                using (var number = new Font("Segoe UI", 17, FontStyle.Bold))
                    TextRenderer.DrawText(g, value, number, title, Thixis.Ink, flags | TextFormatFlags.Right);

                float pad = 3 * scale, top = title.Bottom + pad, bottom = Height - pad;
                if (dedicated != null)
                {
                    bottom -= 34 * scale;
                    var info = new Rectangle(0, (int)(bottom + pad), Width, (int)(29 * scale));
                    int split = Width * 2 / 3;
                    using (var detail = new Font(Font.FontFamily, 9))
                    {
                        TextRenderer.DrawText(g, dedicated, detail, new Rectangle(0, info.Y, split, info.Height),
                            Thixis.Muted, flags);
                        TextRenderer.DrawText(g, shared, detail, new Rectangle(split, info.Y, Width - split, info.Height),
                            Thixis.Muted, flags | TextFormatFlags.Right);
                    }
                }
                if (bottom <= top || Width < 2 * pad) return;
                for (int i = 0; i <= 2; i++)
                    Thixis.DotMatrix(g, 0, Width, top + i * (bottom - top) / 2, 1, scale);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var dot = new SolidBrush(Thixis.Teal))
                using (var ink = new Pen(Thixis.Accent, 2 * scale) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                using (var fill = new SolidBrush(Color.FromArgb(25, Thixis.Accent)))
                {
                    PointF? previous = null;
                    foreach (var point in points)
                    {
                        if (point.Value < 0) { previous = null; continue; }
                        long age = points[points.Count - 1].Key - point.Key;
                        var current = new PointF(Width - pad - age * (Width - 2 * pad) / HistoryMs,
                            bottom - (bottom - top) * point.Value / 100);
                        if (previous.HasValue)
                        {
                            PointF last = previous.Value;
                            g.FillPolygon(fill, new[] { last, current, new PointF(current.X, bottom), new PointF(last.X, bottom) });
                            g.DrawLine(ink, last, current);
                        }
                        previous = current;
                    }
                    if (previous.HasValue)
                        g.FillEllipse(dot, previous.Value.X - pad, previous.Value.Y - pad, 2 * pad, 2 * pad);
                }
            }
        }
    }
}
