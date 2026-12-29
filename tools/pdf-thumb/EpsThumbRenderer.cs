using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace LupikPdfThumb
{
    /// <summary>
    /// Zero-dependency EPS / legacy PostScript thumbnail renderer.
    /// 1) Binary DOS EPS (C5 D0 D3 C6) embedded TIFF preview (instant, exact).
    /// 2) Binary DOS EPS embedded WMF preview.
    /// 3) ASCII %%BeginPreview hex raster preview.
    /// 4) Compact safe PostScript vector preview fallback for preview-less EPS files.
    /// </summary>
    internal static class EpsThumbRenderer
    {
        public static bool TryRender(byte[] file, uint targetSize, out IntPtr phbmp, out WTS_ALPHATYPE pdwAlpha)
        {
            phbmp = IntPtr.Zero;
            pdwAlpha = WTS_ALPHATYPE.WTSAT_UNKNOWN;
            if (file == null || file.Length < 10) return false;

            byte[] ps = file;
            if (file.Length >= 30 && file[0] == 0xC5 && file[1] == 0xD0 && file[2] == 0xD3 && file[3] == 0xC6)
            {
                int psStart = BitConverter.ToInt32(file, 4);
                int psLen = BitConverter.ToInt32(file, 8);
                int wmfStart = BitConverter.ToInt32(file, 12);
                int wmfLen = BitConverter.ToInt32(file, 16);
                int tiffStart = BitConverter.ToInt32(file, 20);
                int tiffLen = BitConverter.ToInt32(file, 24);

                // 1) Embedded TIFF preview (standard in Illustrator / Photoshop / CorelDRAW)
                if (tiffStart > 0 && tiffLen > 0 && (long)tiffStart + tiffLen <= file.Length)
                {
                    if (TryRenderImageSlice(file, tiffStart, tiffLen, targetSize, out phbmp, out pdwAlpha))
                        return true;
                }

                // 2) Embedded WMF preview
                if (wmfStart > 0 && wmfLen > 0 && (long)wmfStart + wmfLen <= file.Length)
                {
                    if (TryRenderWmfSlice(file, wmfStart, wmfLen, targetSize, out phbmp, out pdwAlpha))
                        return true;
                }

                if (psStart > 0 && psLen > 0 && (long)psStart + psLen <= file.Length)
                {
                    ps = new byte[psLen];
                    System.Buffer.BlockCopy(file, psStart, ps, 0, psLen);
                }
            }

            // 3) ASCII %%BeginPreview hex preview
            if (TryRenderAsciiPreview(ps, targetSize, out phbmp, out pdwAlpha))
                return true;

            // 4) Compact vector fallback for preview-less EPS
            using (Bitmap vec = MiniEpsVectorRenderer.TryRender(ps, targetSize))
            {
                if (vec != null)
                {
                    phbmp = BitmapUtil.Create32BitDibFromBitmap(vec, false);
                    if (phbmp != IntPtr.Zero)
                    {
                        pdwAlpha = WTS_ALPHATYPE.WTSAT_RGB;
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool TryRenderImageSlice(byte[] data, int start, int len, uint targetSize, out IntPtr phbmp, out WTS_ALPHATYPE pdwAlpha)
        {
            phbmp = IntPtr.Zero;
            pdwAlpha = WTS_ALPHATYPE.WTSAT_UNKNOWN;
            try
            {
                using (MemoryStream ms = new MemoryStream(data, start, len, false))
                using (Bitmap raw = new Bitmap(ms))
                using (Bitmap fitted = BitmapUtil.FitWithin(raw, targetSize, false))
                {
                    if (fitted == null) return false;
                    phbmp = BitmapUtil.Create32BitDibFromBitmap(fitted, false);
                    if (phbmp == IntPtr.Zero) return false;
                    pdwAlpha = WTS_ALPHATYPE.WTSAT_RGB;
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        private static bool TryRenderWmfSlice(byte[] data, int start, int len, uint targetSize, out IntPtr phbmp, out WTS_ALPHATYPE pdwAlpha)
        {
            phbmp = IntPtr.Zero;
            pdwAlpha = WTS_ALPHATYPE.WTSAT_UNKNOWN;
            try
            {
                using (MemoryStream ms = new MemoryStream(data, start, len, false))
                using (Metafile mf = new Metafile(ms))
                {
                    int sw = Math.Max(1, mf.Width);
                    int sh = Math.Max(1, mf.Height);
                    int dw, dh;
                    if (sw >= sh)
                    {
                        dw = (int)targetSize;
                        dh = Math.Max(1, (int)Math.Round(targetSize * (double)sh / sw));
                    }
                    else
                    {
                        dh = (int)targetSize;
                        dw = Math.Max(1, (int)Math.Round(targetSize * (double)sw / sh));
                    }
                    using (Bitmap bmp = new Bitmap(dw, dh, PixelFormat.Format32bppArgb))
                    using (Graphics g = Graphics.FromImage(bmp))
                    {
                        g.SmoothingMode = SmoothingMode.HighQuality;
                        g.Clear(Color.White);
                        g.DrawImage(mf, 0, 0, dw, dh);
                        phbmp = BitmapUtil.Create32BitDibFromBitmap(bmp, false);
                        if (phbmp == IntPtr.Zero) return false;
                        pdwAlpha = WTS_ALPHATYPE.WTSAT_RGB;
                        return true;
                    }
                }
            }
            catch
            {
                return false;
            }
        }

        private static bool TryRenderAsciiPreview(byte[] ps, uint targetSize, out IntPtr phbmp, out WTS_ALPHATYPE pdwAlpha)
        {
            phbmp = IntPtr.Zero;
            pdwAlpha = WTS_ALPHATYPE.WTSAT_UNKNOWN;
            try
            {
                int headLen = Math.Min(ps.Length, 256 * 1024);
                string head = Encoding.ASCII.GetString(ps, 0, headLen);
                Match m = Regex.Match(head, @"%%BeginPreview:\s*(\d+)\s+(\d+)\s+(\d+)\s+(\d+)");
                if (!m.Success) return false;

                int w = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                int h = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                int depth = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
                if (w <= 0 || h <= 0 || w > 4096 || h > 4096) return false;
                if (depth != 1 && depth != 2 && depth != 4 && depth != 8) return false;

                int startIdx = m.Index + m.Length;
                int endIdx = head.IndexOf("%%EndPreview", startIdx, StringComparison.Ordinal);
                if (endIdx < 0) endIdx = head.Length;

                StringBuilder hex = new StringBuilder((endIdx - startIdx));
                for (int i = startIdx; i < endIdx; i++)
                {
                    char c = head[i];
                    if ((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'))
                        hex.Append(c);
                }

                int totalBytes = hex.Length / 2;
                byte[] rawBytes = new byte[totalBytes];
                for (int i = 0; i < totalBytes; i++)
                    rawBytes[i] = byte.Parse(hex.ToString(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);

                int rowBytes = (w * depth + 7) / 8;
                if (rawBytes.Length < rowBytes * h) return false;

                using (Bitmap bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb))
                {
                    BitmapData bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                    try
                    {
                        byte[] line = new byte[w * 4];
                        int mask = (1 << depth) - 1;
                        for (int y = 0; y < h; y++)
                        {
                            int rOff = y * rowBytes;
                            for (int x = 0; x < w; x++)
                            {
                                int bitPos = x * depth;
                                int bi = rOff + (bitPos >> 3);
                                int shift = 8 - depth - (bitPos & 7);
                                int val = (rawBytes[bi] >> shift) & mask;
                                // PostScript %%BeginPreview: 1 = black, 0 = white
                                byte gray = (byte)(255 - (val * 255 / mask));
                                int lo = x * 4;
                                line[lo] = gray;
                                line[lo + 1] = gray;
                                line[lo + 2] = gray;
                                line[lo + 3] = 255;
                            }
                            Marshal.Copy(line, 0, IntPtr.Add(bd.Scan0, y * bd.Stride), line.Length);
                        }
                    }
                    finally
                    {
                        bmp.UnlockBits(bd);
                    }

                    using (Bitmap fitted = BitmapUtil.FitWithin(bmp, targetSize, false))
                    {
                        if (fitted == null) return false;
                        phbmp = BitmapUtil.Create32BitDibFromBitmap(fitted, false);
                        if (phbmp == IntPtr.Zero) return false;
                        pdwAlpha = WTS_ALPHATYPE.WTSAT_RGB;
                        return true;
                    }
                }
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Compact safe PostScript vector fallback for pure-vector EPS files that carry no embedded preview.
    /// Supports BoundingBox, common path/shape/transform/color commands, fill/stroke/rectfill/rectstroke.
    /// Returns null if nothing was painted (so Explorer falls back to the normal EPS icon).
    /// </summary>
    internal static class MiniEpsVectorRenderer
    {
        private struct GState
        {
            public Matrix Transform;
            public Color Color;
            public float LineWidth;
            public LineCap LineCap;
            public LineJoin LineJoin;
        }

        public static Bitmap TryRender(byte[] ps, uint targetSize)
        {
            RectangleF box;
            if (!TryGetBoundingBox(ps, out box))
                return null;

            double longest = Math.Max(box.Width, box.Height);
            if (longest < 1) return null;
            float scale = (float)(targetSize / longest);
            int pw = Math.Max(1, (int)Math.Round(box.Width * scale));
            int ph = Math.Max(1, (int)Math.Round(box.Height * scale));

            int parseLen = Math.Min(ps.Length, 512 * 1024);
            string text = Encoding.GetEncoding("ISO-8859-1").GetString(ps, 0, parseLen);

            Bitmap bmp = new Bitmap(pw, ph, PixelFormat.Format32bppArgb);
            int paintCount = 0;

            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.Clear(Color.White);

                // PostScript origin bottom-left Y-up -> GDI+ top-left Y-down
                Matrix baseTransform = new Matrix(scale, 0, 0, -scale, -box.X * scale, (box.Y + box.Height) * scale);
                Stack<GState> states = new Stack<GState>();
                GState st = new GState
                {
                    Transform = baseTransform,
                    Color = Color.Black,
                    LineWidth = 1f,
                    LineCap = LineCap.Flat,
                    LineJoin = LineJoin.Miter
                };

                GraphicsPath path = new GraphicsPath();
                PointF current = new PointF(0, 0);
                bool hasCurrent = false;
                Stack<object> stack = new Stack<object>();
                Dictionary<string, List<string>> defs = new Dictionary<string, List<string>>();
                List<string> tokens = Tokenize(text);

                int steps = 0;
                const int maxSteps = 50000;
                ExecTokens(tokens, 0, tokens.Count, g, states, ref st, ref path, ref current, ref hasCurrent, stack, defs, ref paintCount, ref steps, maxSteps, 0);

                path.Dispose();
                baseTransform.Dispose();
            }

            if (paintCount == 0)
            {
                bmp.Dispose();
                return null;
            }
            return bmp;
        }

        private static void ExecTokens(
            List<string> tokens, int start, int end,
            Graphics g, Stack<GState> states, ref GState st,
            ref GraphicsPath path, ref PointF current, ref bool hasCurrent,
            Stack<object> stack, Dictionary<string, List<string>> defs,
            ref int paintCount, ref int steps, int maxSteps, int depth)
        {
            if (depth > 8) return;

            for (int i = start; i < end && steps < maxSteps; i++)
            {
                steps++;
                string tok = tokens[i];
                if (tok.Length == 0) continue;

                // Procedure literal { ... }
                if (tok == "{")
                {
                    int close = FindMatchingBrace(tokens, i);
                    if (close < 0) break;
                    List<string> proc = tokens.GetRange(i + 1, close - i - 1);
                    stack.Push(proc);
                    i = close;
                    continue;
                }

                // String literal (...)
                if (tok[0] == '(')
                {
                    stack.Push(tok.Substring(1, Math.Max(0, tok.Length - 2)));
                    continue;
                }

                // Name literal /foo
                if (tok[0] == '/')
                {
                    stack.Push(tok);
                    continue;
                }

                // Array [ ... ]
                if (tok == "[" || tok == "]")
                {
                    continue;
                }

                // Number
                double num;
                if (double.TryParse(tok, NumberStyles.Float, CultureInfo.InvariantCulture, out num))
                {
                    stack.Push(num);
                    continue;
                }

                // Dictionary brackets / skip headers
                if (tok == "<<" || tok == ">>") continue;

                // User-defined procedure
                List<string> userProc;
                if (defs.TryGetValue(tok, out userProc))
                {
                    ExecTokens(userProc, 0, userProc.Count, g, states, ref st, ref path, ref current, ref hasCurrent, stack, defs, ref paintCount, ref steps, maxSteps, depth + 1);
                    continue;
                }

                switch (tok)
                {
                    case "def":
                        if (stack.Count >= 2)
                        {
                            object val = stack.Pop();
                            object key = stack.Pop();
                            string ks = key as string;
                            List<string> pv = val as List<string>;
                            if (ks != null && ks.StartsWith("/") && pv != null && defs.Count < 128)
                                defs[ks.Substring(1)] = pv;
                            else if (ks != null && ks.StartsWith("/") && val is double)
                                defs[ks.Substring(1)] = new List<string> { ((double)val).ToString(CultureInfo.InvariantCulture) };
                        }
                        break;
                    case "bind":
                    case "begin":
                    case "end":
                    case "dict":
                    case "showpage":
                    case "exch":
                        if (tok == "exch" && stack.Count >= 2) { object a = stack.Pop(), b = stack.Pop(); stack.Push(a); stack.Push(b); }
                        if (tok == "dict" && stack.Count >= 1) stack.Pop();
                        break;
                    case "pop":
                        if (stack.Count >= 1) stack.Pop();
                        break;
                    case "dup":
                        if (stack.Count >= 1) stack.Push(stack.Peek());
                        break;
                    case "neg":
                        if (stack.Count >= 1 && stack.Peek() is double) stack.Push(-(double)stack.Pop());
                        break;
                    case "add":
                        if (stack.Count >= 2) { double b = PopNum(stack), a = PopNum(stack); stack.Push(a + b); }
                        break;
                    case "sub":
                        if (stack.Count >= 2) { double b = PopNum(stack), a = PopNum(stack); stack.Push(a - b); }
                        break;
                    case "mul":
                        if (stack.Count >= 2) { double b = PopNum(stack), a = PopNum(stack); stack.Push(a * b); }
                        break;
                    case "div":
                        if (stack.Count >= 2) { double b = PopNum(stack), a = PopNum(stack); stack.Push(b != 0 ? a / b : 0); }
                        break;
                    case "for":
                        if (stack.Count >= 4)
                        {
                            List<string> proc = stack.Pop() as List<string>;
                            double limit = PopNum(stack);
                            double inc = PopNum(stack);
                            double cur = PopNum(stack);
                            if (proc != null && inc != 0)
                            {
                                int guard = 0;
                                while (guard++ < 200 && steps < maxSteps && ((inc > 0 && cur <= limit + 1e-6) || (inc < 0 && cur >= limit - 1e-6)))
                                {
                                    stack.Push(cur);
                                    ExecTokens(proc, 0, proc.Count, g, states, ref st, ref path, ref current, ref hasCurrent, stack, defs, ref paintCount, ref steps, maxSteps, depth + 1);
                                    cur += inc;
                                }
                            }
                        }
                        break;
                    case "repeat":
                        if (stack.Count >= 2)
                        {
                            List<string> proc = stack.Pop() as List<string>;
                            int count = (int)Math.Min(Math.Max(0, PopNum(stack)), 200);
                            if (proc != null)
                            {
                                for (int r = 0; r < count && steps < maxSteps; r++)
                                    ExecTokens(proc, 0, proc.Count, g, states, ref st, ref path, ref current, ref hasCurrent, stack, defs, ref paintCount, ref steps, maxSteps, depth + 1);
                            }
                        }
                        break;
                    case "gsave":
                    case "q":
                        states.Push(new GState
                        {
                            Transform = st.Transform.Clone(),
                            Color = st.Color,
                            LineWidth = st.LineWidth,
                            LineCap = st.LineCap,
                            LineJoin = st.LineJoin
                        });
                        break;
                    case "grestore":
                    case "Q":
                        if (states.Count > 0)
                        {
                            st.Transform.Dispose();
                            st = states.Pop();
                        }
                        break;
                    case "translate":
                        if (stack.Count >= 2)
                        {
                            float ty = (float)PopNum(stack), tx = (float)PopNum(stack);
                            st.Transform.Translate(tx, ty, MatrixOrder.Prepend);
                        }
                        break;
                    case "scale":
                        if (stack.Count >= 2)
                        {
                            float sy = (float)PopNum(stack), sx = (float)PopNum(stack);
                            st.Transform.Scale(sx, sy, MatrixOrder.Prepend);
                        }
                        break;
                    case "rotate":
                        if (stack.Count >= 1)
                        {
                            float ang = (float)PopNum(stack);
                            using (Matrix inv = new Matrix())
                            {
                                inv.Rotate(-ang);
                                if (path.PointCount > 0)
                                    path.Transform(inv);
                                if (hasCurrent)
                                {
                                    PointF[] pt = new PointF[] { current };
                                    inv.TransformPoints(pt);
                                    current = pt[0];
                                }
                            }
                            st.Transform.Rotate(ang, MatrixOrder.Prepend);
                        }
                        break;
                    case "setgray":
                        if (stack.Count >= 1)
                        {
                            byte v = ToByte(PopNum(stack));
                            st.Color = Color.FromArgb(255, v, v, v);
                        }
                        break;
                    case "setrgbcolor":
                        if (stack.Count >= 3)
                        {
                            byte b = ToByte(PopNum(stack)), gg = ToByte(PopNum(stack)), r = ToByte(PopNum(stack));
                            st.Color = Color.FromArgb(255, r, gg, b);
                        }
                        break;
                    case "setcmykcolor":
                        if (stack.Count >= 4)
                        {
                            double k = PopNum(stack), y = PopNum(stack), m = PopNum(stack), c = PopNum(stack);
                            st.Color = Color.FromArgb(255, ToByte((1 - c) * (1 - k)), ToByte((1 - m) * (1 - k)), ToByte((1 - y) * (1 - k)));
                        }
                        break;
                    case "setlinewidth":
                        if (stack.Count >= 1) st.LineWidth = Math.Max(0.1f, (float)PopNum(stack));
                        break;
                    case "setlinecap":
                        if (stack.Count >= 1)
                        {
                            int cap = (int)PopNum(stack);
                            st.LineCap = (cap == 1) ? LineCap.Round : (cap == 2) ? LineCap.Square : LineCap.Flat;
                        }
                        break;
                    case "setlinejoin":
                        if (stack.Count >= 1)
                        {
                            int j = (int)PopNum(stack);
                            st.LineJoin = (j == 1) ? LineJoin.Round : (j == 2) ? LineJoin.Bevel : LineJoin.Miter;
                        }
                        break;
                    case "newpath":
                        path.Reset();
                        hasCurrent = false;
                        break;
                    case "moveto":
                    case "m":
                        if (stack.Count >= 2)
                        {
                            float y = (float)PopNum(stack), x = (float)PopNum(stack);
                            path.StartFigure();
                            current = new PointF(x, y);
                            hasCurrent = true;
                        }
                        break;
                    case "rmoveto":
                        if (stack.Count >= 2 && hasCurrent)
                        {
                            float dy = (float)PopNum(stack), dx = (float)PopNum(stack);
                            path.StartFigure();
                            current = new PointF(current.X + dx, current.Y + dy);
                        }
                        break;
                    case "lineto":
                    case "l":
                        if (stack.Count >= 2)
                        {
                            float y = (float)PopNum(stack), x = (float)PopNum(stack);
                            PointF next = new PointF(x, y);
                            if (hasCurrent) path.AddLine(current, next);
                            current = next;
                            hasCurrent = true;
                        }
                        break;
                    case "rlineto":
                        if (stack.Count >= 2 && hasCurrent)
                        {
                            float dy = (float)PopNum(stack), dx = (float)PopNum(stack);
                            PointF next = new PointF(current.X + dx, current.Y + dy);
                            path.AddLine(current, next);
                            current = next;
                        }
                        break;
                    case "curveto":
                    case "c":
                        if (stack.Count >= 6 && hasCurrent)
                        {
                            float y3 = (float)PopNum(stack), x3 = (float)PopNum(stack);
                            float y2 = (float)PopNum(stack), x2 = (float)PopNum(stack);
                            float y1 = (float)PopNum(stack), x1 = (float)PopNum(stack);
                            PointF p3 = new PointF(x3, y3);
                            path.AddBezier(current, new PointF(x1, y1), new PointF(x2, y2), p3);
                            current = p3;
                        }
                        break;
                    case "arc":
                    case "arcn":
                        if (stack.Count >= 5)
                        {
                            float a2 = (float)PopNum(stack), a1 = (float)PopNum(stack);
                            float rad = (float)PopNum(stack);
                            float cy = (float)PopNum(stack), cx = (float)PopNum(stack);
                            if (rad > 0)
                            {
                                float sweep = (tok == "arc") ? (a2 - a1) : (a2 - a1);
                                if (tok == "arc" && sweep <= 0) sweep += 360f;
                                if (tok == "arcn" && sweep >= 0) sweep -= 360f;
                                path.AddArc(cx - rad, cy - rad, rad * 2f, rad * 2f, a1, sweep);
                                double rad2 = a2 * Math.PI / 180.0;
                                current = new PointF(cx + rad * (float)Math.Cos(rad2), cy + rad * (float)Math.Sin(rad2));
                                hasCurrent = true;
                            }
                        }
                        break;
                    case "closepath":
                    case "h":
                        path.CloseFigure();
                        break;
                    case "fill":
                    case "eofill":
                        if (path.PointCount > 0)
                        {
                            path.FillMode = (tok == "eofill") ? FillMode.Alternate : FillMode.Winding;
                            g.Transform = st.Transform;
                            using (SolidBrush br = new SolidBrush(st.Color))
                                g.FillPath(br, path);
                            paintCount++;
                            path.Reset();
                            hasCurrent = false;
                        }
                        break;
                    case "stroke":
                        if (path.PointCount > 0)
                        {
                            g.Transform = st.Transform;
                            using (Pen pen = new Pen(st.Color, st.LineWidth))
                            {
                                pen.StartCap = st.LineCap;
                                pen.EndCap = st.LineCap;
                                pen.LineJoin = st.LineJoin;
                                g.DrawPath(pen, path);
                            }
                            paintCount++;
                            path.Reset();
                            hasCurrent = false;
                        }
                        break;
                    case "rectfill":
                        if (stack.Count >= 4)
                        {
                            float h = (float)PopNum(stack), w = (float)PopNum(stack), y = (float)PopNum(stack), x = (float)PopNum(stack);
                            g.Transform = st.Transform;
                            using (SolidBrush br = new SolidBrush(st.Color))
                                g.FillRectangle(br, x, y, w, h);
                            paintCount++;
                        }
                        break;
                    case "rectstroke":
                        if (stack.Count >= 4)
                        {
                            float h = (float)PopNum(stack), w = (float)PopNum(stack), y = (float)PopNum(stack), x = (float)PopNum(stack);
                            g.Transform = st.Transform;
                            using (Pen pen = new Pen(st.Color, st.LineWidth))
                                g.DrawRectangle(pen, x, y, w, h);
                            paintCount++;
                        }
                        break;
                }
            }
        }

        private static double PopNum(Stack<object> stack)
        {
            if (stack.Count == 0) return 0;
            object o = stack.Pop();
            if (o is double) return (double)o;
            return 0;
        }

        private static byte ToByte(double v)
        {
            if (v <= 0) return 0;
            if (v >= 1) return 255;
            return (byte)Math.Round(v * 255.0);
        }

        private static int FindMatchingBrace(List<string> tokens, int openIdx)
        {
            int depth = 0;
            for (int i = openIdx; i < tokens.Count; i++)
            {
                if (tokens[i] == "{") depth++;
                else if (tokens[i] == "}") { depth--; if (depth == 0) return i; }
            }
            return -1;
        }

        private static List<string> Tokenize(string text)
        {
            List<string> list = new List<string>();
            int i = 0, n = text.Length;
            while (i < n)
            {
                char c = text[i];
                if (char.IsWhiteSpace(c)) { i++; continue; }
                if (c == '%')
                {
                    while (i < n && text[i] != '\n' && text[i] != '\r') i++;
                    continue;
                }
                if (c == '{' || c == '}' || c == '[' || c == ']')
                {
                    list.Add(c.ToString());
                    i++;
                    continue;
                }
                if (c == '(')
                {
                    int start = i++, depth = 1;
                    while (i < n && depth > 0)
                    {
                        if (text[i] == '\\') { i += 2; continue; }
                        if (text[i] == '(') depth++;
                        else if (text[i] == ')') depth--;
                        i++;
                    }
                    list.Add(text.Substring(start, Math.Min(i, n) - start));
                    continue;
                }
                if (c == '<' && i + 1 < n && text[i + 1] == '<') { list.Add("<<"); i += 2; continue; }
                if (c == '>' && i + 1 < n && text[i + 1] == '>') { list.Add(">>"); i += 2; continue; }
                int s = i;
                while (i < n && !char.IsWhiteSpace(text[i]) && text[i] != '%' && text[i] != '{' && text[i] != '}' &&
                       text[i] != '[' && text[i] != ']' && text[i] != '(' && text[i] != ')' &&
                       !(text[i] == '<' && i + 1 < n && text[i + 1] == '<') &&
                       !(text[i] == '>' && i + 1 < n && text[i + 1] == '>'))
                {
                    i++;
                }
                if (i > s) list.Add(text.Substring(s, i - s));
                else i++;
            }
            return list;
        }

        private static bool TryGetBoundingBox(byte[] ps, out RectangleF box)
        {
            box = RectangleF.Empty;
            string head = Encoding.ASCII.GetString(ps, 0, Math.Min(ps.Length, 64 * 1024));
            string tail = (ps.Length > 64 * 1024) ? Encoding.ASCII.GetString(ps, ps.Length - 16 * 1024, 16 * 1024) : "";

            string[] keys = { "%%HiResBoundingBox:", "%%BoundingBox:" };
            string[] chunks = { head, tail };
            foreach (string key in keys)
            {
                foreach (string chunk in chunks)
                {
                    Match m = Regex.Match(chunk, Regex.Escape(key) + @"\s*([-\d.]+)\s+([-\d.]+)\s+([-\d.]+)\s+([-\d.]+)");
                    if (m.Success)
                    {
                        float x1, y1, x2, y2;
                        if (float.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out x1)
                            && float.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out y1)
                            && float.TryParse(m.Groups[3].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out x2)
                            && float.TryParse(m.Groups[4].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out y2)
                            && x2 > x1 && y2 > y1)
                        {
                            box = new RectangleF(x1, y1, x2 - x1, y2 - y1);
                            return true;
                        }
                    }
                }
            }
            return false;
        }
    }
}
