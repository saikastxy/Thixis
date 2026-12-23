using System;
using System.Drawing;
using System.Runtime.InteropServices;

// A readable GDI source. GetHdc on a GDI+ bitmap can return a write-only
// temporary DC, which would silently turn a scrolling test into a blank screen.
internal sealed class OffscreenPage : IDisposable
{
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr source);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr bitmap);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr handle);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);

    public readonly IntPtr Dc;
    private readonly IntPtr bitmap, previous;

    public OffscreenPage(Bitmap page)
    {
        bitmap = page.GetHbitmap();
        Dc = CreateCompatibleDC(IntPtr.Zero);
        if (Dc != IntPtr.Zero) previous = SelectObject(Dc, bitmap);
        if (previous == IntPtr.Zero)
        {
            Dispose();
            throw new InvalidOperationException("Cannot select the offscreen source");
        }
    }

    public void Dispose()
    {
        if (previous != IntPtr.Zero) SelectObject(Dc, previous);
        if (Dc != IntPtr.Zero) DeleteDC(Dc);
        DeleteObject(bitmap);
    }
}
