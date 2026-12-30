using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using Windows.Data.Pdf;
using Windows.Foundation;
using Windows.Storage.Streams;
using Windows.UI;

namespace LupikPdfThumb
{
    public enum WTS_ALPHATYPE : uint
    {
        WTSAT_UNKNOWN = 0,
        WTSAT_RGB = 1,
        WTSAT_ARGB = 2
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("e357fccd-a995-4576-b01f-234630154e96")]
    public interface IThumbnailProvider
    {
        void GetThumbnail(uint cx, out IntPtr phbmp, out WTS_ALPHATYPE pdwAlpha);
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("b824b49d-22ac-4161-ac8a-9916e8fa3f7f")]
    public interface IInitializeWithStream
    {
        void Initialize(IStream pstream, uint grfMode);
    }

    /// <summary>
    /// Windows Explorer Thumbnail Provider (IThumbnailProvider + IInitializeWithStream)
    /// bundled with Lupik for PDF, AI, EPS, PSD, and SVG files.
    /// Zero external downloads or third-party libraries; runs out-of-process in dllhost.exe.
    /// </summary>
    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    [Guid(PdfThumbnailProvider.ClsidString)]
    [ProgId("LupikPdfThumb.PdfThumbnailProvider")]
    public sealed class PdfThumbnailProvider : IThumbnailProvider, IInitializeWithStream
    {
        public const string ClsidString = "B8C5E3F2-9D04-4E7B-A6F1-4E20D3E958B7";

        private const int E_FAIL = unchecked((int)0x80004005);
        private const long MaxInMemoryBytes = 256L * 1024L * 1024L;
        private const long MaxSvgBytes = 32L * 1024L * 1024L;
        private const long MaxEpsBytes = 128L * 1024L * 1024L;

        private IStream _comStream;
        private readonly object _sync = new object();

        public void Initialize(IStream pstream, uint grfMode)
        {
            if (pstream == null)
                throw new ArgumentNullException("pstream");

            lock (_sync)
            {
                if (_comStream != null)
                {
                    try { Marshal.ReleaseComObject(_comStream); } catch { }
                    _comStream = null;
                }
                _comStream = pstream;
            }

            Log("Initialize called (grfMode=" + grfMode + ")");
        }

        public void GetThumbnail(uint cx, out IntPtr phbmp, out WTS_ALPHATYPE pdwAlpha)
        {
            phbmp = IntPtr.Zero;
            pdwAlpha = WTS_ALPHATYPE.WTSAT_UNKNOWN;

            IStream source;
            lock (_sync)
            {
                source = _comStream;
            }

            if (source == null || cx == 0)
            {
                Marshal.ThrowExceptionForHR(E_FAIL);
                return;
            }

            try
            {
                if (cx > 2048) cx = 2048;

                using (ComReadOnlyStream stream = new ComReadOnlyStream(source))
                {
                    long len = stream.Length;
                    if (len <= 0)
                    {
                        Marshal.ThrowExceptionForHR(E_FAIL);
                        return;
                    }

                    byte[] head = ReadHeader(stream, (int)Math.Min(len, 4096));
                    FormatKind kind = DetectFormat(head);
                    Log("GetThumbnail cx=" + cx + " len=" + len + " kind=" + kind);

                    bool ok = false;
                    switch (kind)
                    {
                        case FormatKind.Pdf:
                            ok = RenderPdf(stream, len, cx, out phbmp, out pdwAlpha);
                            break;
                        case FormatKind.Psd:
                            ok = PsdThumbRenderer.TryRender(stream, cx, out phbmp, out pdwAlpha);
                            break;
                        case FormatKind.Eps:
                            if (len <= MaxEpsBytes)
                                ok = EpsThumbRenderer.TryRender(ReadAllBytes(stream, len), cx, out phbmp, out pdwAlpha);
                            break;
                        case FormatKind.Svg:
                            if (len <= MaxSvgBytes)
                                ok = SvgThumbRenderer.TryRender(ReadAllBytes(stream, len), cx, out phbmp, out pdwAlpha);
                            break;
                    }

                    if (!ok || phbmp == IntPtr.Zero)
                    {
                        Log("No thumbnail produced for kind=" + kind);
                        Marshal.ThrowExceptionForHR(E_FAIL);
                        return;
                    }

                    Log("GetThumbnail OK kind=" + kind + " alpha=" + pdwAlpha);
                }
            }
            catch (COMException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log("GetThumbnail ERROR: " + ex.ToString());
                Marshal.ThrowExceptionForHR(E_FAIL);
            }
            finally
            {
                lock (_sync)
                {
                    if (_comStream != null)
                    {
                        try { Marshal.ReleaseComObject(_comStream); } catch { }
                        _comStream = null;
                    }
                }
            }
        }

