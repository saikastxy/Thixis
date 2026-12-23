using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LanDesktop.Direct;

// Run this executable as its own fixture helper. No listener or shell is opened.
internal static class SharedTerminalHostTests
{
    private const string Local = "127.0.0.1";
    private const string TraceVariable = "THIXIS_TEST_TERMINAL_TRACE";
    private static readonly string Executable = typeof(SharedTerminalHostTests).Assembly.Location;
    private static string Trace { get { return Environment.GetEnvironmentVariable(TraceVariable); } }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception(name);
    }

    private static string Code(int number)
    {
        byte[] key = new byte[32];
        key[0] = (byte)number;
        return Convert.ToBase64String(key);
    }

    private static void Fixture(string[] args)
    {
        if (args.Length != 2 || args[0] != "host-shared" || args[1] != Local) return;
        var active = new Dictionary<string, int>();
        File.AppendAllText(Trace, "S");
        Console.Error.WriteLine(new string('x', 65536)); // Verify stderr is drained before readiness.
        Console.WriteLine("LISTENING");
        string line;
        while ((line = Console.ReadLine()) != null)
        {
            string[] fields = line.Split(' ');
            Guid id;
            if (fields.Length < 2 || !Guid.TryParseExact(fields[1], "N", out id)) return;
            string tag = fields[1];
            if (fields[0] == "ADD" && fields.Length == 4 && fields[2] == "127.0.0.2")
            {
                int number = Convert.FromBase64String(fields[3])[0];
                if (number == 10) { Console.WriteLine("ERROR " + tag); continue; }
                active.Add(tag, number);
                File.AppendAllText(Trace, "+");
                if (number == 11) { Console.WriteLine("READY " + Guid.NewGuid().ToString("N")); continue; }
                Console.WriteLine("READY " + tag);
                if (number == 12) return;
            }
            else if (fields[0] == "REMOVE" && fields.Length == 2 && active.ContainsKey(tag))
            {
                if (active[tag] == 13) { Console.WriteLine("ERROR " + tag); continue; }
                active.Remove(tag);
                File.AppendAllText(Trace, "-");
                Console.WriteLine("REMOVED " + tag);
            }
            else return;
        }
        File.AppendAllText(Trace, "E");
    }

    private static SharedTerminalHost.Lease Open(int number)
    {
        return SharedTerminalHost.Attach(Executable, Local, "127.0.0.2", Code(number));
    }

    private static void Refused(int number)
    {
        try { using (Open(number)) { } }
        catch (IOException) { return; }
        throw new Exception("Unexpected authorization success");
    }

    private static void ConcurrentViewers()
    {
        var leases = new SharedTerminalHost.Lease[4];
        try
        {
            Parallel.For(0, leases.Length, i => leases[i] = Open(i));
            Check(File.ReadAllText(Trace) == "S++++", "four same-IP grants share one listener");
            Refused(10);
            Parallel.ForEach(leases.Take(3), lease => { lease.Dispose(); lease.Dispose(); });
            Check(File.ReadAllText(Trace) == "S++++---" && !leases[3].Exited.IsCompleted,
                "independent revocations and rejected ADD preserve the remaining grant");
        }
        finally { foreach (var lease in leases) if (lease != null) lease.Dispose(); }
        Check(File.ReadAllText(Trace) == "S++++---E", "last release closes stdin and waits for exit");
        using (var replacement = Open(4))
        {
            foreach (var lease in leases) lease.Dispose();
            Check(!replacement.Exited.IsCompleted, "stale releases cannot stop a replacement helper");
        }
        Check(File.ReadAllText(Trace) == "S++++---ES+E", "immediate reconnect starts a fresh listener");
    }

    private static void Failures()
    {
        using (var a = Open(1))
        {
            Refused(11);
            Check(a.Exited.Wait(5000), "mismatched acknowledgement fails closed");
        }
        using (var a = Open(1))
        using (var b = Open(12))
            Check(a.Exited.Wait(5000) && b.Exited.Wait(5000), "idle helper crash invalidates every grant");
        using (var a = Open(1))
        {
            using (Open(13)) { }
            Check(a.Exited.Wait(5000), "failed REMOVE stops the helper");
        }
        using (var a = Open(1)) Check(!a.Exited.IsCompleted, "reconnect after failure");
    }

    public static void Main(string[] args)
    {
        if (args.Length > 0) { Fixture(args); return; }
        string trace = Path.GetTempFileName();
        Environment.SetEnvironmentVariable(TraceVariable, trace);
        try { ConcurrentViewers(); Failures(); }
        finally { File.Delete(trace); }
        Console.WriteLine("Passed shared terminal listener checks.");
    }
}
