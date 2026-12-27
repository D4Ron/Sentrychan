using Sentrychan.UI.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Sentrychan.UI.ViewModels;

// Stills for the videos, made one at a time while the page is open and kept encrypted in the vault.
public sealed partial class VaultViewModel
{
    private readonly HashSet<string> _noStill = []; // tried this session; the file shows no picture
    private CancellationTokenSource? _stillsCts;
    private bool _stillsAgain;

    private void StartThumbnails()
    {
        // Left and opened again before the last one had stopped.
        if (_stillsCts is { IsCancellationRequested: true }) { _stillsAgain = true; return; }
        if (_vault != null && _stillsCts == null && VideoSupport.IsAvailable && NextWithoutStill() != null) _ = MakeThumbnailsAsync();
    }

    /// <summary>Called when the page is left or locked: nothing here goes on behind it.</summary>
    public void StopThumbnails()
    {
        _stillsAgain = false;
        _stillsCts?.Cancel();
        StopCovers();
        StopSlides();
    }

    // The ones in view order first; the list may have changed since the last one was made.
    private VaultItemVm? NextWithoutStill() =>
        Videos.Concat(_allVideos).FirstOrDefault(v => v.ThumbUrl == null && !_noStill.Contains(v.Entry.Id));

    public async Task MakeThumbnailsAsync()
    {
        var cts = _stillsCts = new CancellationTokenSource();
        VideoFrameGrabber? grabber = null;
        try
        {
            // Loading VLC on the UI thread freezes the app.
            grabber = await Task.Run(() => new VideoFrameGrabber());
            while (!cts.IsCancellationRequested && NextWithoutStill() is { } video)
            {
                var id = video.Entry.Id;
                try
                {
                    var still = await Task.Run(() =>
                    {
                        using var file = _vault!.OpenRead(id);
                        return grabber.Grab(file, cts.Token);
                    });
                    if (still == null) { _noStill.Add(id); continue; }
                    await _vault!.SaveThumbnailAsync(id, still.Jpeg, still.DurationSeconds, cts.Token);
                    if (_allVideos.FirstOrDefault(v => v.Entry.Id == id) is { } shown) shown.StillMade();
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { _noStill.Add(id); }
            }
        }
        catch (Exception) { /* stopped, or VLC can't run here: the rows show without stills */ }
        finally
        {
            if (grabber != null) await Task.Run(grabber.Dispose);
            _stillsCts = null;
            cts.Dispose();
            if (_stillsAgain) { _stillsAgain = false; StartThumbnails(); }
        }
    }
}