        private enum FormatKind
        {
            Unknown,
            Pdf,
            Psd,
            Eps,
            Svg
        }

        private static byte[] ReadHeader(Stream stream, int count)
        {
            stream.Position = 0;
            byte[] buf = new byte[count];
            int total = 0;
            while (total < count)
            {
                int n = stream.Read(buf, total, count - total);
                if (n <= 0) break;
                total += n;
            }
            if (total == count) return buf;
            byte[] trimmed = new byte[total];
            System.Buffer.BlockCopy(buf, 0, trimmed, 0, total);
            return trimmed;
        }

        internal static byte[] ReadAllBytes(Stream stream, long len)
        {
            byte[] data = new byte[len];
            stream.Position = 0;
            int total = 0;
            while (total < data.Length)
            {
                int n = stream.Read(data, total, data.Length - total);
                if (n <= 0) break;
                total += n;
            }
            if (total == data.Length) return data;
            byte[] trimmed = new byte[total];
            System.Buffer.BlockCopy(data, 0, trimmed, 0, total);
            return trimmed;
        }

        private static FormatKind DetectFormat(byte[] head)
        {
            if (head == null || head.Length < 4)
                return FormatKind.Unknown;

            // PSD: "8BPS"
            if (head[0] == (byte)'8' && head[1] == (byte)'B' && head[2] == (byte)'P' && head[3] == (byte)'S')
                return FormatKind.Psd;

            // DOS EPS binary header: C5 D0 D3 C6
            if (head[0] == 0xC5 && head[1] == 0xD0 && head[2] == 0xD3 && head[3] == 0xC6)
                return FormatKind.Eps;

            // PDF (and PDF-compatible .ai): "%PDF-" within first 1024 bytes
            int scan = Math.Min(head.Length - 5, 1024);
            for (int i = 0; i <= scan; i++)
            {
                if (head[i] == (byte)'%' && head[i + 1] == (byte)'P' && head[i + 2] == (byte)'D' &&
                    head[i + 3] == (byte)'F' && head[i + 4] == (byte)'-')
                    return FormatKind.Pdf;
            }

            // Text sniffing (skip UTF-8 BOM and whitespace)
            int pos = 0;
            if (head.Length >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF)
                pos = 3;
            while (pos < head.Length && (head[pos] == ' ' || head[pos] == '\t' || head[pos] == '\r' || head[pos] == '\n'))
                pos++;

            if (pos < head.Length)
            {
                string text = Encoding.ASCII.GetString(head, pos, Math.Min(head.Length - pos, 2048));
                if (text.StartsWith("%!PS-", StringComparison.Ordinal) || text.StartsWith("%!", StringComparison.Ordinal))
                    return FormatKind.Eps;

                if (text.StartsWith("<svg", StringComparison.OrdinalIgnoreCase))
                    return FormatKind.Svg;

                if (text.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase) ||
                    text.StartsWith("<!DOCTYPE svg", StringComparison.OrdinalIgnoreCase) ||
                    text.StartsWith("<!--", StringComparison.Ordinal))
                {
                    if (text.IndexOf("<svg", StringComparison.OrdinalIgnoreCase) >= 0)
                        return FormatKind.Svg;
                }
            }

            return FormatKind.Unknown;
        }

