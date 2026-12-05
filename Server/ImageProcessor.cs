using System;

namespace AkerMcp.Server
{
    /// <summary>
    /// A normalized image and the two sizes that matter about it: what came in and what
    /// goes out. The difference between them is the scale a caller has to undo before a
    /// coordinate read off the delivered image means anything on screen.
    /// </summary>
    public readonly struct NormalizedImage
    {
        public NormalizedImage(byte[] bytes, int sourceWidth, int sourceHeight, int width, int height)
        {
            Bytes = bytes;
            SourceWidth = sourceWidth;
            SourceHeight = sourceHeight;
            Width = width;
            Height = height;
        }

        public byte[] Bytes { get; }
        public int SourceWidth { get; }
        public int SourceHeight { get; }
        public int Width { get; }
        public int Height { get; }
    }

    public static class ImageProcessor
    {
        public const int DefaultMaxDimension = 1920;
        public const int DefaultJpegQuality = 85;

        /// <summary>
        /// Decode a capture (PNG/JPEG), resize to fit maxDimension on the longest
        /// side, re-encode as JPEG. Single chokepoint for output normalization.
        /// Cross-platform and pure managed: the codecs are StbImageSharp and StbImageWriteSharp,
        /// the resize the server's own (<see cref="Resampler"/>).
        /// </summary>
        public static byte[] NormalizeToJpeg(byte[] sourceBytes,
            int maxDimension = DefaultMaxDimension, int quality = DefaultJpegQuality)
            => Normalize(sourceBytes, maxDimension, quality).Bytes;

        /// <summary>
        /// The same normalization, reporting the sizes as well. Callers that hand the image
        /// to a model which will point at it need them: the resize happens here, so this is
        /// the only place that knows both numbers.
        /// </summary>
        public static NormalizedImage Normalize(byte[] sourceBytes,
            int maxDimension = DefaultMaxDimension, int quality = DefaultJpegQuality)
        {
            var (rgba, srcW, srcH) = Decode(sourceBytes);
            var (w, h) = FitWithin(srcW, srcH, maxDimension);
            if (w != srcW || h != srcH)
                rgba = Resampler.AreaBytes(rgba, srcW, srcH, w, h);
            OnBlack(rgba);
            return new NormalizedImage(Codecs.EncodeJpeg(rgba, w, h, quality), srcW, srcH, w, h);
        }

        /// <summary>
        /// Returns full-resolution lossless PNG bytes and dimensions for <paramref name="sourceBytes"/>:
        /// keeps original PNG bytes untouched (no re-encoding or downscaling), or encodes to PNG when the source was JPEG.
        /// </summary>
        public static (byte[] png, int width, int height) EnsurePng(byte[] sourceBytes)
        {
            if (IsPng(sourceBytes) && sourceBytes.Length >= 24)
            {
                int w = (sourceBytes[16] << 24) | (sourceBytes[17] << 16) | (sourceBytes[18] << 8) | sourceBytes[19];
                int h = (sourceBytes[20] << 24) | (sourceBytes[21] << 16) | (sourceBytes[22] << 8) | sourceBytes[23];
                if (w > 0 && h > 0)
                    return (sourceBytes, w, h);
            }
            var (rgba, width, height) = Decode(sourceBytes);
            return (Codecs.EncodePng(rgba, width, height), width, height);
        }

        private static bool IsPng(byte[] b) =>
            b != null && b.Length >= 8
            && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47
            && b[4] == 0x0D && b[5] == 0x0A && b[6] == 0x1A && b[7] == 0x0A;

        /// <summary>Whether the file on disk starts with the PNG signature (its first 8 bytes only).</summary>
        public static bool IsPngFile(string path)
        {
            var head = new byte[8];
            using var file = System.IO.File.OpenRead(path);
            var read = 0;
            while (read < head.Length)
            {
                var n = file.Read(head, read, head.Length - read);
                if (n == 0) break;
                read += n;
            }
            return read == head.Length && IsPng(head);
        }

        /// <summary>
        /// A JPEG has no alpha: what is transparent in a capture is shown on black, shrunk or not. The colour of a fully
        /// transparent pixel used to come through when the image kept its size, and black when it was shrunk.
        /// </summary>
        private static void OnBlack(byte[] rgba)
        {
            for (int i = 0; i < rgba.Length; i += 4)
            {
                int a = rgba[i + 3];
                if (a == 255) continue;
                rgba[i] = (byte)((rgba[i] * a + 127) / 255);
                rgba[i + 1] = (byte)((rgba[i + 1] * a + 127) / 255);
                rgba[i + 2] = (byte)((rgba[i + 2] * a + 127) / 255);
            }
        }

        /// <summary>
        /// Only the two formats a capture ever arrives in. Every path that feeds this produces
        /// PNG — the Windows and macOS captures, Unity's EncodeToPNG, Godot's SavePngToBuffer,
        /// Stride's back-buffer save, the plugs' — and IScreenCapture lets a third-party adapter
        /// answer JPEG. The decoder also reads BMP, GIF, PSD, TGA, HDR and PIC: the bytes are
        /// checked for PNG or JPEG before it is called, so no other decoder can be reached,
        /// whatever the bytes claim to be (<see cref="Codecs.DecodePngOrJpeg"/>).
        ///
        /// <para>No metadata is read or carried: stb_image skips a PNG's iCCP and a JPEG's APP
        /// segments, and the JPEG written has none. The JPEG is for a model to look at, not to
        /// colour-manage.</para>
        /// </summary>
        private static (byte[] rgba, int width, int height) Decode(byte[] sourceBytes)
            => Codecs.DecodePngOrJpeg(sourceBytes);

        internal static (int w, int h) FitWithin(int srcW, int srcH, int max)
        {
            max = System.Math.Max(1, max);
            if (srcW <= max && srcH <= max) return (srcW, srcH);
            double scale = (double)max / System.Math.Max(srcW, srcH);
            // At least one pixel a side: a 4000x1 strip shrunk to 1920 wide is 1 high, not 0 (which failed the encode).
            return (System.Math.Max(1, (int)(srcW * scale)), System.Math.Max(1, (int)(srcH * scale)));
        }
    }
}
