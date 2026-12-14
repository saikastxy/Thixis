using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using LanDesktop.Controller;

internal static class AgentTests
{
    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception("Agent bridge check failed: " + name);
    }

    private static void Reject(string[] args, int index, string value)
    {
        var invalid = (string[])args.Clone();
        invalid[index] = value;
        try { new AgentConnection(invalid); }
        catch (ArgumentException) { return; }
        throw new Exception("Expected invalid connection option: " + value);
    }

    private static void TestConnection(string directory)
    {
        string path = Path.Combine(directory, "测试 known_hosts");
        File.WriteAllText(path, "");
        string[] args = { "--host", "192.168.1.20", "--user", "lanagent", "--identity", path, "--known-hosts", path };
        var connection = new AgentConnection(args);
        Reject(args, 1, "8.8.8.8");
        Reject(args, 1, "example.org");
        Reject(args, 3, "-oProxyCommand=whoami");
        Reject(args, 3, "desk\r\nuser");
        Reject(args, 4, "--host");
        Reject(args, 5, "relative.key");
        Reject(args, 5, @"\\server\share\key");
        Reject(args, 7, @"C:\dir\%h");
        string ssh = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe");
        if (File.Exists(ssh))
        {
            // -G exercises OpenSSH's actual argument/config parsing without a network connection.
            var start = new ProcessStartInfo(ssh, "-G " + connection.SshArguments()) {
                UseShellExecute = false, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8
            };
            using (Process process = Process.Start(start))
            {
                string config = process.StandardOutput.ReadToEnd().Replace("\r\n", "\n");
                process.WaitForExit();
                Check(process.ExitCode == 0, "OpenSSH config parse");
                string normalPath = path.Replace('\\', '/');
                foreach (string line in new[] { "user lanagent", "hostname 192.168.1.20", "port 22", "batchmode yes",
                    "identitiesonly yes", "preferredauthentications publickey", "clearallforwardings yes",
                    "globalknownhostsfile none", "userknownhostsfile " + normalPath, "identityfile " + normalPath })
                    Check(config.Contains(line + "\n"), line);
                Check(config.Contains("stricthostkeychecking true\n") || config.Contains("stricthostkeychecking yes\n"), "pinned host");
            }
        }
    }

    private static void TestStdio(string executable)
    {
        // Exercise an actual long-lived, headless client pipe. Keep stdin open
        // while awaiting each response, including the very first UTF-8 byte.
        var start = new ProcessStartInfo(executable, "--bridge") {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        if (Console.InputEncoding.GetPreamble().Length != 0) Console.InputEncoding = new UTF8Encoding(false);
        using (Process bridge = Process.Start(start))
        {
            try
            {
                Stream output = bridge.StandardOutput.BaseStream;
                foreach (string frame in new[] { "{\"text\":\"断线续接 🌏\"}\n", "{\"id\":2}\n" })
                {
                    byte[] data = Encoding.UTF8.GetBytes(frame);
                    bridge.StandardInput.BaseStream.Write(data, 0, data.Length);
                    bridge.StandardInput.BaseStream.Flush();
                    Task<bool> reply = Task.Factory.StartNew(delegate {
                        foreach (byte expected in data)
                            if (output.ReadByte() != expected) return false;
                        return true;
                    });
                    Check(reply.Wait(5000) && reply.Result, "live UTF-8 frame");
                }
                bridge.StandardInput.Close();
                Check(bridge.WaitForExit(5000) && bridge.ExitCode == 13, "EOF and SSH exit status");
                Check(output.ReadByte() == -1, "stdout EOF");
                Check(bridge.StandardError.ReadToEnd() == "diagnostic", "stderr remains separate");
            }
            finally
            {
                if (!bridge.HasExited) bridge.Kill();
            }
        }
    }

    private static int Main(string[] args)
    {
        string executable = Assembly.GetExecutingAssembly().Location;
        if (args.Length == 1 && args[0] == "--bridge")
            return AgentBridge.RunStdio(executable, "--echo");
        if (args.Length == 1 && args[0] == "--echo")
        {
            Console.OpenStandardInput().CopyTo(Console.OpenStandardOutput());
            Console.Error.Write("diagnostic");
            return 13;
        }
        string dir = Path.Combine(Path.GetTempPath(), "LanDesktop Agent " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try { TestConnection(dir); }
        finally
        {
            File.Delete(Path.Combine(dir, "测试 known_hosts"));
            Directory.Delete(dir, false);
        }

        TestStdio(executable);
        Console.WriteLine("Passed agent bridge checks.");
        return 0;
    }
}
