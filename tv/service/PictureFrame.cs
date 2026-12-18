using System;

namespace Service
{
    // A small downsampled picture of the whole video (the full frame for HyperHDR, #74): Width ×
    // Height pixels, 3 bytes each (RGB), row-major from the top-left. Never changed once handed out.
    // MeanRgb is the average of all channels (0–255), for HyperHdrFeed's dark check.
    sealed class PictureFrame
    {
        public const int MaxWidth = 160, MaxHeight = 90;

        public int Width { get; }
        public int Height { get; }
        public byte[] Rgb { get; }
        public int MeanRgb { get; }

        public PictureFrame(int width, int height, byte[] rgb)
        {
            if (width < 1 || height < 1 || width > MaxWidth || height > MaxHeight)
                throw new ArgumentOutOfRangeException(nameof(width), $"{width}×{height} is outside 1×1..{MaxWidth}×{MaxHeight}");
            if (rgb == null || rgb.Length != width * height * 3)
                throw new ArgumentException($"expected {width * height * 3} bytes, got {rgb?.Length ?? 0}", nameof(rgb));
            Width = width;
            Height = height;
            Rgb = rgb;
            long sum = 0;
            foreach (byte b in rgb) sum += b;
            MeanRgb = (int)(sum / rgb.Length);
        }
    }
}
