using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Threading;
using System.Windows.Forms;

namespace LanDesktop.Direct
{
    internal sealed class LocalFileBrowser : UserControl
    {
        private sealed class Entry
        {
            public string Name, Path, Type, Modified, Size;
            public bool IsDirectory;
        }

        private readonly ComboBox address = new ComboBox();
        private readonly ListView list = FileTransferWindow.MakeList("本机文件", "名称", "修改日期", "类型", "大小");
        private readonly Button up = FileTransferWindow.MakeButton("上一级");
        private readonly Button reload = FileTransferWindow.MakeButton("刷新");
        private List<Entry> entries = new List<Entry>();
        private string directory;
        private int navigation;
        private bool loading;
        public event Action Changed;
        public event Action<string> Notice;
        public ImageList FileImages { set { list.SmallImageList = value; } }

        public LocalFileBrowser()
        {
            Dock = DockStyle.Fill;
            Margin = Padding.Empty;
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1, Margin = Padding.Empty };
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            var bar = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 3, Margin = Padding.Empty };
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            bar.Controls.Add(up, 0, 0);
            bar.Controls.Add(reload, 1, 0);
            address.Dock = DockStyle.Fill;
            address.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            address.AccessibleName = "本机目录，输入路径后按回车";
            address.IntegralHeight = false;
            address.DropDownHeight = 230;
            if (Thixis.Dark)
                address.HandleCreated += delegate { Thixis.SetWindowTheme(address.Handle, "DarkMode_CFD", null); };
            address.Margin = new Padding(4, 4, 0, 4);
            AddLocation(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
            AddLocation(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
            AddLocation(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            try { foreach (string drive in Directory.GetLogicalDrives()) AddLocation(drive); }
            catch (IOException) { }
            bar.Controls.Add(address, 2, 0);
            layout.Controls.Add(bar, 0, 0);
            list.VirtualMode = true;
            list.RetrieveVirtualItem += delegate(object sender, RetrieveVirtualItemEventArgs e) {
                Entry entry = entries[e.ItemIndex];
                e.Item = new ListViewItem(new[] { entry.Name, entry.Modified, entry.Type, entry.Size });
                e.Item.ImageIndex = entry.IsDirectory ? 0 : 1;
                e.Item.ToolTipText = entry.Path;
            };
            list.SelectedIndexChanged += delegate { NotifyChange(); };
            list.ItemActivate += delegate {
                Entry item = Selected;
                if (item != null && item.IsDirectory) Navigate(item.Path);
            };
            list.ClientSizeChanged += delegate { FileTransferWindow.FitColumns(list, 38, 29, 17, 16); };
            layout.Controls.Add(list, 0, 1);
            Controls.Add(layout);
            up.Click += delegate {
                if (directory != null) Navigate(Path.GetDirectoryName(directory));
            };
            reload.Click += delegate { Navigate(address.Text); };
            address.SelectionChangeCommitted += delegate { Navigate((string)address.SelectedItem); };
            address.TextChanged += delegate { NotifyChange(); };
            address.KeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.KeyCode != Keys.Enter) return;
                e.SuppressKeyPress = true;
                address.DroppedDown = false;
                Navigate(address.Text);
            };
        }

        private void AddLocation(string path)
        {
            if (!String.IsNullOrEmpty(path) && !address.Items.Contains(path)) address.Items.Add(path);
        }

        public void OpenInitialFolder()
        {
            if (address.Items.Count > 0) Navigate((string)address.Items[0]);
        }

        private Entry Selected
        {
            get
            {
                if (CurrentDirectory == null || list.SelectedIndices.Count != 1) return null;
                int index = list.SelectedIndices[0];
                return index >= 0 && index < entries.Count ? entries[index] : null;
            }
        }

        public string CurrentDirectory
        {
            get { return !loading && String.Equals(address.Text, directory, StringComparison.OrdinalIgnoreCase) ? directory : null; }
        }

        public string SelectedFile
        {
            get { Entry item = Selected; return item == null || item.IsDirectory ? null : item.Path; }
        }

