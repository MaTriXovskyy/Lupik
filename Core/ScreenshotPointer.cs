using System.Drawing;
using System.Runtime.InteropServices;

namespace Lupik.Core;

/// <summary>A snapshot of the mouse cursor taken when freezing the screen so captures keep it visible.</summary>
internal sealed class ScreenshotPointer : IDisposable
{
    private const int CursorShowing = 0x00000001;
    private const uint DiNormal = 0x0003;

    private readonly object _sync = new();
    private IntPtr _cursor;
    private bool _disposed;

    internal Point Origin { get; }
    internal Point Position { get; }
    internal IntPtr Window { get; }

    private ScreenshotPointer(IntPtr cursor, Point origin, Point position, IntPtr window)
    {
        _cursor = cursor;
        Origin = origin;
        Position = position;
        Window = window;
    }

    internal static ScreenshotPointer? Capture(IReadOnlyList<ScreenshotWindow>? windows = null)
    {
        var info = new CursorInfo { cbSize = Marshal.SizeOf<CursorInfo>() };
        if (!GetCursorInfo(ref info) || (info.flags & CursorShowing) == 0 || info.hCursor == IntPtr.Zero)
            return null;
        IntPtr copy = CopyIcon(info.hCursor);
        if (copy == IntPtr.Zero) return null;
        if (!GetIconInfo(copy, out var icon))
        {
            DestroyIcon(copy);
            return null;
        }
        if (icon.hbmMask != IntPtr.Zero) DeleteObject(icon.hbmMask);
        if (icon.hbmColor != IntPtr.Zero) DeleteObject(icon.hbmColor);
        var position = new Point(info.ptScreenPos.x, info.ptScreenPos.y);
        var origin = new Point(position.X - icon.xHotspot, position.Y - icon.yHotspot);
        IntPtr window = windows != null ? ScreenshotWindows.At(windows, position)?.Handle ?? IntPtr.Zero : IntPtr.Zero;
        return new ScreenshotPointer(copy, origin, position, window);
    }

    internal void Draw(IntPtr dc, Rectangle bounds)
    {
        lock (_sync)
        {
            if (_disposed || _cursor == IntPtr.Zero) return;
            // cxWidth/cyWidth = 0 without DI_DEFAULTSIZE preserves the cursor's actual bitmap size (including accessibility scaling).
            DrawIconEx(dc, Origin.X - bounds.X, Origin.Y - bounds.Y, _cursor, 0, 0, 0, IntPtr.Zero, DiNormal);
        }
    }

    internal void DrawIfOnWindow(IntPtr dc, ScreenshotWindow window)
    {
        if (Window != IntPtr.Zero && Window == window.Handle)
            Draw(dc, window.NativeBounds);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            if (_cursor != IntPtr.Zero)
            {
                DestroyIcon(_cursor);
                _cursor = IntPtr.Zero;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo
    {
        public int cbSize;
        public int flags;
        public IntPtr hCursor;
        public NativeMethods.POINT ptScreenPos;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        [MarshalAs(UnmanagedType.Bool)] public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorInfo(ref CursorInfo info);

    [DllImport("user32.dll")]
    private static extern IntPtr CopyIcon(IntPtr icon);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetIconInfo(IntPtr icon, out IconInfo info);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DrawIconEx(IntPtr dc, int x, int y, IntPtr icon, int width, int height, uint step, IntPtr flickerFreeDraw, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr handle);
}
