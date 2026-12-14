using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;
using LanDesktop.Direct;

namespace LanDesktop.Controller
{
    internal static class TerminalLauncher
    {
        public static bool Open(IWin32Window owner, string initialAddress, bool fixedAddress = false)
        {
            using (var dialog = new TerminalPairingDialog(false, initialAddress, fixedAddress))
            {
                if (dialog.ShowDialog(owner) != DialogResult.OK) return false;
                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "LanTerminal.exe");
                string args = "connect-gui" + (dialog.Address.Length == 0 ? "" : " " + dialog.Address);
                try
                {
                    using (Process helper = Process.Start(new ProcessStartInfo(path, args) {
                        UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true }))
                    {
                        try { TerminalPairingDialog.WriteCode(helper, dialog.Code); }
                        finally { helper.StandardInput.Close(); }
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    if (!(ex is Win32Exception || ex is IOException || ex is InvalidOperationException)) throw;
                    MessageBox.Show(owner, "无法打开终端，请确认已解压完整发布包。\r\n" + ex.Message,
                        "远程终端", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return false;
                }
            }
        }
    }
}
