using LibVLCSharp.Shared;
using SkiaSharp;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace Sentrychan.UI.Services;

/// <summary>
/// Takes a still from a video without a window and without writing anything to disk: VLC draws into
/// memory here, where its own snapshot would leave a readable picture in a folder.
/// Slow and blocking, so call it off the UI thread.
/// </summary>
public sealed class VideoFrameGrabber : IDisposable
{
    private const int Width = 480;
    private static readonly double[] Places = [0.2, 0.35, 0.5, 0.65];

    private readonly LibVLC _vlc = new("--no-video-title-show", "--quiet", "--no-audio", "--no-spu", "--avcodec-hw=none");

    public sealed record Still(byte[] Jpeg, double DurationSeconds);

    /// <summary>A still from a fifth in, or further on where that's dark; null when the file shows no picture.</summary>
    public Still? Grab(Stream video, CancellationToken ct)
    {
        using var input = new StreamMediaInput(video);
        using var media = new Media(_vlc, input);
        using var player = new MediaPlayer(media);
        using var screen = new Screen();
        screen.Attach(player);
        try
        {
            if (!player.Play()) return null;
            if (!Wait(10_000, () => screen.Frames > 0 && player.Length > 0, player, ct) && screen.Frames == 0) return null;

            var length = player.Length;
            SKBitmap? best = null;
            var brightest = -1.0;
            try
            {
                foreach (var place in length > 0 ? Places : [0])
                {
                    var target = (long)(length * place);
                    if (length > 0) player.Time = target;
                    // The seek lands on a key frame a little before; until then the old place is still drawn.
                    Wait(5_000, () => player.Time >= target - Math.Min(12_000, target / 2), player, ct);
                    var seen = screen.Frames;
                    Wait(3_000, () => screen.Frames > seen + 1, player, ct);

                    var frame = screen.Copy();
                    var light = Brightness(frame);
                    if (light > brightest) { best?.Dispose(); (best, brightest) = (frame, light); }
                    else frame.Dispose();
                    if (brightest > 45) break; // not a fade or a black card
                }
                using var data = best!.Encode(SKEncodedImageFormat.Jpeg, 82);
                return new Still(data.ToArray(), length / 1000.0);
            }
            finally { best?.Dispose(); }
        }
        finally { player.Stop(); } // before the picture's memory goes
    }

    private static bool Wait(int milliseconds, Func<bool> done, MediaPlayer player, CancellationToken ct)
    {
        for (var until = Environment.TickCount64 + milliseconds; Environment.TickCount64 < until; Thread.Sleep(15))
        {
            ct.ThrowIfCancellationRequested();
            if (done()) return true;
            if (player.State is VLCState.Error or VLCState.Ended) return false;
        }
        return false;
    }

    private static double Brightness(SKBitmap frame)
    {
        double sum = 0;
        var n = 0;
        for (var y = 4; y < frame.Height; y += 8)
            for (var x = 4; x < frame.Width; x += 8, n++)
            {
                var c = frame.GetPixel(x, y);
                sum += 0.3 * c.Red + 0.59 * c.Green + 0.11 * c.Blue;
            }
        return n == 0 ? 0 : sum / n;
    }

    public void Dispose() => _vlc.Dispose();

    /// <summary>The memory VLC draws into. Kept alive until the player has stopped.</summary>
    private sealed class Screen : IDisposable
    {
        private readonly object _drawing = new();
        private readonly MediaPlayer.LibVLCVideoFormatCb _format;
        private readonly MediaPlayer.LibVLCVideoCleanupCb _cleanup;
        private readonly MediaPlayer.LibVLCVideoLockCb _lock;
        private readonly MediaPlayer.LibVLCVideoUnlockCb _unlock;
        private readonly MediaPlayer.LibVLCVideoDisplayCb _display;
        private IntPtr _pixels;
        private int _width, _height, _frames;

        public int Frames => Volatile.Read(ref _frames);

        public Screen()
        {
            _format = Format;
            _cleanup = (ref IntPtr _) => { };
            _lock = (_, planes) => { Monitor.Enter(_drawing); Marshal.WriteIntPtr(planes, _pixels); return IntPtr.Zero; };
            _unlock = (_, _, _) => Monitor.Exit(_drawing);
            _display = (_, _) => Interlocked.Increment(ref _frames);
        }

        public void Attach(MediaPlayer player)
        {
            player.SetVideoFormatCallbacks(_format, _cleanup);
            player.SetVideoCallbacks(_lock, _unlock, _display);
        }

        private uint Format(ref IntPtr opaque, IntPtr chroma, ref uint width, ref uint height, ref uint pitches, ref uint lines)
        {
            lock (_drawing)
            {
                Marshal.Copy("RV32"u8.ToArray(), 0, chroma, 4);
                (_width, _height) = (Width, Math.Clamp((int)(height * (long)Width / Math.Max(1, width)), 2, Width * 3) & ~1);
                (width, height, pitches, lines) = ((uint)_width, (uint)_height, (uint)_width * 4, (uint)_height);
                if (_pixels != IntPtr.Zero) Marshal.FreeHGlobal(_pixels);
                _pixels = Marshal.AllocHGlobal(_width * _height * 4 + 64);
                return 1;
            }
        }

        public SKBitmap Copy()
        {
            lock (_drawing)
            {
                var copy = new SKBitmap(new SKImageInfo(_width, _height, SKColorType.Bgra8888, SKAlphaType.Opaque));
                using var drawn = new SKPixmap(copy.Info, _pixels, _width * 4);
                drawn.ReadPixels(copy.Info, copy.GetPixels(), copy.RowBytes, 0, 0);
                return copy;
            }
        }

        public void Dispose()
        {
            lock (_drawing)
            {
                if (_pixels != IntPtr.Zero) Marshal.FreeHGlobal(_pixels);
                _pixels = IntPtr.Zero;
            }
        }
    }
}
