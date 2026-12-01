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
                rgba = Resampler.ToBytes(Resampler.Area(Resampler.FromBytes(rgba), srcW, srcH, w, h));
            return new NormalizedImage(Codecs.EncodeJpeg(rgba, w, h, quality), srcW, srcH, w, h);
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

        private static (int w, int h) FitWithin(int srcW, int srcH, int max)
        {
            if (srcW <= max && srcH <= max) return (srcW, srcH);
            double scale = (double)max / System.Math.Max(srcW, srcH);
            return ((int)(srcW * scale), (int)(srcH * scale));
        }
    }
}
