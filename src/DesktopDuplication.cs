using System;
using System.Runtime.InteropServices;

namespace Vide
{
    /// <summary>
    /// GPU screen capture of one monitor with the DXGI Desktop Duplication API (what OBS uses).
    /// Called through raw COM vtables so it builds with the in-box C# 5 compiler and no extra libraries.
    /// Frames only arrive when the screen changes, so a still screen costs almost nothing.
    /// </summary>
    internal sealed class DesktopDuplication : IDisposable
    {
        public const int WaitTimeout = unchecked((int)0x887A0027); // DXGI_ERROR_WAIT_TIMEOUT
        public const int AccessLost = unchecked((int)0x887A0026);  // DXGI_ERROR_ACCESS_LOST (mode change, UAC desktop...)

        static Guid IID_IDXGIFactory1 = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
        static Guid IID_IDXGIOutput1 = new Guid("00cddea8-939b-4b83-a340-a685226666cc");
        static Guid IID_ID3D11Texture2D = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

        IntPtr device, context, duplication, staging;
        int width, height;

        public int Width { get { return width; } }
        public int Height { get { return height; } }

        /// <summary>Starts duplicating the monitor with this GDI name (e.g. \\.\DISPLAY39). Throws if unavailable.</summary>
        public DesktopDuplication(string gdiDeviceName)
        {
            IntPtr factory = IntPtr.Zero, adapter = IntPtr.Zero, output = IntPtr.Zero, output1 = IntPtr.Zero;
            try
            {
                Check(CreateDXGIFactory1(ref IID_IDXGIFactory1, out factory), "CreateDXGIFactory1");
                if (!FindOutput(factory, gdiDeviceName, out adapter, out output))
                    throw new InvalidOperationException("No DXGI output for " + gdiDeviceName);

                int level;
                Check(D3D11CreateDevice(adapter, 0 /*UNKNOWN: adapter given*/, IntPtr.Zero, 0x20 /*BGRA_SUPPORT*/,
                    IntPtr.Zero, 0, 7 /*SDK version*/, out device, out level, out context), "D3D11CreateDevice");

                Check(Slot<QueryInterfaceFn>(output, 0)(output, ref IID_IDXGIOutput1, out output1), "IDXGIOutput1");
                Check(Slot<DuplicateOutputFn>(output1, 22)(output1, device, out duplication), "DuplicateOutput");
            }
            catch
            {
                Dispose();
                throw;
            }
            finally
            {
                Release(output1); Release(output); Release(adapter); Release(factory);
            }
        }

        static bool FindOutput(IntPtr factory, string name, out IntPtr adapterOut, out IntPtr outputOut)
        {
            adapterOut = outputOut = IntPtr.Zero;
            var enumAdapters = Slot<EnumFn>(factory, 12); // IDXGIFactory1::EnumAdapters1
            IntPtr desc = Marshal.AllocHGlobal(128);      // DXGI_OUTPUT_DESC is 96 bytes on x64
            try
            {
                IntPtr adapter;
                for (uint a = 0; enumAdapters(factory, a, out adapter) == 0; a++)
                {
                    var enumOutputs = Slot<EnumFn>(adapter, 7); // IDXGIAdapter::EnumOutputs
                    IntPtr output;
                    for (uint o = 0; enumOutputs(adapter, o, out output) == 0; o++)
                    {
                        string outName = null;
                        if (Slot<GetDescFn>(output, 7)(output, desc) == 0) // IDXGIOutput::GetDesc
                            outName = Marshal.PtrToStringUni(desc); // WCHAR DeviceName[32] at offset 0
                        if (string.Equals(outName, name, StringComparison.OrdinalIgnoreCase))
                        {
                            adapterOut = adapter;
                            outputOut = output;
                            return true;
                        }
                        Release(output);
                    }
                    Release(adapter);
                }
            }
            finally { Marshal.FreeHGlobal(desc); }
            return false;
        }

