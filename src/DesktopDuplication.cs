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
            return Acquire(timeoutMs, Size0, ref target);
        }

        static readonly System.Drawing.Size Size0 = System.Drawing.Size.Empty;

        /// <summary>
        /// Like Acquire, but lets the GPU shrink the frame first: the frame is halved (box filter, via
        /// GenerateMips) as many times as possible while staying at least minSize, and only that smaller
        /// image is read back to the CPU. A 1080p frame previewed at ~800x450 comes back as 960x540:
        /// a quarter of the bytes to read, copy and scale. minSize empty = full size.
        /// </summary>
        public int Acquire(int timeoutMs, System.Drawing.Size minSize, ref FrameBuffer target)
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
                width = (int)desc.Width;
                height = (int)desc.Height;

                int level = ChooseLevel(width, height, minSize);
                if (level > 0 && !EnsureMipChain(desc, level)) level = 0; // GPU cannot auto-generate mips: full size

                int w = Math.Max(1, width >> level), h = Math.Max(1, height >> level);
                EnsureStaging(desc, w, h);

                if (level == 0)
                {
                    Slot<CopyResourceFn>(context, 47)(context, staging, texture);
                }
                else
                {
                    // frame -> mip 0, GPU builds the half/quarter sizes, copy only the chosen level back.
                    Slot<CopySubresourceRegionFn>(context, 46)(context, mipTexture, 0, 0, 0, 0, texture, 0, IntPtr.Zero);
                    Slot<GenerateMipsFn>(context, 54)(context, mipView);
                    Slot<CopySubresourceRegionFn>(context, 46)(context, staging, 0, 0, 0, 0, mipTexture, (uint)level, IntPtr.Zero);
                }

                D3D11_MAPPED_SUBRESOURCE map;
                hr = Slot<MapFn>(context, 14)(context, staging, 0, 1 /*READ*/, 0, out map);
                if (hr != 0) return hr;
                try
                {
                    target = FrameBuffer.Ensure(target, w, h);
                    int rowBytes = target.Stride;
                    if (map.RowPitch == rowBytes)
                        CopyMemory(target.Bits, map.pData, (UIntPtr)(uint)(rowBytes * h));
                    else
                        for (int y = 0; y < h; y++)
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

        /// <summary>How many times the frame can be halved and still be at least minSize (max 4).</summary>
        static int ChooseLevel(int w, int h, System.Drawing.Size minSize)
        {
            if (minSize.Width <= 0 || minSize.Height <= 0) return 0;
            int level = 0;
            while (level < 4 && (w >> (level + 1)) >= minSize.Width && (h >> (level + 1)) >= minSize.Height) level++;
            return level;
        }

        IntPtr mipTexture, mipView;
        int mipWidth, mipHeight, mipLevels;
        bool mipsUnsupported;

        bool EnsureMipChain(D3D11_TEXTURE2D_DESC src, int level)
        {
            if (mipsUnsupported) return false;
            if (mipTexture != IntPtr.Zero && mipWidth == (int)src.Width && mipHeight == (int)src.Height && mipLevels > level) return true;
            Release(mipView); mipView = IntPtr.Zero;
            Release(mipTexture); mipTexture = IntPtr.Zero;

            var d = src;
            d.MipLevels = (uint)(level + 1);
            d.ArraySize = 1;
            d.SampleCount = 1;
            d.SampleQuality = 0;
            d.Usage = 0;                   // D3D11_USAGE_DEFAULT
            d.BindFlags = 0x8 | 0x20;      // SHADER_RESOURCE | RENDER_TARGET (required for GenerateMips)
            d.CPUAccessFlags = 0;
            d.MiscFlags = 0x1;             // D3D11_RESOURCE_MISC_GENERATE_MIPS
            if (Slot<CreateTexture2DFn>(device, 5)(device, ref d, IntPtr.Zero, out mipTexture) != 0 ||
                Slot<CreateShaderResourceViewFn>(device, 7)(device, mipTexture, IntPtr.Zero, out mipView) != 0)
            {
                Release(mipTexture); mipTexture = IntPtr.Zero;
                mipsUnsupported = true;
                return false;
            }
            mipWidth = (int)src.Width;
            mipHeight = (int)src.Height;
            mipLevels = level + 1;
            return true;
        }

        int stagingWidth, stagingHeight;

        void EnsureStaging(D3D11_TEXTURE2D_DESC src, int w, int h)
        {
            if (staging != IntPtr.Zero && stagingWidth == w && stagingHeight == h) return;
            Release(staging);
            staging = IntPtr.Zero;
            var d = src;
            d.Width = (uint)w;
            d.Height = (uint)h;
            d.MipLevels = 1;
            d.ArraySize = 1;
            d.SampleCount = 1;
            d.SampleQuality = 0;
            d.Usage = 3;               // D3D11_USAGE_STAGING
            d.BindFlags = 0;
            d.CPUAccessFlags = 0x20000; // D3D11_CPU_ACCESS_READ
            d.MiscFlags = 0;
            Check(Slot<CreateTexture2DFn>(device, 5)(device, ref d, IntPtr.Zero, out staging), "CreateTexture2D");
            stagingWidth = w;
            stagingHeight = h;
        }

        public void Dispose()
        {
            Release(mipView); mipView = IntPtr.Zero;
            Release(mipTexture); mipTexture = IntPtr.Zero;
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
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        delegate void CopySubresourceRegionFn(IntPtr self, IntPtr dst, uint dstSub, uint x, uint y, uint z, IntPtr src, uint srcSub, IntPtr box);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void GenerateMipsFn(IntPtr self, IntPtr view);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int CreateShaderResourceViewFn(IntPtr self, IntPtr resource, IntPtr desc, out IntPtr view);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int MapFn(IntPtr self, IntPtr resource, uint subresource, int mapType, uint flags, out D3D11_MAPPED_SUBRESOURCE mapped);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void UnmapFn(IntPtr self, IntPtr resource, uint subresource);

        [DllImport("dxgi.dll")] static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr factory);
        [DllImport("d3d11.dll")]
        static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, uint flags, IntPtr featureLevels,
            uint numFeatureLevels, uint sdkVersion, out IntPtr device, out int featureLevel, out IntPtr context);
        [DllImport("kernel32.dll", EntryPoint = "RtlMoveMemory")] static extern void CopyMemory(IntPtr dst, IntPtr src, UIntPtr count);
    }
}