        private void NotifyChange() { if (Changed != null) Changed(); }

        private static bool FolderError(Exception ex)
        {
            return ex is IOException || ex is UnauthorizedAccessException || ex is SecurityException ||
                ex is ArgumentException || ex is NotSupportedException;
        }

        private void ShowDirectory(string path, List<Entry> next, string selected)
        {
            bool sameDirectory = String.Equals(path, directory, StringComparison.OrdinalIgnoreCase);
            bool reset = !sameDirectory || entries.Count != next.Count;
            ListViewItem top = sameDirectory && reset ? list.TopItem : null;
            int firstVisible = top == null ? 0 : top.Index;

            // Reset the native scroll position while row zero is still valid.
            // Setting the virtual size to zero alone can leave the viewport past the end.
            if (reset && entries.Count != 0) list.EnsureVisible(0);
            list.BeginUpdate();
            try
            {
                list.SelectedIndices.Clear();
                // Framework 4.8 tries to restore the old TopItem on a size change.
                // Retire all native rows while their original backing entries still exist.
                if (reset) list.VirtualListSize = 0;
                entries = next;
                list.VirtualListSize = entries.Count;
                directory = path;
                if (firstVisible > 0 && entries.Count != 0)
                {
                    // Approach the previous first row from below so it returns to the top.
                    list.EnsureVisible(entries.Count - 1);
                    list.EnsureVisible(Math.Min(firstVisible, entries.Count - 1));
                }
                int index = selected == null ? -1 : entries.FindIndex(x => x.Path == selected);
                if (index >= 0) list.SelectedIndices.Add(index);
            }
            finally { list.EndUpdate(); }
            list.Invalidate();
        }

