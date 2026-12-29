using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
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
    /// Windows Explorer PDF Thumbnail Provider (IThumbnailProvider + IInitializeWithStream)
    /// bundled with Lupik. Powered by Windows' built-in Windows.Data.Pdf renderer (zero external deps).
    /// Runs out-of-process inside dllhost.exe COM surrogate.
    /// </summary>
    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    [Guid(PdfThumbnailProvider.ClsidString)]
    [ProgId("LupikPdfThumb.PdfThumbnailProvider")]
    public sealed class PdfThumbnailProvider : IThumbnailProvider, IInitializeWithStream
    {
        public const string ClsidString = "B8C5E3F2-9D04-4E7B-A6F1-4E20D3E958B7";

        private const int E_FAIL = unchecked((int)0x80004005);

        // Guard against malformed or gigantic PDFs consuming excessive memory in the surrogate.
        private const long MaxInMemoryBytes = 256L * 1024L * 1024L;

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

                Log("GetThumbnail start cx=" + cx);

                byte[] pngBytes = RenderFirstPageToPng(source, cx);
                if (pngBytes == null || pngBytes.Length == 0)
                {
                    Log("RenderFirstPageToPng returned empty");
                    Marshal.ThrowExceptionForHR(E_FAIL);
                    return;
                }

                using (MemoryStream ms = new MemoryStream(pngBytes))
                using (Bitmap bmp = new Bitmap(ms))
                {
                    IntPtr hbmp = Create32BitDibFromBitmap(bmp);
                    if (hbmp == IntPtr.Zero)
                    {
                        Log("Create32BitDibFromBitmap failed");
                        Marshal.ThrowExceptionForHR(E_FAIL);
                        return;
                    }

                    phbmp = hbmp;
                    pdwAlpha = WTS_ALPHATYPE.WTSAT_RGB;
                    Log("GetThumbnail OK " + bmp.Width + "x" + bmp.Height);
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

        private static byte[] RenderFirstPageToPng(IStream comStream, uint targetSize)
        {
            using (ComReadOnlyStream managedStream = new ComReadOnlyStream(comStream))
            {
                long len = managedStream.Length;
                if (len <= 0 || len > MaxInMemoryBytes)
                {
                    Log("Unexpected/unsupported PDF stream length: " + len);
                    return null;
                }

                using (InMemoryRandomAccessStream pdfRas = new InMemoryRandomAccessStream())
                {
                    using (DataWriter writer = new DataWriter(pdfRas.GetOutputStreamAt(0)))
                    {
                        byte[] chunk = new byte[Math.Min(len, 1024 * 1024)];
                        managedStream.Position = 0;
                        long remaining = len;
                        while (remaining > 0)
                        {
                            int toRead = (int)Math.Min(remaining, chunk.Length);
                            int n = managedStream.Read(chunk, 0, toRead);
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
                    return RenderFromRandomAccessStream(pdfRas, targetSize);
                }
            }
        }

        private static byte[] RenderFromRandomAccessStream(IRandomAccessStream pdfStream, uint targetSize)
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

        /// <summary>
        /// Wait synchronously for a WinRT IAsyncOperation without risking STA deadlocks.
        /// </summary>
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

        private static IntPtr Create32BitDibFromBitmap(Bitmap source)
        {
            int width = source.Width;
            int height = source.Height;

            BITMAPINFO bmi = new BITMAPINFO();
            bmi.bmiHeader.biSize = (uint)Marshal.SizeOf(typeof(BITMAPINFOHEADER));
            bmi.bmiHeader.biWidth = width;
            // Negative height creates a top-down DIB matching BitmapData stride order.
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

            Rectangle rect = new Rectangle(0, 0, width, height);
            BitmapData data = source.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                int rowBytes = width * 4;
                byte[] row = new byte[rowBytes];
                for (int y = 0; y < height; y++)
                {
                    IntPtr srcRow = IntPtr.Add(data.Scan0, y * data.Stride);
                    IntPtr dstRow = IntPtr.Add(bitsPtr, y * rowBytes);
                    Marshal.Copy(srcRow, row, 0, rowBytes);
                    // Ensure alpha channel is fully opaque (PDF rendered onto white paper).
                    for (int x = 3; x < rowBytes; x += 4)
                    {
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

        private static void Log(string message)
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

    /// <summary>
    /// Thin managed read-only seekable wrapper around COM IStream.
    /// </summary>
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