        private static bool RenderPdf(Stream stream, long len, uint targetSize, out IntPtr phbmp, out WTS_ALPHATYPE pdwAlpha)
        {
            phbmp = IntPtr.Zero;
            pdwAlpha = WTS_ALPHATYPE.WTSAT_UNKNOWN;

            if (len > MaxInMemoryBytes)
            {
                Log("PDF exceeds max in-memory limit: " + len);
                return false;
            }

            byte[] pngBytes;
            using (InMemoryRandomAccessStream pdfRas = new InMemoryRandomAccessStream())
            {
                using (DataWriter writer = new DataWriter(pdfRas.GetOutputStreamAt(0)))
                {
                    byte[] chunk = new byte[Math.Min(len, 1024 * 1024)];
                    stream.Position = 0;
                    long remaining = len;
                    while (remaining > 0)
                    {
                        int toRead = (int)Math.Min(remaining, chunk.Length);
                        int n = stream.Read(chunk, 0, toRead);
                        if (n <= 0) break;
                        if (n == chunk.Length)
                        {
                            writer.WriteBytes(chunk);
                        }
                        else
                        {
                            byte[] tail = new byte[n];
                            System.Buffer.BlockCopy(chunk, 0, tail, 0, n);
                            writer.WriteBytes(tail);
                        }
                        remaining -= n;
                    }
                    AwaitOperation(writer.StoreAsync());
                    AwaitOperation(writer.FlushAsync());
                    writer.DetachStream();
                }

                pdfRas.Seek(0);
                pngBytes = RenderPdfFirstPageToPng(pdfRas, targetSize);
            }

            if (pngBytes == null || pngBytes.Length == 0)
                return false;

            using (MemoryStream ms = new MemoryStream(pngBytes))
            using (Bitmap bmp = new Bitmap(ms))
            {
                phbmp = BitmapUtil.Create32BitDibFromBitmap(bmp, false);
                if (phbmp == IntPtr.Zero) return false;
                pdwAlpha = WTS_ALPHATYPE.WTSAT_RGB;
                return true;
            }
        }

        private static byte[] RenderPdfFirstPageToPng(IRandomAccessStream pdfStream, uint targetSize)
        {
            PdfDocument doc = AwaitOperation(PdfDocument.LoadFromStreamAsync(pdfStream));
            if (doc == null || doc.PageCount == 0)
                return null;

            using (PdfPage page = doc.GetPage(0))
            {
                Windows.Foundation.Size pageSize = page.Size;
                if (pageSize.Width <= 0 || pageSize.Height <= 0)
                    return null;

                uint destW;
                uint destH;
                if (pageSize.Width >= pageSize.Height)
                {
                    destW = targetSize;
                    destH = (uint)Math.Max(1, Math.Round(targetSize * (pageSize.Height / pageSize.Width)));
                }
                else
                {
                    destH = targetSize;
                    destW = (uint)Math.Max(1, Math.Round(targetSize * (pageSize.Width / pageSize.Height)));
                }

                using (InMemoryRandomAccessStream outRas = new InMemoryRandomAccessStream())
                {
                    PdfPageRenderOptions options = new PdfPageRenderOptions();
                    options.DestinationWidth = destW;
                    options.DestinationHeight = destH;
                    options.BackgroundColor = Windows.UI.Color.FromArgb(255, 255, 255, 255);
                    options.BitmapEncoderId = Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId;

                    AwaitAction(page.RenderToStreamAsync(outRas, options));
                    AwaitOperation(outRas.FlushAsync());

                    uint size = (uint)outRas.Size;
                    if (size == 0) return null;

                    outRas.Seek(0);
                    using (DataReader reader = new DataReader(outRas.GetInputStreamAt(0)))
                    {
                        AwaitOperation(reader.LoadAsync(size));
                        byte[] pngBytes = new byte[size];
                        reader.ReadBytes(pngBytes);
                        reader.DetachStream();
                        return pngBytes;
                    }
                }
            }
        }

        private static T AwaitOperation<T>(IAsyncOperation<T> op)
        {
            using (ManualResetEventSlim done = new ManualResetEventSlim(false))
            {
                op.Completed = delegate(IAsyncOperation<T> info, AsyncStatus status)
                {
                    done.Set();
                };

                if (op.Status == AsyncStatus.Started)
                    done.Wait(15000);

                if (op.Status == AsyncStatus.Completed)
                    return op.GetResults();

                if (op.Status == AsyncStatus.Error)
                    throw op.ErrorCode ?? new InvalidOperationException("WinRT async operation failed.");

                if (op.Status == AsyncStatus.Canceled)
                    throw new OperationCanceledException("WinRT async operation was canceled.");

                try { op.Cancel(); } catch { }
                throw new TimeoutException("WinRT PDF operation timed out.");
            }
        }