        public void Navigate(string path)
        {
            if (String.IsNullOrWhiteSpace(path) || IsDisposed) return;
            int request = Interlocked.Increment(ref navigation);
            string previous = directory, selected = SelectedFile;
            loading = true;
            list.Enabled = up.Enabled = false;
            address.Text = path;
            NotifyChange();
            if (Notice != null) Notice("正在读取目录…");
            ThreadPool.QueueUserWorkItem(delegate {
                var next = new List<Entry>();
                string resolved = null, error = null;
                try
                {
                    var folder = new DirectoryInfo(previous == null ? path : Path.Combine(previous, path));
                    resolved = folder.FullName;
                    foreach (FileSystemInfo item in folder.EnumerateFileSystemInfos())
                    {
                        if (request != Volatile.Read(ref navigation)) return;
                        try
                        {
                            if ((item.Attributes & (FileAttributes.System | FileAttributes.Hidden)) != 0) continue;
                            FileInfo file = item as FileInfo;
                            next.Add(new Entry { Name = item.Name, Path = item.FullName, IsDirectory = file == null,
                                Modified = item.LastWriteTime.ToString("yyyy/MM/dd HH:mm"),
                                Type = file == null ? "文件夹" : file.Extension.Length > 1 ? file.Extension.Substring(1) : "文件",
                                Size = file == null ? "—" : FileTransferWindow.FileSize(file.Length) });
                        }
                        catch (Exception ex) { if (!FolderError(ex)) throw; } // An entry can disappear while enumerating.
                    }
                    next.Sort(delegate(Entry a, Entry b) {
                        if (a.IsDirectory != b.IsDirectory) return a.IsDirectory ? -1 : 1;
                        return StringComparer.CurrentCultureIgnoreCase.Compare(a.Name, b.Name);
                    });
                }
                catch (Exception ex) { if (!FolderError(ex)) throw; error = ex.Message; }
                if (request != Volatile.Read(ref navigation)) return;
                try
                {
                    BeginInvoke((MethodInvoker)delegate {
                        if (IsDisposed || request != navigation) return;
                        if (error == null) ShowDirectory(resolved, next, selected);
                        address.Text = directory ?? path;
                        loading = false;
                        list.Enabled = directory != null;
                        up.Enabled = directory != null && Path.GetDirectoryName(directory) != null;
                        NotifyChange();
                        if (Notice != null) Notice(error == null ? "" : "无法打开目录。" + error);
                    });
                }
                catch (InvalidOperationException) { } // Window closed during the read.
            });
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Interlocked.Increment(ref navigation);
            base.Dispose(disposing);
        }
    }

    internal sealed class FileTransferWindow : AcrylicWindow
    {
        private static readonly Color Ink = Thixis.Ink;
        private static readonly string[] SizeUnits = { "B", "KB", "MB", "GB", "TB" };
        private readonly Font headingFont = new Font("Microsoft YaHei UI", 12F, FontStyle.Bold);
        private readonly ImageList icons = new ImageList { ColorDepth = ColorDepth.Depth32Bit, ImageSize = SystemInformation.SmallIconSize };
        private readonly Bitmap folderIcon = ShellIcon(true), documentIcon = ShellIcon(false);
        private readonly FileTransfer files;
        private readonly LocalFileBrowser local = new LocalFileBrowser();
        private readonly ListView remote = MakeList("对方发来的文件", "文件名", "状态", "大小");
        private readonly ListView jobs = MakeList("传输列表", "文件名", "方向", "状态", "大小", "本机路径");
        private readonly Button send = MakeButton("发送 →"), receive = MakeButton("← 接收");
        private readonly Button decline = MakeButton("拒收"), cancel = MakeButton("取消任务"), clear = MakeButton("清除已结束任务");
        private readonly TextBox saveName = new TextBox { Dock = DockStyle.Fill, MaxLength = 255, AccessibleName = "保存文件名" };
        private readonly Label notice = new Label { Dock = DockStyle.Fill, AutoEllipsis = true, UseMnemonic = false,
            TextAlign = ContentAlignment.MiddleLeft, ForeColor = Thixis.Dark ? Color.FromArgb(255, 194, 134) : Color.FromArgb(151, 67, 28) };
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 200 };
        private FileOffer shownOffer;
        private Guid lastFinishedReceive;

        public FileTransferWindow(FileTransfer session, string peer)
        {
            files = session;
            Text = "文件传输";
            Font = new Font("Microsoft YaHei UI", 9F);
            ForeColor = Ink;
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
            StartPosition = FormStartPosition.Manual;
            MinimizeBox = true;
            icons.Images.Add(folderIcon);
            icons.Images.Add(documentIcon);
            local.FileImages = remote.SmallImageList = jobs.SmallImageList = icons;
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16, 10, 16, 8),
                RowCount = 4, ColumnCount = 2 };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 62));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 38));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 25));
            Controls.Add(layout);

            var left = Pane(layout, 0, "本机　" + Environment.MachineName, send);
            left.Controls.Add(local, 0, 1);
            var right = Pane(layout, 1, "对方　" + peer, receive, decline);
            var inbox = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = Padding.Empty };
            inbox.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            inbox.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            inbox.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            inbox.Controls.Add(new Label { Text = "对方发来的文件", AutoSize = true, Margin = new Padding(0, 8, 0, 8) }, 0, 0);
            inbox.Controls.Add(remote, 0, 1);
            var destination = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, Margin = Padding.Empty };
            destination.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            destination.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            destination.Controls.Add(new Label { Text = "保存到左侧目录", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
            destination.Controls.Add(saveName, 1, 0);
            inbox.Controls.Add(destination, 0, 2);
            right.Controls.Add(inbox, 0, 1);
            var tasksBar = Header("传输列表", cancel, clear);
            tasksBar.Padding = new Padding(0, 6, 0, 1);
            layout.Controls.Add(tasksBar, 0, 1);
            layout.SetColumnSpan(tasksBar, 2);
            layout.Controls.Add(jobs, 0, 2);
            layout.SetColumnSpan(jobs, 2);
            layout.Controls.Add(notice, 0, 3);
            layout.SetColumnSpan(notice, 2);

            local.Notice += SetNotice;
            local.Changed += UpdateButtons;
            remote.SelectedIndexChanged += delegate { UpdateButtons(); };
            jobs.SelectedIndexChanged += delegate { UpdateButtons(); };
            saveName.TextChanged += delegate { UpdateButtons(); };
            send.Click += delegate { SendFile(); };
            receive.Click += delegate { AcceptFile(); };
            decline.Click += delegate { if (shownOffer != null) files.Decline(shownOffer.Id); RefreshTransfers(); };
            cancel.Click += delegate { CancelSelected(); };
            clear.Click += delegate { files.ClearHistory(); RefreshTransfers(); };
            remote.ClientSizeChanged += delegate { FitColumns(remote, 48, 32, 20); };
            jobs.ClientSizeChanged += delegate { FitColumns(jobs, 25, 8, 22, 12, 33); };
            timer.Tick += delegate { RefreshTransfers(); };
            Shown += delegate { local.OpenInitialFolder(); RefreshTransfers(); timer.Start(); };
        }

        public void Present(Form owner, bool onSharedScreen)
        {
            Rectangle work = (onSharedScreen ? Screen.PrimaryScreen : Screen.FromControl(owner)).WorkingArea;
            if (!Visible)
            {
                MinimumSize = new Size(Math.Min(690, work.Width), Math.Min(425, work.Height));
                Size = new Size(Math.Min(1000, work.Width), Math.Min(640, work.Height));
                CenterOn(work);
                Show(owner);
            }
            else
            {
                if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                if (onSharedScreen && !work.IntersectsWith(Bounds)) CenterOn(work);
                Activate();
            }
        }

        private void CenterOn(Rectangle work)
        {
            Location = new Point(work.Left + Math.Max(0, (work.Width - Width) / 2),
                work.Top + Math.Max(0, (work.Height - Height) / 2));
        }

        internal static Button MakeButton(string caption)
        {
            return new AcrylicButton { Text = caption, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Anchor = AnchorStyles.Left, Padding = new Padding(5, 1, 5, 1), Margin = new Padding(2) };
        }

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr window, int msg, IntPtr wParam, IntPtr lParam);

        internal static ListView MakeList(string name, params string[] columns)
        {
            var list = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true,
                MultiSelect = false, HideSelection = false, ShowItemToolTips = true, AccessibleName = name,
                HeaderStyle = ColumnHeaderStyle.Nonclickable, BorderStyle = BorderStyle.None, Margin = Padding.Empty };
            foreach (string column in columns) list.Columns.Add(column);
            if (Thixis.Dark)
            {
                // Keep native list selection, file icons and virtual rows. The
                // header's own window also paints the space past the last column.
                list.HandleCreated += delegate {
                    IntPtr header = SendMessage(list.Handle, 0x101F, IntPtr.Zero, IntPtr.Zero); // LVM_GETHEADER
                    if (header != IntPtr.Zero) Thixis.SetWindowTheme(header, "DarkMode_ItemsView", null);
                };
                list.OwnerDraw = true;
                list.DrawItem += delegate(object sender, DrawListViewItemEventArgs e) { e.DrawDefault = true; };
                list.DrawSubItem += delegate(object sender, DrawListViewSubItemEventArgs e) { e.DrawDefault = true; };
                list.DrawColumnHeader += delegate(object sender, DrawListViewColumnHeaderEventArgs e) {
                    using (var fill = new SolidBrush(Color.FromArgb(40, 60, 64)))
                        e.Graphics.FillRectangle(fill, e.Bounds);
                    using (var line = new Pen(Thixis.Line))
                        e.Graphics.DrawLine(line, e.Bounds.Right - 1, e.Bounds.Top, e.Bounds.Right - 1, e.Bounds.Bottom);
                    TextRenderer.DrawText(e.Graphics, e.Header.Text, list.Font, Rectangle.Inflate(e.Bounds, -4, 0), Ink,
                        TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
                };
            }
            return list;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ShellFileInfo
        {
            public IntPtr Icon;
            public int Index;
            public uint Attributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
        }
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SHGetFileInfo(string path, uint attributes, out ShellFileInfo info, uint size, uint flags);
        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr icon);

        private static Bitmap ShellIcon(bool directory)
        {
            ShellFileInfo info;
            // SHGFI_ICON | SMALLICON | USEFILEATTRIBUTES obtains stock images without opening any user file.
            if (SHGetFileInfo(directory ? "folder" : "document", directory ? 0x10u : 0x80u, out info,
                (uint)Marshal.SizeOf(typeof(ShellFileInfo)), 0x111) == IntPtr.Zero || info.Icon == IntPtr.Zero)
                return SystemIcons.Application.ToBitmap();
            try { using (Icon icon = Icon.FromHandle(info.Icon)) return icon.ToBitmap(); }
            finally { DestroyIcon(info.Icon); }
        }

        internal static void FitColumns(ListView list, params int[] percentages)
        {
            int width = Math.Max(0, list.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 2);
            for (int i = 0; i < percentages.Length; i++) list.Columns[i].Width = width * percentages[i] / 100;
        }

        private TableLayoutPanel Header(string title, params Button[] actions)
        {
            var row = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = actions.Length + 1,
                Margin = Padding.Empty };
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            var heading = new Label { Text = title, TextAlign = ContentAlignment.MiddleLeft, Dock = DockStyle.Fill,
                ForeColor = Ink, AutoEllipsis = true, UseMnemonic = false, Margin = Padding.Empty };
            heading.Font = headingFont;
            row.Controls.Add(heading, 0, 0);
            for (int i = 0; i < actions.Length; i++)
            {
                row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                row.Controls.Add(actions[i], i + 1, 0);
            }
            return row;
        }

        private TableLayoutPanel Pane(TableLayoutPanel parent, int column, string title, params Button[] actions)
        {
            var pane = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1,
                Padding = new Padding(8), Margin = column == 0 ? new Padding(0, 0, 5, 0) : new Padding(5, 0, 0, 0) };
            pane.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            pane.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            ((AcrylicButton)actions[0]).Primary = true;
            var header = Header(title, actions);
            pane.Controls.Add(header, 0, 0);
            parent.Controls.Add(pane, column, 0);
            return pane;
        }

        internal static string FileSize(long size)
        {
            double value = size;
            int unit = 0;
            while (value >= 1024 && unit < SizeUnits.Length - 1) { value /= 1024; unit++; }
            return value.ToString("0.##", CultureInfo.CurrentCulture) + " " + SizeUnits[unit];
        }

        private void SetNotice(string message) { notice.Text = message; }

        private void SendFile()
        {
            string source = local.SelectedFile;
            if (source == null) return;
            try { files.Send(source); SetNotice(""); }
            catch (Exception ex) { SetNotice(ex.Message); }
            RefreshTransfers();
        }

        private void AcceptFile()
        {
            FileOffer offer = shownOffer;
            string folder = local.CurrentDirectory;
            if (offer == null || folder == null || !OfferSelected()) return;
            try
            {
                FileTransfer.ValidateName(saveName.Text);
                files.Accept(offer.Id, Path.Combine(folder, saveName.Text));
                SetNotice("");
            }
            catch (Exception ex) { SetNotice(ex.Message); saveName.Focus(); saveName.SelectAll(); }
            RefreshTransfers();
        }

        private static FileTransferEntry Selection(ListView list)
        {
            return list.SelectedItems.Count == 0 ? null : list.SelectedItems[0].Tag as FileTransferEntry;
        }

        private bool OfferSelected()
        {
            FileTransferEntry selected = Selection(remote);
            return shownOffer != null && selected != null && selected.File.Id == shownOffer.Id;
        }

        private void CancelSelected()
        {
            FileTransferEntry selected = Selection(jobs);
            if (selected == null || !selected.CanCancel) return;
            if (selected.Outgoing) files.CancelSend(selected.File.Id);
            else if (selected.LocalPath == null) files.Decline(selected.File.Id);
            else files.CancelReceive(selected.File.Id);
            RefreshTransfers();
        }

        private void UpdateButtons()
        {
            send.Enabled = files.CanSend && local.SelectedFile != null;
            bool pending = OfferSelected();
            saveName.Enabled = decline.Enabled = pending;
            receive.Enabled = pending && local.CurrentDirectory != null && saveName.TextLength != 0;
            FileTransferEntry selected = Selection(jobs);
            cancel.Enabled = selected != null && selected.CanCancel;
        }

        private static void SyncRows(ListView list, List<FileTransferEntry> entries, bool peerOnly)
        {
            bool rebuild = list.Items.Count != entries.Count;
            for (int i = 0; !rebuild && i < entries.Count; i++)
                rebuild = ((FileTransferEntry)list.Items[i].Tag).File.Id != entries[i].File.Id;
            if (!rebuild)
            {
                for (int i = 0; i < entries.Count; i++)
                {
                    ListViewItem row = list.Items[i];
                    FileTransferEntry entry = entries[i];
                    row.Tag = entry;
                    var state = row.SubItems[peerOnly ? 1 : 2];
                    if (state.Text != entry.Status)
                    {
                        state.Text = entry.Status;
                        row.ToolTipText = entry.File.Name + "　" + entry.Status;
                    }
                    if (!peerOnly && row.SubItems[4].Text != (entry.LocalPath ?? "—"))
                        row.SubItems[4].Text = entry.LocalPath ?? "—";
                }
                return;
            }
            FileTransferEntry selected = Selection(list);
            list.BeginUpdate();
            try
            {
                list.Items.Clear();
                foreach (FileTransferEntry entry in entries)
                {
                    string size = FileSize(entry.File.Length);
                    string[] values = peerOnly ? new[] { entry.File.Name, entry.Status, size } :
                        new[] { entry.File.Name, entry.Outgoing ? "发送" : "接收", entry.Status, size, entry.LocalPath ?? "—" };
                    var row = new ListViewItem(values) { ImageIndex = 1, Tag = entry, ToolTipText = entry.File.Name + "　" + entry.Status };
                    list.Items.Add(row);
                    if (selected != null && entry.File.Id == selected.File.Id) row.Selected = true;
                }
            }
            finally { list.EndUpdate(); }
        }

        internal void RefreshTransfers()
        {
            var all = new List<FileTransferEntry>(files.Entries());
            var inbox = all.FindAll(x => !x.Outgoing);
            FileTransferEntry pending = inbox.Find(x => !x.Finished && x.LocalPath == null);
            FileOffer offer = pending == null ? null : pending.File;
            SyncRows(jobs, all, false);
            SyncRows(remote, inbox, true);
            if (shownOffer != offer)
            {
                shownOffer = offer;
                saveName.Text = offer == null ? "" : offer.Name;
                if (offer != null)
                {
                    int index = inbox.IndexOf(pending);
                    remote.Items[index].Selected = true;
                    remote.Items[index].EnsureVisible();
                }
            }
            clear.Enabled = all.Exists(x => x.Finished);
            UpdateButtons();
            FileTransferEntry finished = inbox.Find(x => x.Finished && x.LocalPath != null);
            if (finished != null && finished.File.Id != lastFinishedReceive)
            {
                lastFinishedReceive = finished.File.Id;
                if (String.Equals(Path.GetDirectoryName(finished.LocalPath), local.CurrentDirectory, StringComparison.OrdinalIgnoreCase))
                    local.Navigate(local.CurrentDirectory);
            }
        }

        protected override bool ProcessCmdKey(ref Message message, Keys keys)
        {
            if (keys == Keys.Escape && !(ActiveControl is ComboBox)) { Close(); return true; }
            return base.ProcessCmdKey(ref message, keys);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) timer.Dispose();
            base.Dispose(disposing);
            if (disposing) { icons.Dispose(); folderIcon.Dispose(); documentIcon.Dispose(); headingFont.Dispose(); }
        }
    }
}