        /// <summary>
        /// Waits up to timeoutMs for a new frame and copies it into target (resized if needed).
        /// Returns S_OK (0) when target holds a new image, WaitTimeout when nothing changed,
        /// or another HRESULT (e.g. AccessLost) when the duplication must be recreated.
        /// </summary>
        public int Acquire(int timeoutMs, ref FrameBuffer target)
        {
            IntPtr info = Marshal.AllocHGlobal(64); // DXGI_OUTDUPL_FRAME_INFO (48 bytes)
            IntPtr resource = IntPtr.Zero, texture = IntPtr.Zero;
            bool acquired = false;
            try
            {
                int hr = Slot<AcquireNextFrameFn>(duplication, 8)(duplication, (uint)timeoutMs, info, out resource);
                if (hr != 0) return hr;
                acquired = true;

                // AccumulatedFrames (offset 16) is 0 when only the mouse moved: the image is unchanged.
                if (Marshal.ReadInt32(info, 16) == 0 && target != null) return WaitTimeout;

                hr = Slot<QueryInterfaceFn>(resource, 0)(resource, ref IID_ID3D11Texture2D, out texture);
                if (hr != 0) return hr;

                D3D11_TEXTURE2D_DESC desc;
                Slot<Texture2DGetDescFn>(texture, 10)(texture, out desc);
                EnsureStaging(desc);

                Slot<CopyResourceFn>(context, 47)(context, staging, texture); // ID3D11DeviceContext::CopyResource

                D3D11_MAPPED_SUBRESOURCE map;
                hr = Slot<MapFn>(context, 14)(context, staging, 0, 1 /*READ*/, 0, out map);
                if (hr != 0) return hr;
                try
                {
                    target = FrameBuffer.Ensure(target, width, height);
                    int rowBytes = target.Stride;
                    if (map.RowPitch == rowBytes)
                        CopyMemory(target.Bits, map.pData, (UIntPtr)(uint)(rowBytes * height));
                    else
                        for (int y = 0; y < height; y++)
                            CopyMemory(target.Bits + y * rowBytes, map.pData + y * map.RowPitch, (UIntPtr)(uint)rowBytes);
                }
                finally { Slot<UnmapFn>(context, 15)(context, staging, 0); }
                return 0;
            }
            finally
            {
                Release(texture);
                Release(resource);
                if (acquired) Slot<ReleaseFrameFn>(duplication, 14)(duplication);
                Marshal.FreeHGlobal(info);
            }
        }

        void EnsureStaging(D3D11_TEXTURE2D_DESC src)
        {
            if (staging != IntPtr.Zero && src.Width == width && src.Height == height) return;
            Release(staging);
            staging = IntPtr.Zero;
            var d = src;
            d.MipLevels = 1;
            d.ArraySize = 1;
            d.SampleCount = 1;
            d.SampleQuality = 0;
            d.Usage = 3;               // D3D11_USAGE_STAGING
            d.BindFlags = 0;
            d.CPUAccessFlags = 0x20000; // D3D11_CPU_ACCESS_READ
            d.MiscFlags = 0;
            Check(Slot<CreateTexture2DFn>(device, 5)(device, ref d, IntPtr.Zero, out staging), "CreateTexture2D");
            width = (int)src.Width;
            height = (int)src.Height;
        }

        public void Dispose()
        {
            Release(staging); staging = IntPtr.Zero;
            Release(duplication); duplication = IntPtr.Zero;
            Release(context); context = IntPtr.Zero;
            Release(device); device = IntPtr.Zero;
        }

        // ------------------------------------------------------------------ COM plumbing

        static T Slot<T>(IntPtr comObject, int index) where T : class
        {
            IntPtr vtable = Marshal.ReadIntPtr(comObject);
            IntPtr fn = Marshal.ReadIntPtr(vtable, index * IntPtr.Size);
            return (T)(object)Marshal.GetDelegateForFunctionPointer(fn, typeof(T));
        }

        static void Release(IntPtr comObject)
        {
            if (comObject != IntPtr.Zero) Slot<ReleaseFn>(comObject, 2)(comObject);
        }

        static void Check(int hr, string what)
        {
            if (hr != 0) throw new InvalidOperationException(what + " failed (0x" + hr.ToString("X8") + ")");
        }

        [StructLayout(LayoutKind.Sequential)]
        struct D3D11_TEXTURE2D_DESC
        {
            public uint Width, Height, MipLevels, ArraySize;
            public int Format;
            public uint SampleCount, SampleQuality;
            public int Usage;
            public uint BindFlags, CPUAccessFlags, MiscFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct D3D11_MAPPED_SUBRESOURCE
        {
            public IntPtr pData;
            public int RowPitch;
            public int DepthPitch;
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int QueryInterfaceFn(IntPtr self, ref Guid iid, out IntPtr obj);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate uint ReleaseFn(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int EnumFn(IntPtr self, uint index, out IntPtr item);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int GetDescFn(IntPtr self, IntPtr desc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int DuplicateOutputFn(IntPtr self, IntPtr device, out IntPtr duplication);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int AcquireNextFrameFn(IntPtr self, uint timeoutMs, IntPtr frameInfo, out IntPtr resource);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int ReleaseFrameFn(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void Texture2DGetDescFn(IntPtr self, out D3D11_TEXTURE2D_DESC desc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int CreateTexture2DFn(IntPtr self, ref D3D11_TEXTURE2D_DESC desc, IntPtr initialData, out IntPtr texture);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void CopyResourceFn(IntPtr self, IntPtr dst, IntPtr src);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int MapFn(IntPtr self, IntPtr resource, uint subresource, int mapType, uint flags, out D3D11_MAPPED_SUBRESOURCE mapped);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void UnmapFn(IntPtr self, IntPtr resource, uint subresource);

        [DllImport("dxgi.dll")] static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr factory);
        [DllImport("d3d11.dll")]
        static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, uint flags, IntPtr featureLevels,
            uint numFeatureLevels, uint sdkVersion, out IntPtr device, out int featureLevel, out IntPtr context);
        [DllImport("kernel32.dll", EntryPoint = "RtlMoveMemory")] static extern void CopyMemory(IntPtr dst, IntPtr src, UIntPtr count);
    }
}
