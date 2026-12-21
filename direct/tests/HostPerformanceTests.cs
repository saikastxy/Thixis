using System;
using System.Diagnostics;
using System.Net;
using System.Threading;
using LanDesktop.Direct;

internal static class HostPerformanceTests
{
    private static int count;

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new Exception(description);
        count++;
    }

    private static void Main(string[] args)
    {
        var usage = new GpuPerformance.Usage();
        Check(usage.Sample.Percent == -1, "no readings yet");
        usage.AddEngine("phys_0_0", 12.3);
        usage.AddEngine("phys_0_0", 50.6);
        usage.AddEngine("phys_0_1", 33);
        Check(usage.Sample.Percent == 63, "sum processes per engine and take the busiest engine");
        usage.AddEngine("phys_1_1", 85);
        Check(usage.Sample.Percent == 85, "separate physical engines");
        usage.AddEngine("phys_1_1", 20);
        Check(usage.Sample.Percent == 100, "cap GPU load at 100 percent");
        CheckSlowGpu();
        using (var cpu = new HostPerformance(IPAddress.None))
        using (var sampler = new HostPerformance(IPAddress.None))
        using (var loopback = new HostPerformance(IPAddress.Loopback))
            CheckSamples(cpu, sampler, loopback, Array.IndexOf(args, "--gpu") >= 0);
        Console.WriteLine("Passed {0} host performance checks.", count);
    }

    private static void CheckSlowGpu()
    {
        int calls = 0;
        using (var ready = new ManualResetEventSlim())
        using (var finished = new ManualResetEventSlim())
        using (var sampler = new HostPerformance(IPAddress.Loopback, delegate {
            Interlocked.Increment(ref calls);
            ready.Wait(5000);
            finished.Set();
            return new GpuSample[0];
        }))
        {
            try
            {
                PerformanceSample first = sampler.Sample(), next = sampler.Sample();
                Check(first.TotalMemory > 0 && next.CpuPercent >= 0 && next.Gpus.Length == 0 &&
                    !finished.IsSet && Volatile.Read(ref calls) == 1, "slow GPU does not block or pile up queries");
            }
            finally { ready.Set(); finished.Wait(5000); }
        }
    }

    private static void CheckSamples(HostPerformance cpu, HostPerformance sampler, HostPerformance loopback, bool inspect)
    {
        Check(cpu.UpdateCpu(100, 200, 300) == -1, "first CPU sample needs a baseline");
        Check(cpu.UpdateCpu(130, 240, 310) == 40, "kernel time already includes idle time");
        Check(cpu.UpdateCpu(180, 290, 310) == 0, "idle CPU");
        Check(cpu.UpdateCpu(180, 310, 340) == 100, "busy CPU");
        Check(cpu.UpdateCpu(180, 310, 340) == -1, "no elapsed CPU time");
        Check(cpu.UpdateCpu(10, 30, 40) == -1, "counter reset");
        Check(cpu.UpdateCpu(20, 40, 50) == 50, "CPU recovers after reset");
        Check(cpu.UpdateCpu(100, 45, 55) == -1, "invalid idle delta");

        long second = Stopwatch.Frequency;
        Check(HostPerformance.BytesPerSecond(-1, 900, second) == -1, "first network sample");
        Check(HostPerformance.BytesPerSecond(900, 100, second) == -1, "network counter reset");
        Check(HostPerformance.BytesPerSecond(100, 900, 0) == -1, "invalid time interval");
        Check(HostPerformance.BytesPerSecond(100, 100, second) == 0, "idle link");
        Check(HostPerformance.BytesPerSecond(100, 700, 3 * second) == 200, "actual sample interval");
        Check(HostPerformance.BytesPerSecond(5000000000, 11000000000, 2 * second) == 3000000000,
            "64-bit byte counters");

        PerformanceSample first = sampler.Sample();
        Check(first.CpuPercent == -1 && first.ReceiveBytesPerSecond == -1 && first.SendBytesPerSecond == -1,
            "first reading never fabricates rates");
        Check(first.TotalMemory > 0 && first.AvailableMemory >= 0 && first.AvailableMemory <= first.TotalMemory,
            "physical memory");
        Check(first.TotalDisk > 0 && first.FreeDisk >= 0 && first.FreeDisk <= first.TotalDisk, "system volume");
        foreach (var gpu in first.Gpus) Check(gpu.Percent == -1, "GPU load needs two samples");
        PerformanceSample baseline = loopback.Sample();
        Check(baseline.ReceiveBytesPerSecond == -1 && baseline.SendBytesPerSecond == -1,
            "a matching interface also needs a baseline");
        Thread.Sleep(inspect ? 2000 : 150);
        PerformanceSample link = loopback.Sample();
        Check(link.ReceiveBytesPerSecond >= 0 && link.SendBytesPerSecond >= 0, "read the matching adapter");
        PerformanceSample next = sampler.Sample();
        Check(next.ReceiveBytesPerSecond == -1 && next.SendBytesPerSecond == -1,
            "missing adapter never falls back to a different interface");
        Check(next.CpuPercent >= 0 && next.CpuPercent <= 100, "Windows CPU sample");
        Check(first.UptimeSeconds >= 0 && next.UptimeSeconds >= first.UptimeSeconds, "64-bit uptime");
        foreach (var gpu in next.Gpus)
        {
            Check(DesktopProtocol.ValidGpuName(gpu.Name) && gpu.Percent >= -1 && gpu.Percent <= 100,
                "valid GPU name and load");
            if (inspect) Console.WriteLine("{0}: {1}% | dedicated {2}/{3} | shared {4}",
                gpu.Name, gpu.Percent, gpu.DedicatedUsed, gpu.DedicatedTotal, gpu.SharedUsed);
        }
        if (inspect) Check(Array.Exists(next.Gpus, gpu => gpu.Percent >= 0 && gpu.DedicatedUsed >= 0),
            "no live GPU usage counters available");
    }
}
