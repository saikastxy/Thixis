using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace LanDesktop.Direct
{
    internal sealed class GpuAdapter
    {
        public readonly string Name;
        public readonly long DedicatedBytes;

        private GpuAdapter(string name, long dedicatedBytes)
        {
            Name = name;
            DedicatedBytes = dedicatedBytes;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct AdapterDesc1
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string Description;
            public uint VendorId, DeviceId, SubSysId, Revision;
            public UIntPtr DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
            public uint LuidLow;
            public int LuidHigh;
            public uint Flags;
        }

        // Unused methods reserve the inherited IDXGIObject, factory and adapter slots.
        [ComImport, Guid("770AAE78-F26F-4DBA-A829-253C83D1B387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDXGIFactory1
        {
            void SetPrivateData();
            void SetPrivateDataInterface();
            void GetPrivateData();
            void GetParent();
            void EnumAdapters();
            void MakeWindowAssociation();
            void GetWindowAssociation();
            void CreateSwapChain();
            void CreateSoftwareAdapter();
            [PreserveSig] int EnumAdapters1(uint index, out IDXGIAdapter1 adapter);
        }

        [ComImport, Guid("29038F61-3839-4626-91FD-086879011A05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDXGIAdapter1
        {
            void SetPrivateData();
            void SetPrivateDataInterface();
            void GetPrivateData();
            void GetParent();
            void EnumOutputs();
            void GetDesc();
            void CheckInterfaceSupport();
            [PreserveSig] int GetDesc1(out AdapterDesc1 description);
        }

        [DllImport("dxgi.dll", ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int CreateDXGIFactory1(ref Guid iid, out IDXGIFactory1 factory);

        public static Dictionary<long, GpuAdapter> Enumerate()
        {
            const uint Software = 2;
            var result = new Dictionary<long, GpuAdapter>();
            IDXGIFactory1 factory = null;
            try
            {
                Guid iid = typeof(IDXGIFactory1).GUID;
                if (CreateDXGIFactory1(ref iid, out factory) < 0 || factory == null) return result;
                for (uint index = 0; ; index++)
                {
                    IDXGIAdapter1 adapter = null;
                    try
                    {
                        if (factory.EnumAdapters1(index, out adapter) < 0 || adapter == null) break;
                        AdapterDesc1 desc;
                        if (adapter.GetDesc1(out desc) < 0 || (desc.Flags & Software) != 0 ||
                            String.IsNullOrWhiteSpace(desc.Description)) continue;
                        // GPU performance counters use the LUID, not the DXGI enumeration order.
                        long luid = ((long)desc.LuidHigh << 32) | desc.LuidLow;
                        result[luid] = new GpuAdapter(desc.Description.Trim(), checked((long)desc.DedicatedVideoMemory.ToUInt64()));
                    }
                    finally { if (adapter != null) Marshal.ReleaseComObject(adapter); }
                }
            }
            catch (Exception) { } // DXGI may be unavailable in this session.
            finally { if (factory != null) Marshal.ReleaseComObject(factory); }
            return result;
        }
    }
}
