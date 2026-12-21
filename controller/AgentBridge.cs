using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;

namespace LanDesktop.Controller
{
    internal sealed class AgentConnection
    {
        public const string Usage = "LanDesktopAgent.exe --projects [sessions]\n" +
            "LanDesktopAgent.exe --desktop\n" +
            "LanDesktopAgent.exe --desktop sessions\n" +
            "LanDesktopAgent.exe --desktop upload SESSION LOCAL_FILE REMOTE_FILE [--summary REASON] [--verify-sha256] [--expected-sha256 HEX]\n" +
            "LanDesktopAgent.exe --desktop download SESSION REMOTE_FILE LOCAL_FILE [--summary REASON] [--verify-sha256] [--expected-sha256 HEX]\n" +
            "LanDesktopAgent.exe --desktop status SESSION TRANSFER_ID\n" +
            "LOCAL_FILE is an absolute path. REMOTE_FILE is relative to the Host agent folder.\n" +
            "Explain the new version with --summary for the overwrite prompt.\n" +
            "LanDesktopAgent.exe --host IPv4 --user SSH_USER --identity PRIVATE_KEY --known-hosts KNOWN_HOSTS";
        public readonly uint Host;
        private readonly string user, identity, knownHosts;

        public AgentConnection(string[] args)
        {
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            if (args.Length != 8) throw new ArgumentException(Usage);
            for (int i = 0; i < args.Length; i += 2)
            {
                string key = args[i];
                if ((key != "--host" && key != "--user" && key != "--identity" && key != "--known-hosts")
                    || options.ContainsKey(key)) throw new ArgumentException(Usage);
                options.Add(key, args[i + 1]);
            }
            if (!Ipv4.TryParse(options["--host"], out Host) || Ipv4.PrivatePrefix(Host) == 0)
                throw new ArgumentException("Use the private IPv4 address of the assigned host.");
            user = options["--user"];
            if (!Regex.IsMatch(user, @"\A[a-zA-Z0-9_][a-zA-Z0-9_.-]{0,63}\z"))
                throw new ArgumentException("Use the dedicated SSH account name.");
            identity = LocalFile(options["--identity"]);
            knownHosts = LocalFile(options["--known-hosts"]);
        }

        private static string LocalFile(string value)
        {
            // OpenSSH expands tokens in file options. Accept literal, drive-qualified paths only.
            if (!Regex.IsMatch(value, @"\A[A-Za-z]:[\\/]") || value.Substring(2).IndexOf(':') >= 0 ||
                value.IndexOfAny(new[] { '"', '%', '$', '*', '?' }) >= 0 || Array.Exists(value.ToCharArray(), Char.IsControl))
                throw new ArgumentException("Supply absolute local file paths without SSH expansion characters.");
            string path = Path.GetFullPath(value);
            if (!File.Exists(path)) throw new FileNotFoundException("Connection file does not exist: " + path);
            return path.Replace('\\', '/');
        }

        // Encode one argv element for a native Windows process. No command shell is involved.
        internal static string Quote(string value)
        {
            var result = new StringBuilder("\"");
            int backslashes = 0;
            foreach (char ch in value)
            {
                if (ch == '\\') { backslashes++; continue; }
                if (ch == '"') result.Append('\\', backslashes + 1);
                result.Append('\\', backslashes).Append(ch);
                backslashes = 0;
            }
            return result.Append('\\', backslashes * 2).Append('"').ToString();
        }

        public string SshArguments()
        {
            string[] args = {
                "-F", "none", "-T", "-a", "-x", "-p", "22",
                "-o", "BatchMode=yes", "-o", "PreferredAuthentications=publickey",
                "-o", "IdentitiesOnly=yes", "-o", "StrictHostKeyChecking=yes",
                "-o", "GlobalKnownHostsFile=none", "-o", "UserKnownHostsFile=\"" + knownHosts + "\"",
                "-o", "VerifyHostKeyDNS=no", "-o", "UpdateHostKeys=no", "-o", "ClearAllForwardings=yes",
                "-o", "ConnectTimeout=10", "-o", "ServerAliveInterval=15", "-o", "ServerAliveCountMax=2",
                "-i", identity, "-l", user, Ipv4.Format(Host), "lan-desktop-agent"
            };
            return String.Join(" ", Array.ConvertAll(args, Quote));
        }
    }

    internal static class AgentBridge
    {
        internal static int RunStdio(string executable, string arguments)
        {
            // Redirecting one handle makes .NET Framework explicitly pass all three
            // standard handles, including in a detached MCP client. SSH reads and
            // writes the original binary pipes without a StreamWriter or encoding BOM.
            var start = new ProcessStartInfo(executable, arguments) {
                UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true
            };
            using (Process child = Process.Start(start))
            {
                try
                {
                    child.StandardError.BaseStream.CopyTo(Console.OpenStandardError());
                    child.WaitForExit();
                    return child.ExitCode;
                }
                finally
                {
                    if (!child.HasExited) child.Kill();
                }
            }
        }

        private static int Main(string[] args)
        {
            if (args.Length == 1 && args[0] == "--help")
            {
                Console.WriteLine(AgentConnection.Usage + "\nMCP over stdio. See agent/CONNECT.md for the protocol and examples.");
                return 0;
            }
            try
            {
                if (args.Length >= 1 && (args[0] == "--desktop" || args[0] == "--projects"))
                {
                    if (args.Length > 1)
                    {
                        Console.OutputEncoding = new UTF8Encoding(false);
                        DesktopMcp.RunCommand(args);
                        return 0;
                    }
                    DesktopMcp.Serve(Console.OpenStandardInput(), Console.OpenStandardOutput(), args[0] == "--projects");
                    return 0;
                }
                var settings = new AgentConnection(args);
                if (!NetworkSnapshot.Read().CanConnect(settings.Host))
                    throw new InvalidOperationException("The host must be on a directly connected private IPv4 subnet.");
                string ssh = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe");
                if (!File.Exists(ssh)) throw new FileNotFoundException("Install the Windows OpenSSH Client optional feature.");
                return RunStdio(ssh, settings.SshArguments());
            }
            catch (Exception ex)
            {
                if (!(ex is ArgumentException || ex is InvalidOperationException || ex is IOException ||
                      ex is UnauthorizedAccessException || ex is SecurityException ||
                      ex is Win32Exception || ex is NetworkInformationException)) throw;
                Console.Error.WriteLine(ex.Message);
                return 1;
            }
        }
    }
}
