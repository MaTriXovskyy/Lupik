using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace LupikPdfThumb
{
    /// <summary>
    /// Zero-dependency SVG thumbnail renderer powered by Windows 10/11 built-in Direct2D SVG
    /// (ID2D1DeviceContext5::CreateSvgDocument + DrawSvgDocument) and WIC.
    /// No WebView2, no external libraries, renders transparently into 32-bit premultiplied BGRA.
    /// </summary>
    internal static class SvgThumbRenderer
    {
        private static readonly Guid CLSID_WICImagingFactory = new Guid("cacaf262-9370-4615-a13b-9f5539da4c0a");
        private static readonly Guid IID_IWICImagingFactory = new Guid("ec5ec8a9-c395-4314-9c77-54d7a935ff70");
        private static readonly Guid GUID_WICPixelFormat32bppPBGRA = new Guid("6fddc324-4e03-4bfe-b185-3d77768dc910");
        private static readonly Guid IID_ID2D1Factory = new Guid("06152247-6f50-465a-9245-118bfd3b6007");
        private static readonly Guid IID_ID2D1DeviceContext5 = new Guid("7836d248-68cc-4df6-b9e8-de991bf62eb7");

        private const int D2D1_FACTORY_TYPE_SINGLE_THREADED = 0;
        private const int WICBitmapCacheOnLoad = 2;

        // Vtable indices (0-based, including IUnknown slots 0..2)
        private const int WICFactory_CreateBitmap = 17;
        private const int WICBitmap_CopyPixels = 7;
        private const int D2DFactory_CreateWicBitmapRenderTarget = 13;
        private const int D2DRT_Clear = 47;
        private const int D2DRT_BeginDraw = 48;
        private const int D2DRT_EndDraw = 49;
        private const int D2DDC5_CreateSvgDocument = 115;
        private const int D2DDC5_DrawSvgDocument = 116;

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int CreateBitmapDelegate(IntPtr self, uint w, uint h, ref Guid pixelFormat, int option, out IntPtr bitmap);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int CopyPixelsDelegate(IntPtr self, IntPtr prc, uint stride, uint bufferSize, byte[] buffer);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int CreateWicBitmapRTDelegate(IntPtr self, IntPtr wicBitmap, ref D2D1_RENDER_TARGET_PROPERTIES props, out IntPtr rt);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void ClearDelegate(IntPtr self, ref D2D1_COLOR_F color);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void BeginDrawDelegate(IntPtr self);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int EndDrawDelegate(IntPtr self, out ulong tag1, out ulong tag2);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int CreateSvgDocumentDelegate(IntPtr self, [MarshalAs(UnmanagedType.Interface)] IStream inputXmlStream, D2D1_SIZE_F viewportSize, out IntPtr svgDoc);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void DrawSvgDocumentDelegate(IntPtr self, IntPtr svgDoc);

        [StructLayout(LayoutKind.Sequential)]
        private struct D2D1_PIXEL_FORMAT
        {
            public int format;    // DXGI_FORMAT_B8G8R8A8_UNORM = 87
            public int alphaMode; // D2D1_ALPHA_MODE_PREMULTIPLIED = 1
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D2D1_RENDER_TARGET_PROPERTIES
        {
            public int type;      // D2D1_RENDER_TARGET_TYPE_DEFAULT = 0
            public D2D1_PIXEL_FORMAT pixelFormat;
            public float dpiX;
            public float dpiY;
            public int usage;     // 0
            public int minLevel;  // 0
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D2D1_COLOR_F
        {
            public float r, g, b, a;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D2D1_SIZE_F
        {
            public float width, height;
            public D2D1_SIZE_F(float w, float h) { width = w; height = h; }
        }

        public static bool TryRender(byte[] svgBytes, uint targetSize, out IntPtr phbmp, out WTS_ALPHATYPE pdwAlpha)
        {
            phbmp = IntPtr.Zero;
            pdwAlpha = WTS_ALPHATYPE.WTSAT_UNKNOWN;

            int outW, outH;
            byte[] normalizedSvg = NormalizeSvgDimensions(svgBytes, targetSize, out outW, out outH);
            if (normalizedSvg == null || outW <= 0 || outH <= 0)
                return false;

            IntPtr wicFactory = IntPtr.Zero;
            IntPtr wicBitmap = IntPtr.Zero;
            IntPtr d2dFactory = IntPtr.Zero;
            IntPtr rt = IntPtr.Zero;
            IntPtr dc5 = IntPtr.Zero;
            IntPtr svgDoc = IntPtr.Zero;
            IntPtr comStreamPtr = IntPtr.Zero;

            try
            {
                Guid clsidWic = CLSID_WICImagingFactory;
                Guid iidWic = IID_IWICImagingFactory;
                int hr = CoCreateInstance(ref clsidWic, IntPtr.Zero, 1 /* CLSCTX_INPROC_SERVER */, ref iidWic, out wicFactory);
                if (hr < 0 || wicFactory == IntPtr.Zero) return false;

                Guid fmt = GUID_WICPixelFormat32bppPBGRA;
                var createBmp = GetMethod<CreateBitmapDelegate>(wicFactory, WICFactory_CreateBitmap);
                hr = createBmp(wicFactory, (uint)outW, (uint)outH, ref fmt, WICBitmapCacheOnLoad, out wicBitmap);
                if (hr < 0 || wicBitmap == IntPtr.Zero) return false;

                Guid iidFactory = IID_ID2D1Factory;
                hr = D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, ref iidFactory, IntPtr.Zero, out d2dFactory);
                if (hr < 0 || d2dFactory == IntPtr.Zero) return false;

                D2D1_RENDER_TARGET_PROPERTIES props = new D2D1_RENDER_TARGET_PROPERTIES();
                props.type = 0;
                props.pixelFormat.format = 87;    // DXGI_FORMAT_B8G8R8A8_UNORM
                props.pixelFormat.alphaMode = 1;  // D2D1_ALPHA_MODE_PREMULTIPLIED
                props.dpiX = 96f;
                props.dpiY = 96f;

                var createRt = GetMethod<CreateWicBitmapRTDelegate>(d2dFactory, D2DFactory_CreateWicBitmapRenderTarget);
                hr = createRt(d2dFactory, wicBitmap, ref props, out rt);
                if (hr < 0 || rt == IntPtr.Zero) return false;

                Guid iidDc5 = IID_ID2D1DeviceContext5;
                hr = Marshal.QueryInterface(rt, ref iidDc5, out dc5);
                if (hr < 0 || dc5 == IntPtr.Zero) return false;

                // Create IStream over normalized UTF-8 SVG bytes
                comStreamPtr = SHCreateMemStream(normalizedSvg, (uint)normalizedSvg.Length);
                if (comStreamPtr == IntPtr.Zero) return false;
                IStream comStream = (IStream)Marshal.GetObjectForIUnknown(comStreamPtr);

                var createSvg = GetMethod<CreateSvgDocumentDelegate>(dc5, D2DDC5_CreateSvgDocument);
                hr = createSvg(dc5, comStream, new D2D1_SIZE_F(outW, outH), out svgDoc);
                Marshal.ReleaseComObject(comStream);
                if (hr < 0 || svgDoc == IntPtr.Zero)
                {
                    PdfThumbnailProvider.Log("SVG CreateSvgDocument hr=0x" + hr.ToString("X8"));
                    return false;
                }

                var beginDraw = GetMethod<BeginDrawDelegate>(rt, D2DRT_BeginDraw);
                var clear = GetMethod<ClearDelegate>(rt, D2DRT_Clear);
                var drawSvg = GetMethod<DrawSvgDocumentDelegate>(dc5, D2DDC5_DrawSvgDocument);
                var endDraw = GetMethod<EndDrawDelegate>(rt, D2DRT_EndDraw);

                D2D1_COLOR_F transparent = new D2D1_COLOR_F();
                beginDraw(rt);
                clear(rt, ref transparent);
                drawSvg(dc5, svgDoc);
                ulong t1, t2;
                hr = endDraw(rt, out t1, out t2);
                if (hr < 0)
                {
                    PdfThumbnailProvider.Log("SVG EndDraw hr=0x" + hr.ToString("X8"));
                    return false;
                }

                uint stride = (uint)(outW * 4);
                byte[] pixels = new byte[stride * outH];
                var copyPixels = GetMethod<CopyPixelsDelegate>(wicBitmap, WICBitmap_CopyPixels);
                hr = copyPixels(wicBitmap, IntPtr.Zero, stride, (uint)pixels.Length, pixels);
                if (hr < 0) return false;

                phbmp = BitmapUtil.Create32BitDibFromPbgraBytes(pixels, outW, outH);
                if (phbmp == IntPtr.Zero) return false;
                pdwAlpha = WTS_ALPHATYPE.WTSAT_ARGB;
                return true;
            }
            finally
            {
                if (svgDoc != IntPtr.Zero) Marshal.Release(svgDoc);
                if (dc5 != IntPtr.Zero) Marshal.Release(dc5);
                if (rt != IntPtr.Zero) Marshal.Release(rt);
                if (d2dFactory != IntPtr.Zero) Marshal.Release(d2dFactory);
                if (wicBitmap != IntPtr.Zero) Marshal.Release(wicBitmap);
                if (wicFactory != IntPtr.Zero) Marshal.Release(wicFactory);
                if (comStreamPtr != IntPtr.Zero) Marshal.Release(comStreamPtr);
            }
        }

        /// <summary>
        /// Ensures the root &lt;svg&gt; element has an explicit viewBox and pixel width/height scaled to targetSize,
        /// so Direct2D renders the entire graphic fitted cleanly with exact aspect ratio.
        /// </summary>
        private static byte[] NormalizeSvgDimensions(byte[] svgBytes, uint targetSize, out int outW, out int outH)
        {
            outW = 0;
            outH = 0;
            try
            {
                XmlDocument doc = new XmlDocument();
                doc.XmlResolver = null; // never allow external DTD/entity fetches
                XmlReaderSettings settings = new XmlReaderSettings();
                settings.DtdProcessing = DtdProcessing.Ignore;
                settings.XmlResolver = null;

                using (MemoryStream ms = new MemoryStream(svgBytes))
                using (XmlReader xr = XmlReader.Create(ms, settings))
                {
                    doc.Load(xr);
                }

                XmlElement root = doc.DocumentElement;
                if (root == null || !string.Equals(root.LocalName, "svg", StringComparison.OrdinalIgnoreCase))
                    return null;

                double w = ParseSvgLength(root.GetAttribute("width"));
                double h = ParseSvgLength(root.GetAttribute("height"));
                double vx = 0, vy = 0, vw = 0, vh = 0;
                bool hasViewBox = TryParseViewBox(root.GetAttribute("viewBox"), out vx, out vy, out vw, out vh);

                if (hasViewBox && vw > 0 && vh > 0)
                {
                    if (w <= 0 || h <= 0)
                    {
                        w = vw;
                        h = vh;
                    }
                }
                else if (w > 0 && h > 0)
                {
                    vx = 0;
                    vy = 0;
                    vw = w;
                    vh = h;
                    root.SetAttribute("viewBox", string.Format(CultureInfo.InvariantCulture, "0 0 {0} {1}", vw, vh));
                }
                else
                {
                    w = targetSize;
                    h = targetSize;
                    root.SetAttribute("viewBox", string.Format(CultureInfo.InvariantCulture, "0 0 {0} {1}", targetSize, targetSize));
                }

                if (w >= h)
                {
                    outW = (int)targetSize;
                    outH = Math.Max(1, (int)Math.Round(targetSize * (h / w)));
                }
                else
                {
                    outH = (int)targetSize;
                    outW = Math.Max(1, (int)Math.Round(targetSize * (w / h)));
                }

                root.SetAttribute("width", outW.ToString(CultureInfo.InvariantCulture));
                root.SetAttribute("height", outH.ToString(CultureInfo.InvariantCulture));

                using (MemoryStream outMs = new MemoryStream())
                {
                    XmlWriterSettings ws = new XmlWriterSettings();
                    ws.Encoding = new UTF8Encoding(false);
                    ws.OmitXmlDeclaration = true;
                    using (XmlWriter xw = XmlWriter.Create(outMs, ws))
                    {
                        doc.Save(xw);
                    }
                    return outMs.ToArray();
                }
            }
            catch (Exception ex)
            {
                PdfThumbnailProvider.Log("SVG normalize error: " + ex.Message);
                return null;
            }
        }

        private static bool TryParseViewBox(string raw, out double x, out double y, out double w, out double h)
        {
            x = y = w = h = 0;
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string[] parts = Regex.Split(raw.Trim(), @"[\s,]+");
            if (parts.Length < 4) return false;
            return double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out x)
                && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out y)
                && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out w)
                && double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out h)
                && w > 0 && h > 0;
        }

        private static double ParseSvgLength(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return 0;
            raw = raw.Trim();
            if (raw.EndsWith("%", StringComparison.Ordinal)) return 0;
            Match m = Regex.Match(raw, @"^([+-]?\d+(?:\.\d+)?)\s*(px|pt|mm|cm|in|pc)?$", RegexOptions.IgnoreCase);
            if (!m.Success) return 0;
            double v;
            if (!double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out v) || v <= 0)
                return 0;
            string unit = m.Groups[2].Value.ToLowerInvariant();
            if (unit == "pt") return v * (96.0 / 72.0);
            if (unit == "pc") return v * 16.0;
            if (unit == "in") return v * 96.0;
            if (unit == "cm") return v * (96.0 / 2.54);
            if (unit == "mm") return v * (96.0 / 25.4);
            return v;
        }

        private static T GetMethod<T>(IntPtr comObj, int slot) where T : class
        {
            IntPtr vtable = Marshal.ReadIntPtr(comObj);
            IntPtr fnPtr = Marshal.ReadIntPtr(vtable, slot * IntPtr.Size);
            return (T)(object)Marshal.GetDelegateForFunctionPointer(fnPtr, typeof(T));
        }

        [DllImport("ole32.dll")]
        private static extern int CoCreateInstance(
            ref Guid rclsid,
            IntPtr pUnkOuter,
            uint dwClsContext,
            ref Guid riid,
            out IntPtr ppv);

        [DllImport("d2d1.dll")]
        private static extern int D2D1CreateFactory(
            int factoryType,
            ref Guid riid,
            IntPtr pFactoryOptions,
            out IntPtr ppIFactory);

        [DllImport("shlwapi.dll")]
        private static extern IntPtr SHCreateMemStream(byte[] pInit, uint cbInit);
    }
}
