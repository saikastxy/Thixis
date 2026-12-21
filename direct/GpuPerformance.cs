using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace LanDesktop.Direct
{
    // PDH tracks the changing set of processes and calculates rates between polls.
    // Only per-adapter totals leave the host.
    internal sealed class GpuPerformance : IDisposable
    {
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhOpenQuery(string source, IntPtr data, out IntPtr handle);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhAddEnglishCounter(IntPtr query, string path, IntPtr data, out IntPtr counter);
        [DllImport("pdh.dll")]
        private static extern uint PdhCollectQueryData(IntPtr query);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint size,
            out uint count, IntPtr buffer);
        [DllImport("pdh.dll")]
        private static extern uint PdhCloseQuery(IntPtr query);

        [StructLayout(LayoutKind.Sequential)]
        private struct CounterValue { public uint Status; public double Value; }
        [StructLayout(LayoutKind.Sequential)]
        private struct Item { public IntPtr Name; public CounterValue Counter; }

        private static readonly Regex Instance = new Regex(
            @"^(?:pid_\d+_)?luid_0x([0-9a-f]{8})_0x([0-9a-f]{8})_(phys_\d+)(?:_eng_(\d+)_engtype_.*)?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private IntPtr query, engines, dedicated, shared;
        private Dictionary<long, GpuAdapter> adapters;
        private bool primed;

        private IntPtr Add(string path)
        {
            IntPtr counter;
            return PdhAddEnglishCounter(query, path, IntPtr.Zero, out counter) == 0 ? counter : IntPtr.Zero;
        }

        private static void Read(IntPtr counter, Action<long, string, double> add)
        {
            const uint MoreData = 0x800007D2, FormatDouble = 0x200;
            uint bytes = 0, count;
            if (counter == IntPtr.Zero ||
                PdhGetFormattedCounterArray(counter, FormatDouble, ref bytes, out count, IntPtr.Zero) != MoreData ||
                bytes == 0 || bytes > 16 * 1024 * 1024) return;
            int size = Marshal.SizeOf(typeof(Item));
            IntPtr buffer = Marshal.AllocHGlobal((int)bytes);
            try
            {
                if (PdhGetFormattedCounterArray(counter, FormatDouble, ref bytes, out count, buffer) != 0 ||
                    count > bytes / size) return;
                for (int i = 0; i < count; i++)
                {
                    var item = (Item)Marshal.PtrToStructure(IntPtr.Add(buffer, i * size), typeof(Item));
                    double value = item.Counter.Value;
                    if (item.Counter.Status > 1 || item.Name == IntPtr.Zero || !(value >= 0 && value < Int64.MaxValue)) continue;
                    var match = Instance.Match(Marshal.PtrToStringUni(item.Name));
                    if (!match.Success) continue;
                    long luid = Int64.Parse(match.Groups[1].Value + match.Groups[2].Value,
                        NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                    add(luid, match.Groups[3].Value + "_" + match.Groups[4].Value, value);
                }
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        // Sum the processes using a given engine, then report the busiest engine.
        // Parallel 3D, copy and video engines must not be added to one another.
        internal sealed class Usage
        {
            private readonly Dictionary<string, double> totals = new Dictionary<string, double>();
            public readonly GpuSample Sample = new GpuSample();

            public void AddEngine(string engine, double percent)
            {
                double before;
                totals.TryGetValue(engine, out before);
                double total = totals[engine] = before + percent;
                Sample.Percent = Math.Max(Sample.Percent, (int)Math.Round(Math.Min(100, total)));
            }
        }

        public GpuSample[] Sample()
        {
            if (query == IntPtr.Zero)
            {
                if (PdhOpenQuery(null, IntPtr.Zero, out query) != 0) return new GpuSample[0];
                engines = Add(@"\GPU Engine(*)\Utilization Percentage");
                dedicated = Add(@"\GPU Adapter Memory(*)\Dedicated Usage");
                shared = Add(@"\GPU Adapter Memory(*)\Shared Usage");
                adapters = GpuAdapter.Enumerate();
            }
            if (PdhCollectQueryData(query) != 0) { Dispose(); return new GpuSample[0]; }
            var readings = new SortedDictionary<long, Usage>();
            Func<long, Usage> get = delegate(long id) {
                Usage usage;
                if (!readings.TryGetValue(id, out usage)) readings[id] = usage = new Usage();
                return usage;
            };
            Read(dedicated, (id, key, value) => get(id).Sample.DedicatedUsed = (long)value);
            Read(shared, (id, key, value) => get(id).Sample.SharedUsed = (long)value);
            if (primed) Read(engines, (id, key, value) => get(id).AddEngine(key, value));
            primed = true;
            var result = new List<GpuSample>();
            foreach (var entry in readings)
            {
                GpuAdapter adapter;
                // Some systems also expose counters for a virtual display that
                // isn't a DXGI hardware adapter. Never borrow another GPU's name.
                if (!adapters.TryGetValue(entry.Key, out adapter) && adapters.Count > 0) continue;
                GpuSample sample = entry.Value.Sample;
                sample.Name = adapter != null && DesktopProtocol.ValidGpuName(adapter.Name) ?
                    adapter.Name : "GPU " + (result.Count + 1);
                if (adapter != null) sample.DedicatedTotal = adapter.DedicatedBytes;
                result.Add(sample);
                if (result.Count == PerformanceSample.MaxGpus) break;
            }
            return result.ToArray();
        }

        public void Dispose()
        {
            if (query != IntPtr.Zero) PdhCloseQuery(query);
            query = IntPtr.Zero;
            primed = false;
        }
    }
}
