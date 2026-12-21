using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace LanDesktop.Direct
{
    // One sampler per desktop session. Only cumulative counters need a previous reading.
    internal sealed class HostPerformance : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatus
        {
            public uint Length, Load;
            public long TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile;
            public long TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
        }

        [DllImport("kernel32.dll")]
        private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
        [DllImport("kernel32.dll")]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern bool GetDiskFreeSpaceEx(string directory, out long available, out long total, IntPtr free);
        [DllImport("kernel32.dll")]
        private static extern ulong GetTickCount64();

        private readonly IPAddress localAddress;
        private readonly GpuPerformance gpu = new GpuPerformance();
        private readonly Func<GpuSample[]> readGpu;
        private Task<GpuSample[]> gpuQuery;
        private long gpuStarted;
        private NetworkInterface adapter;
        private long nextLookup, lastTime, lastReceived = -1, lastSent = -1;
        private long lastIdle = -1, lastKernel, lastUser;

        public HostPerformance(IPAddress localAddress, Func<GpuSample[]> gpuReader = null)
        {
            this.localAddress = localAddress;
            readGpu = gpuReader ?? gpu.Sample;
        }

        internal int UpdateCpu(long idle, long kernel, long user)
        {
            // GetSystemTimes includes idle in kernel time. On multi-group systems
            // Windows reports the totals for the caller's primary processor group.
            int percent = -1;
            if (lastIdle >= 0 && idle >= lastIdle && kernel >= lastKernel && user >= lastUser)
            {
                double total = (double)(kernel - lastKernel) + (user - lastUser);
                long inactive = idle - lastIdle;
                if (total > 0 && inactive <= total)
                    percent = (int)Math.Round(100 * (total - inactive) / total);
            }
            lastIdle = idle;
            lastKernel = kernel;
            lastUser = user;
            return percent;
        }

        internal static long BytesPerSecond(long previous, long current, long elapsedTicks)
        {
            if (previous < 0 || current < previous || elapsedTicks <= 0) return -1;
            double rate = (double)(current - previous) * Stopwatch.Frequency / elapsedTicks;
            return rate >= Int64.MaxValue ? -1 : (long)Math.Round(rate);
        }

        private NetworkInterface FindAdapter()
        {
            foreach (NetworkInterface item in NetworkInterface.GetAllNetworkInterfaces())
            {
                try
                {
                    foreach (UnicastIPAddressInformation entry in item.GetIPProperties().UnicastAddresses)
                        if (entry.Address.Equals(localAddress)) return item;
                }
                catch (NetworkInformationException) { } // Device removed during enumeration.
            }
            return null;
        }

        private void SampleNetwork(PerformanceSample result)
        {
            if (adapter == null)
            {
                long now = Stopwatch.GetTimestamp();
                if (now < nextLookup) return;
                nextLookup = now + 30 * Stopwatch.Frequency;
                adapter = FindAdapter();
                if (adapter == null) return;
            }
            IPInterfaceStatistics counters = adapter.GetIPStatistics();
            long received = counters.BytesReceived, sent = counters.BytesSent;
            long time = Stopwatch.GetTimestamp();
            result.ReceiveBytesPerSecond = BytesPerSecond(lastReceived, received, time - lastTime);
            result.SendBytesPerSecond = BytesPerSecond(lastSent, sent, time - lastTime);
            lastTime = time;
            lastReceived = received;
            lastSent = sent;
        }

        // A cold driver can take seconds to enumerate its engines on a busy PC.
        // Allow only one query in flight and bound the wait for GPU data.
        private GpuSample[] QueryGpu()
        {
            try { return readGpu(); }
            catch (Exception) { gpu.Dispose(); return new GpuSample[0]; }
        }

        public PerformanceSample Sample()
        {
            // Each counter is optional. A failed query must not interrupt desktop sharing.
            var result = new PerformanceSample();
            long now = Stopwatch.GetTimestamp();
            if (gpuQuery == null || gpuQuery.IsCompleted)
            {
                // A query that missed the previous poll may still provide a
                // recent reading if the next one is slow too.
                if (gpuQuery != null && now - gpuStarted < 6 * Stopwatch.Frequency)
                    result.Gpus = gpuQuery.Result;
                gpuStarted = now;
                gpuQuery = Task.Run(() => QueryGpu());
            }
            try
            {
                long idle, kernel, user;
                if (GetSystemTimes(out idle, out kernel, out user))
                    result.CpuPercent = UpdateCpu(idle, kernel, user);
                else lastIdle = -1;
            }
            catch (Exception) { lastIdle = -1; }
            try
            {
                var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf(typeof(MemoryStatus)) };
                if (GlobalMemoryStatusEx(ref memory) && memory.TotalPhysical > 0 &&
                    memory.AvailablePhysical >= 0 && memory.AvailablePhysical <= memory.TotalPhysical)
                {
                    result.TotalMemory = memory.TotalPhysical;
                    result.AvailableMemory = memory.AvailablePhysical;
                }
            }
            catch (Exception) { }
            try
            {
                long free, total;
                if (GetDiskFreeSpaceEx(Path.GetPathRoot(Environment.SystemDirectory), out free, out total, IntPtr.Zero) &&
                    total > 0 && free >= 0 && free <= total)
                {
                    result.TotalDisk = total;
                    result.FreeDisk = free;
                }
            }
            catch (Exception) { }
            try { result.UptimeSeconds = (long)(GetTickCount64() / 1000); }
            catch (Exception) { }
            try { SampleNetwork(result); }
            catch (Exception)
            {
                adapter = null;
                lastReceived = lastSent = -1;
            }
            if (gpuQuery.Wait(250))
            {
                if (Stopwatch.GetTimestamp() - gpuStarted < 6 * Stopwatch.Frequency)
                    result.Gpus = gpuQuery.Result;
                gpuQuery = null;
            }
            return result;
        }

        public void Dispose()
        {
            if (gpuQuery == null || gpuQuery.IsCompleted) gpu.Dispose();
            else gpuQuery.ContinueWith(delegate { gpu.Dispose(); });
        }
    }
}
