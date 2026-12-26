using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Sentrychan.UI.Controls;

namespace Sentrychan.Tests;

/// <summary>The sheets are drawn by a script and read by position: a missing pose or frame would show as an empty hole.</summary>
public class SpriteSheetTests
{
    [AvaloniaTheory]
    [InlineData("sentrychan")]
    [InlineData("sentrykun")]
    [InlineData("guest1")]
    [InlineData("guest2")]
    [InlineData("guest3")]
    [InlineData("guest4")]
    [InlineData("guest5")]
    public void Every_pose_has_all_its_frames(string who)
    {
        foreach (var look in Enum.GetValues<Sentrychan.UI.Services.AppLook>().Select(Sentrychan.UI.Services.AppLooks.SheetSuffix).Distinct()) Check(who + look);
    }

    private static unsafe void Check(string who)
    {
        const int w = PixelSprite.FrameWidth, h = PixelSprite.FrameHeight;
        using var file = AssetLoader.Open(new Uri($"avares://Sentrychan.UI/Assets/Sprites/{who}.png"));
        using var sheet = WriteableBitmap.Decode(file);
        Assert.Equal(Enum.GetValues<SentryPose>().Length, PixelSprite.FrameCounts.Count);
        Assert.Equal((w * PixelSprite.FrameCounts.Max(), h * PixelSprite.FrameCounts.Count), (sheet.PixelSize.Width, sheet.PixelSize.Height));

        using var pixels = sheet.Lock();
        for (var pose = 0; pose < PixelSprite.FrameCounts.Count; pose++)
            for (var frame = 0; frame < w * PixelSprite.FrameCounts.Max() / w; frame++)
            {
                var drawn = 0;
                for (var y = pose * h; y < (pose + 1) * h; y++)
                    for (var x = frame * w; x < (frame + 1) * w; x++)
                        if (((byte*)pixels.Address)[y * pixels.RowBytes + x * 4 + 3] > 0) drawn++;
                Assert.True(frame < PixelSprite.FrameCounts[pose] ? drawn > 300 : drawn == 0, $"{who}: {(SentryPose)pose}, frame {frame} has {drawn} pixels");
            }
    }
}