        private static void AwaitAction(IAsyncAction action)
        {
            using (ManualResetEventSlim done = new ManualResetEventSlim(false))
            {
                action.Completed = delegate(IAsyncAction info, AsyncStatus status)
                {
                    done.Set();
                };

                if (action.Status == AsyncStatus.Started)
                    done.Wait(15000);

                if (action.Status == AsyncStatus.Completed)
                {
                    action.GetResults();
                    return;
                }

                if (action.Status == AsyncStatus.Error)
                    throw action.ErrorCode ?? new InvalidOperationException("WinRT async action failed.");

                if (action.Status == AsyncStatus.Canceled)
                    throw new OperationCanceledException("WinRT async action was canceled.");

                try { action.Cancel(); } catch { }
                throw new TimeoutException("WinRT PDF render timed out.");
            }
        }

        internal static void Log(string message)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Lupik", false))
                {
                    if (key == null) return;
                    object val = key.GetValue("PdfThumbDebugLog");
                    if (val == null || Convert.ToInt32(val) == 0) return;
                }

                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Lupik", "logs");
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, "pdf-thumb.log");
                string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " [pid=" +
                    System.Diagnostics.Process.GetCurrentProcess().Id + "] " + message + Environment.NewLine;
                File.AppendAllText(path, line);
            }
            catch
            {
                // Never fail thumbnail rendering because of logging.
            }
        }
    }

    internal static class BitmapUtil
    {
        public static Bitmap FitWithin(Bitmap source, uint maxSize, bool keepAlpha)
        {
            if (source == null || maxSize == 0) return null;
            int sw = source.Width;
            int sh = source.Height;
            if (sw <= 0 || sh <= 0) return null;

            int dw, dh;
            if (sw <= maxSize && sh <= maxSize)
            {
                dw = sw;
                dh = sh;
            }
            else if (sw >= sh)
            {
                dw = (int)maxSize;
                dh = Math.Max(1, (int)Math.Round(maxSize * (double)sh / sw));
            }
            else
            {
                dh = (int)maxSize;
                dw = Math.Max(1, (int)Math.Round(maxSize * (double)sw / sh));
            }

            Bitmap dest = new Bitmap(dw, dh, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(dest))
            {
                g.CompositingQuality = System.Drawing.Drawing2D.CompositingQuality.HighQuality;
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                if (!keepAlpha)
                    g.Clear(System.Drawing.Color.White);
                else
                    g.Clear(System.Drawing.Color.Transparent);
                g.DrawImage(source, new Rectangle(0, 0, dw, dh));
            }
            return dest;
        }

        public static IntPtr Create32BitDibFromBitmap(Bitmap source, bool premultipliedAlpha)
        {
            int width = source.Width;
            int height = source.Height;
            if (width <= 0 || height <= 0) return IntPtr.Zero;

            BITMAPINFO bmi = new BITMAPINFO();
            bmi.bmiHeader.biSize = (uint)Marshal.SizeOf(typeof(BITMAPINFOHEADER));
            bmi.bmiHeader.biWidth = width;
            bmi.bmiHeader.biHeight = -height;
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;
            bmi.bmiHeader.biCompression = 0; // BI_RGB

            IntPtr bitsPtr;
            IntPtr hBitmap = CreateDIBSection(IntPtr.Zero, ref bmi, 0, out bitsPtr, IntPtr.Zero, 0);
            if (hBitmap == IntPtr.Zero || bitsPtr == IntPtr.Zero)
            {
                if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
                return IntPtr.Zero;
            }

            PixelFormat lockFmt = premultipliedAlpha ? PixelFormat.Format32bppPArgb : PixelFormat.Format32bppArgb;
            BitmapData data = source.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, lockFmt);
            try
            {
                int rowBytes = width * 4;
                byte[] row = new byte[rowBytes];
                for (int y = 0; y < height; y++)
                {
                    IntPtr srcRow = IntPtr.Add(data.Scan0, y * data.Stride);
                    IntPtr dstRow = IntPtr.Add(bitsPtr, y * rowBytes);
                    Marshal.Copy(srcRow, row, 0, rowBytes);
                    if (!premultipliedAlpha)
                    {
                        for (int x = 3; x < rowBytes; x += 4)
                            row[x] = 255;
                    }
                    Marshal.Copy(row, 0, dstRow, rowBytes);
                }
            }
            finally
            {
                source.UnlockBits(data);
            }

            return hBitmap;
        }

        public static IntPtr Create32BitDibFromPbgraBytes(byte[] pbgra, int width, int height)
        {
            if (pbgra == null || width <= 0 || height <= 0) return IntPtr.Zero;
            int rowBytes = width * 4;
            if (pbgra.Length < rowBytes * height) return IntPtr.Zero;

            BITMAPINFO bmi = new BITMAPINFO();
            bmi.bmiHeader.biSize = (uint)Marshal.SizeOf(typeof(BITMAPINFOHEADER));
            bmi.bmiHeader.biWidth = width;
            bmi.bmiHeader.biHeight = -height;
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;
            bmi.bmiHeader.biCompression = 0;

            IntPtr bitsPtr;
            IntPtr hBitmap = CreateDIBSection(IntPtr.Zero, ref bmi, 0, out bitsPtr, IntPtr.Zero, 0);
            if (hBitmap == IntPtr.Zero || bitsPtr == IntPtr.Zero)
            {
                if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
                return IntPtr.Zero;
            }

            Marshal.Copy(pbgra, 0, bitsPtr, rowBytes * height);
            return hBitmap;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFOHEADER
        {
            public uint biSize;
            public int biWidth;
            public int biHeight;
            public ushort biPlanes;
            public ushort biBitCount;
            public uint biCompression;
            public uint biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public uint biClrUsed;
            public uint biClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFO
        {
            public BITMAPINFOHEADER bmiHeader;
            public uint bmiColors;
        }

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr CreateDIBSection(
            IntPtr hdc,
            [In] ref BITMAPINFO pbmi,
            uint usage,
            out IntPtr ppvBits,
            IntPtr hSection,
            uint offset);

        [DllImport("gdi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeleteObject(IntPtr hObject);
    }

    internal sealed class ComReadOnlyStream : Stream
    {
        private readonly IStream _stream;
        private readonly long _length;
        private readonly object _lock = new object();

        public ComReadOnlyStream(IStream stream)
        {
            _stream = stream;
            System.Runtime.InteropServices.ComTypes.STATSTG stat;
            _stream.Stat(out stat, 1); // STATFLAG_NONAME
            _length = stat.cbSize;
        }

        public override bool CanRead { get { return true; } }
        public override bool CanSeek { get { return true; } }
        public override bool CanWrite { get { return false; } }
        public override long Length { get { return _length; } }

        public override long Position
        {
            get { return Seek(0, SeekOrigin.Current); }
            set { Seek(value, SeekOrigin.Begin); }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (buffer == null) throw new ArgumentNullException("buffer");
            if (offset < 0 || count < 0 || offset + count > buffer.Length)
                throw new ArgumentOutOfRangeException("count");
            if (count == 0) return 0;

            lock (_lock)
            {
                IntPtr pcbRead = Marshal.AllocCoTaskMem(sizeof(int));
                try
                {
                    if (offset == 0)
                    {
                        _stream.Read(buffer, count, pcbRead);
                    }
                    else
                    {
                        byte[] temp = new byte[count];
                        _stream.Read(temp, count, pcbRead);
                        int readCount = Marshal.ReadInt32(pcbRead);
                        if (readCount > 0)
                            System.Buffer.BlockCopy(temp, 0, buffer, offset, readCount);
                        return readCount;
                    }
                    return Marshal.ReadInt32(pcbRead);
                }
                finally
                {
                    Marshal.FreeCoTaskMem(pcbRead);
                }
            }
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            int dwOrigin;
            switch (origin)
            {
                case SeekOrigin.Begin: dwOrigin = 0; break;
                case SeekOrigin.Current: dwOrigin = 1; break;
                case SeekOrigin.End: dwOrigin = 2; break;
                default: throw new ArgumentOutOfRangeException("origin");
            }

            lock (_lock)
            {
                IntPtr plibNewPosition = Marshal.AllocCoTaskMem(sizeof(long));
                try
                {
                    _stream.Seek(offset, dwOrigin, plibNewPosition);
                    return Marshal.ReadInt64(plibNewPosition);
                }
                finally
                {
                    Marshal.FreeCoTaskMem(plibNewPosition);
                }
            }
        }

        public override void Flush() { }
        public override void SetLength(long value) { throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
    }
}
