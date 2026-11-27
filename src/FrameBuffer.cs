using System;

namespace Vide
{
    /// <summary>
    /// A native 32-bit top-down GDI bitmap selected into its own memory DC.
    /// The capture code writes pixels straight into <see cref="Bits"/> (GPU path) or BitBlts into
    /// <see cref="Dc"/> (GDI path), and the preview scales from <see cref="Dc"/> with StretchBlt.
    /// (A System.Drawing.Bitmap cannot be used as a StretchBlt *source*: its GetHdc() DC is blank.)
    /// </summary>
    internal sealed class FrameBuffer : IDisposable
    {
        public readonly int Width, Height;
        public readonly IntPtr Dc, Bits;
        readonly IntPtr bitmap, oldBitmap;

        public int Stride { get { return Width * 4; } }

        public FrameBuffer(int width, int height)
        {
            Width = width;
            Height = height;
            var bmi = new Native.BITMAPINFOHEADER
            {
                biSize = System.Runtime.InteropServices.Marshal.SizeOf(typeof(Native.BITMAPINFOHEADER)),
                biWidth = width,
                biHeight = -height, // negative = top-down rows, same order as the GPU texture
                biPlanes = 1,
                biBitCount = 32
            };
            IntPtr bits;
            bitmap = Native.CreateDIBSection(IntPtr.Zero, ref bmi, 0, out bits, IntPtr.Zero, 0);
            if (bitmap == IntPtr.Zero) throw new OutOfMemoryException("CreateDIBSection " + width + "x" + height);
            Bits = bits;
            Dc = Native.CreateCompatibleDC(IntPtr.Zero);
            oldBitmap = Native.SelectObject(Dc, bitmap);
        }

        /// <summary>Returns buffer if it already has this size, otherwise disposes it and makes a new one.</summary>
        public static FrameBuffer Ensure(FrameBuffer buffer, int width, int height)
        {
            if (buffer != null && buffer.Width == width && buffer.Height == height) return buffer;
            if (buffer != null) buffer.Dispose();
            return new FrameBuffer(width, height);
        }

        public void Dispose()
        {
            Native.SelectObject(Dc, oldBitmap);
            Native.DeleteDC(Dc);
            Native.DeleteObject(bitmap);
        }
    }
}
