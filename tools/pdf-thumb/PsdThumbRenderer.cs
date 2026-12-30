using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace LupikPdfThumb
{
    /// <summary>
    /// Fast zero-dependency Adobe Photoshop (.psd) thumbnail decoder.
    /// 1) Fast path: extracts embedded JPEG thumbnail resource 1036 (0x040C) or 1033 (0x0409) directly
    ///    without loading layers (handles multi-GB PSDs in a few milliseconds).
    /// 2) Fallback: decodes the flattened composite Image Data section (Raw or PackBits RLE;
    ///    Grayscale, RGB, or CMYK; 8-bit or 16-bit).
    /// </summary>
    internal static class PsdThumbRenderer
    {
        private const int MaxCompositePixels = 64 * 1024 * 1024; // avoid huge allocations on giant PSDs without preview

        public static bool TryRender(Stream stream, uint targetSize, out IntPtr phbmp, out WTS_ALPHATYPE pdwAlpha)
        {
            phbmp = IntPtr.Zero;
            pdwAlpha = WTS_ALPHATYPE.WTSAT_UNKNOWN;

            stream.Position = 0;
            byte[] header = ReadExact(stream, 26);
            if (header == null) return false;
            if (header[0] != (byte)'8' || header[1] != (byte)'B' || header[2] != (byte)'P' || header[3] != (byte)'S')
                return false;

            int version = ReadUInt16BE(header, 4);
            if (version != 1 && version != 2) return false;

            int channels = ReadUInt16BE(header, 12);
            int height = ReadInt32BE(header, 14);
            int width = ReadInt32BE(header, 18);
            int depth = ReadUInt16BE(header, 22);
            int colorMode = ReadUInt16BE(header, 24);

            // Color Mode Data Section
            long colorModeLen = ReadUInt32BE(stream);
            if (colorModeLen < 0 || stream.Position + colorModeLen > stream.Length) return false;
            stream.Seek(colorModeLen, SeekOrigin.Current);

            // Image Resources Section
            long resLen = ReadUInt32BE(stream);
            long resEnd = stream.Position + resLen;
            if (resLen < 0 || resEnd > stream.Length) return false;

            byte[] thumbJpeg = FindEmbeddedThumbnailJpeg(stream, resEnd);
            if (thumbJpeg != null && thumbJpeg.Length > 0)
            {
                using (MemoryStream ms = new MemoryStream(thumbJpeg))
                using (Bitmap raw = new Bitmap(ms))
                using (Bitmap fitted = BitmapUtil.FitWithin(raw, targetSize, false))
                {
                    if (fitted != null)
                    {
                        phbmp = BitmapUtil.Create32BitDibFromBitmap(fitted, false);
                        if (phbmp != IntPtr.Zero)
                        {
                            pdwAlpha = WTS_ALPHATYPE.WTSAT_RGB;
                            return true;
                        }
                    }
                }
            }

            // Seek to end of Image Resources -> Layer and Mask Info Section
            stream.Position = resEnd;
            long layerLen = (version == 2) ? ReadInt64BE(stream) : ReadUInt32BE(stream);
            if (layerLen < 0 || stream.Position + layerLen > stream.Length) return false;
            stream.Seek(layerLen, SeekOrigin.Current);

            // Fallback: decode flattened composite Image Data
            if (width <= 0 || height <= 0 || channels <= 0) return false;
            if (depth != 8 && depth != 16) return false;
            if ((long)width * height > MaxCompositePixels) return false;
            if (colorMode != 1 && colorMode != 3 && colorMode != 4) return false; // Gray, RGB, CMYK

            using (Bitmap composite = DecodeComposite(stream, width, height, channels, depth, colorMode, version))
            {
                if (composite == null) return false;
                bool keepAlpha = (colorMode == 3 && channels >= 4);
                using (Bitmap fitted = BitmapUtil.FitWithin(composite, targetSize, keepAlpha))
                {
                    if (fitted == null) return false;
                    phbmp = BitmapUtil.Create32BitDibFromBitmap(fitted, keepAlpha);
                    if (phbmp == IntPtr.Zero) return false;
                    pdwAlpha = keepAlpha ? WTS_ALPHATYPE.WTSAT_ARGB : WTS_ALPHATYPE.WTSAT_RGB;
                    return true;
                }
            }
        }

        private static byte[] FindEmbeddedThumbnailJpeg(Stream stream, long resEnd)
        {
            while (stream.Position + 12 <= resEnd)
            {
                byte[] sig = ReadExact(stream, 4);
                if (sig == null || sig[0] != (byte)'8' || sig[1] != (byte)'B' || sig[2] != (byte)'I' || sig[3] != (byte)'M')
                    break;

                byte[] idBuf = ReadExact(stream, 2);
                if (idBuf == null) break;
                int id = ReadUInt16BE(idBuf, 0);

                // Pascal string padded to even length (including length byte)
                int nameLen = stream.ReadByte();
                if (nameLen < 0) break;
                int paddedName = ((nameLen + 1) % 2 == 0) ? nameLen : nameLen + 1;
                stream.Seek(paddedName, SeekOrigin.Current);

                long dataLen = ReadUInt32BE(stream);
                if (dataLen < 0) break;
                long dataStart = stream.Position;
                long paddedLen = (dataLen % 2 == 0) ? dataLen : dataLen + 1;

                // 1036 (0x040C) = Photoshop 5.0+ JPEG thumbnail, 1033 (0x0409) = Photoshop 4.0 BGR/JPEG thumbnail
                if ((id == 1036 || id == 1033) && dataLen > 28 && dataStart + dataLen <= resEnd)
                {
                    byte[] thumbData = ReadExact(stream, (int)dataLen);
                    if (thumbData != null)
                    {
                        int fmt = ReadInt32BE(thumbData, 0); // 1 = kJpegRGB
                        if (fmt == 1)
                        {
                            int jpegLen = thumbData.Length - 28;
                            if (jpegLen > 2 && thumbData[28] == 0xFF && thumbData[29] == 0xD8)
                            {
                                byte[] jpeg = new byte[jpegLen];
                                System.Buffer.BlockCopy(thumbData, 28, jpeg, 0, jpegLen);
                                return jpeg;
                            }
                        }
                    }
                }

                stream.Position = dataStart + paddedLen;
            }
            return null;
        }

        private static Bitmap DecodeComposite(Stream stream, int width, int height, int channels, int depth, int colorMode, int version)
        {
            byte[] compBuf = ReadExact(stream, 2);
            if (compBuf == null) return null;
            int compression = ReadUInt16BE(compBuf, 0);
            if (compression != 0 && compression != 1) return null;

            int bytesPerSample = depth / 8;
            int rowBytes = width * bytesPerSample;
            int needChannels = (colorMode == 1) ? Math.Min(channels, 2)
                             : (colorMode == 3) ? Math.Min(channels, 4)
                             : Math.Min(channels, 5); // CMYK (+ optional alpha)

            byte[][] channelData = new byte[needChannels][];
            for (int c = 0; c < needChannels; c++)
                channelData[c] = new byte[width * height];

            if (compression == 0)
            {
                byte[] row = new byte[rowBytes];
                for (int c = 0; c < needChannels; c++)
                {
                    byte[] dst = channelData[c];
                    for (int y = 0; y < height; y++)
                    {
                        if (!ReadInto(stream, row, rowBytes)) return null;
                        int baseOff = y * width;
                        if (bytesPerSample == 1)
                            System.Buffer.BlockCopy(row, 0, dst, baseOff, width);
                        else
                            for (int x = 0; x < width; x++) dst[baseOff + x] = row[x * 2];
                    }
                }
            }
            else
            {
                // PackBits RLE: row byte counts table first
                int countSize = (version == 2) ? 4 : 2;
                int totalRows = channels * height;
                int[] rowCounts = new int[totalRows];
                byte[] table = ReadExact(stream, totalRows * countSize);
                if (table == null) return null;
                for (int i = 0; i < totalRows; i++)
                    rowCounts[i] = (version == 2) ? ReadInt32BE(table, i * 4) : ReadUInt16BE(table, i * 2);

                byte[] decoded = new byte[rowBytes];
                for (int c = 0; c < needChannels; c++)
                {
                    byte[] dst = channelData[c];
                    for (int y = 0; y < height; y++)
                    {
                        int rleLen = rowCounts[c * height + y];
                        if (rleLen < 0) return null;
                        byte[] encoded = ReadExact(stream, rleLen);
                        if (encoded == null) return null;
                        DecodePackBits(encoded, decoded, rowBytes);
                        int baseOff = y * width;
                        if (bytesPerSample == 1)
                            System.Buffer.BlockCopy(decoded, 0, dst, baseOff, width);
                        else
                            for (int x = 0; x < width; x++) dst[baseOff + x] = decoded[x * 2];
                    }
                }
            }

            Bitmap bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            BitmapData data = bmp.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                byte[] bgra = new byte[width * 4];
                for (int y = 0; y < height; y++)
                {
                    int off = y * width;
                    for (int x = 0; x < width; x++)
                    {
                        int p = off + x;
                        byte r, g, b, a = 255;
                        if (colorMode == 1)
                        {
                            r = g = b = channelData[0][p];
                            if (needChannels >= 2) a = channelData[1][p];
                        }
                        else if (colorMode == 3)
                        {
                            r = channelData[0][p];
                            g = (needChannels > 1) ? channelData[1][p] : r;
                            b = (needChannels > 2) ? channelData[2][p] : r;
                            if (needChannels >= 4) a = channelData[3][p];
                        }
                        else
                        {
                            // PSD stores CMYK inverted (0 = full ink, 255 = no ink)
                            float cc = 1f - channelData[0][p] / 255f;
                            float mm = 1f - ((needChannels > 1) ? channelData[1][p] : 255) / 255f;
                            float yy = 1f - ((needChannels > 2) ? channelData[2][p] : 255) / 255f;
                            float kk = 1f - ((needChannels > 3) ? channelData[3][p] : 255) / 255f;
                            r = ClampByte(255f * (1f - cc) * (1f - kk));
                            g = ClampByte(255f * (1f - mm) * (1f - kk));
                            b = ClampByte(255f * (1f - yy) * (1f - kk));
                            if (needChannels >= 5) a = channelData[4][p];
                        }

                        int o = x * 4;
                        bgra[o] = b;
                        bgra[o + 1] = g;
                        bgra[o + 2] = r;
                        bgra[o + 3] = a;
                    }
                    Marshal.Copy(bgra, 0, IntPtr.Add(data.Scan0, y * data.Stride), bgra.Length);
                }
            }
            finally
            {
                bmp.UnlockBits(data);
            }
            return bmp;
        }

        private static void DecodePackBits(byte[] src, byte[] dst, int dstLen)
        {
            int si = 0, di = 0;
            while (si < src.Length && di < dstLen)
            {
                sbyte n = unchecked((sbyte)src[si++]);
                if (n >= 0)
                {
                    int count = n + 1;
                    int copy = Math.Min(count, Math.Min(src.Length - si, dstLen - di));
                    System.Buffer.BlockCopy(src, si, dst, di, copy);
                    si += count;
                    di += copy;
                }
                else if (n != -128)
                {
                    int count = 1 - n;
                    if (si >= src.Length) break;
                    byte val = src[si++];
                    int end = Math.Min(di + count, dstLen);
                    while (di < end) dst[di++] = val;
                }
            }
        }

        private static byte ClampByte(float v)
        {
            if (v <= 0f) return 0;
            if (v >= 255f) return 255;
            return (byte)Math.Round(v);
        }

        private static bool ReadInto(Stream stream, byte[] buf, int count)
        {
            int total = 0;
            while (total < count)
            {
                int n = stream.Read(buf, total, count - total);
                if (n <= 0) return false;
                total += n;
            }
            return true;
        }

        private static byte[] ReadExact(Stream stream, int count)
        {
            byte[] buf = new byte[count];
            return ReadInto(stream, buf, count) ? buf : null;
        }

        private static int ReadUInt16BE(byte[] b, int o)
        {
            return (b[o] << 8) | b[o + 1];
        }

        private static int ReadInt32BE(byte[] b, int o)
        {
            return (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3];
        }

        private static long ReadUInt32BE(Stream s)
        {
            byte[] b = ReadExact(s, 4);
            if (b == null) return -1;
            return ((long)b[0] << 24) | ((long)b[1] << 16) | ((long)b[2] << 8) | b[3];
        }

        private static long ReadInt64BE(Stream s)
        {
            byte[] b = ReadExact(s, 8);
            if (b == null) return -1;
            return ((long)b[0] << 56) | ((long)b[1] << 48) | ((long)b[2] << 40) | ((long)b[3] << 32) |
                   ((long)b[4] << 24) | ((long)b[5] << 16) | ((long)b[6] << 8) | b[7];
        }
    }
}
