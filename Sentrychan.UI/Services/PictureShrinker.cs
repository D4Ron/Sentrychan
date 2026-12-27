using SkiaSharp;
using System;
using System.IO;

namespace Sentrychan.UI.Services;

/// <summary>Small copies of pictures, for the vault's covers and its wall.</summary>
public static class PictureShrinker
{
    public const int Width = 360;

    // A webtoon page can be twenty times as tall as it's wide. Its top is what a card shows.
    private const double TallestShape = 2;

    /// <summary>The picture as a small JPEG, or null when it can't be read or is no bigger already.</summary>
    public static byte[]? Shrink(byte[] picture)
    {
        try
        {
            using var codec = SKCodec.Create(new MemoryStream(picture, writable: false));
            if (codec == null || codec.Info.Width <= 0 || codec.Info.Height <= 0) return null;
            var full = codec.Info;
            if (full.Width <= Width && full.Height <= Width * TallestShape && picture.Length < 60_000) return null;

            // A JPEG can be read at any eighth of its size, which is most of the work saved.
            var near = codec.GetScaledDimensions(Math.Min(1f, (float)Math.Ceiling(Width * 8.0 / full.Width) / 8));
            if (near.Width < Math.Min(Width, full.Width)) near = new SKSizeI(full.Width, full.Height);
            var info = new SKImageInfo(near.Width, near.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var read = new SKBitmap(info);
            read.Erase(SKColors.White);
            if (codec.GetPixels(info, read.GetPixels()) is not (SKCodecResult.Success or SKCodecResult.IncompleteInput)) return null;

            var width = Math.Min(Width, near.Width);
            var shownHeight = Math.Min(near.Height, (int)(near.Width * TallestShape));
            using var small = new SKBitmap(new SKImageInfo(width, Math.Max(1, (int)Math.Round(shownHeight * (double)width / near.Width)), SKColorType.Bgra8888, SKAlphaType.Opaque));
            using (var canvas = new SKCanvas(small))
            using (var paint = new SKPaint { FilterQuality = SKFilterQuality.Medium, IsAntialias = true })
            {
                canvas.Clear(SKColors.White);
                canvas.DrawBitmap(read, new SKRect(0, 0, near.Width, shownHeight), new SKRect(0, 0, small.Width, small.Height), paint);
            }
            using var data = small.Encode(SKEncodedImageFormat.Jpeg, 80);
            return data?.ToArray();
        }
        catch (Exception) { return null; }
    }
}
