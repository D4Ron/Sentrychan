using System.IO.Compression;
using Avalonia.Headless.XUnit;
using Sentrychan.UI.Controls;
using Sentrychan.UI.Services;
using SkiaSharp;

namespace Sentrychan.Tests;

/// <summary>The "Your own" look: whatever a drawing tool hands out ends up as frames of the right animation.</summary>
[Collection("own character")]
public sealed class OwnCharacterTests : IDisposable
{
    /// <summary>Three frames of 200 ms, a red figure with a white eye on solid white.</summary>
    internal const string Gif = "R0lGODlhMAAwAIEAAP///8gePAAAAAAAACH/C05FVFNDQVBFMi4wAwEAAAAh+QQAFAAAACwAAAAAMAAwAAAIlAABCBxIsKDBgwgTKlzIsKHDhxAjSpxIsaLFixgzatzIsaPHjwFCihxJMsBHACVTijypUiXLliVfwhwpc2bImgRdglw5UKdHmj1T4gwac6fNm0aP1rS5dGZTmE9bRvXZ8SjPn1ZNJmW61WlXqF+lhqXKMatWrFanCh27Fq1StkXdcpXrlS5Yu2Lxkt1oVm3cqlkhBgQAIfkEARQAAgAsEAAKABAACwCB////yB48AAAAAAAACCMAAQgcSLAgAAEIEypcyLChw4cQI0pkGKBigIkYM2pESNBhQAAh+QQBFAACACwQAAsAEAALAIH////IHjwAAAAAAAAIIwABCBxIsCAAAQgTKlzIsKHDhxAjSmQYoGKAiRgzakRI0GFAADs=";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "sentrychan-own-" + Guid.NewGuid().ToString("N"));

    public OwnCharacterTests()
    {
        Directory.CreateDirectory(_root);
        OwnCharacter.FolderForTests = Path.Combine(_root, "character");
        OwnCharacter.Forget();
    }

    public void Dispose()
    {
        OwnCharacter.FolderForTests = null;
        OwnCharacter.Forget();
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private string Png(string name, int width, int height, Action<SKCanvas>? draw = null)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        bitmap.Erase(SKColors.Transparent);
        using (var canvas = new SKCanvas(bitmap)) (draw ?? (c => c.DrawRect(4, 4, width - 8, height - 4, new SKPaint { Color = SKColors.Red })))(canvas);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        using var file = File.Create(path);
        png.SaveTo(file);
        return path;
    }

    [AvaloniaFact]
    public void An_animated_gif_keeps_its_frames_and_pace_and_loses_its_background()
    {
        var gif = Path.Combine(_root, "Knight_Walk.gif");
        File.WriteAllBytes(gif, Convert.FromBase64String(Gif));
        Assert.Equal([SentryPose.Patrol], OwnCharacter.Add([gif]).Poses);

        var strip = OwnCharacter.For(SentryPose.Patrol)!;
        Assert.Equal((3, 200, 48, 48), (strip.Frames, strip.Pace, strip.FrameWidth, strip.FrameHeight));
        Assert.Equal(new Avalonia.Rect(16, 10, 16, 38), strip.Used); // the figure over all frames, without the white around it
        using var kept = SKBitmap.Decode(Path.Combine(OwnCharacter.Folder, "Patrol.png"));
        Assert.Equal(0, kept.GetPixel(2, 2).Alpha);
        Assert.Equal(255, kept.GetPixel(21, 17).Alpha); // the eye is white too, but inside

        Assert.Same(strip, OwnCharacter.For(SentryPose.Sleep)); // nothing else there to stand in
        Assert.False(OwnCharacter.Has(SentryPose.Sleep));
    }

    [AvaloniaFact]
    public void A_zip_of_numbered_frames_from_eight_sides_becomes_the_one_facing_us()
    {
        var zip = Path.Combine(_root, "export.zip");
        using (var to = ZipFile.Open(zip, ZipArchiveMode.Create))
            foreach (var (side, frames, size) in new[] { ("east", 3, 40), ("south", 11, 64), ("south-east", 4, 40) })
                for (var i = 0; i < frames; i++) to.CreateEntryFromFile(Png($"tmp/{side}{i}.png", size, size), $"animations/breathing-idle/{side}/frame_{i}.png");
        var added = OwnCharacter.Add([zip]);
        Assert.Equal([SentryPose.Idle], added.Poses);
        Assert.Equal((11, 64), (OwnCharacter.For(SentryPose.Idle)!.Frames, OwnCharacter.For(SentryPose.Idle)!.FrameWidth));
    }

    [AvaloniaFact]
    public void The_examples_come_back_as_all_nine_animations()
    {
        var folder = OwnCharacter.SaveStartingSet(_root, AppLook.Edgy);
        Assert.True(File.Exists(Path.Combine(folder, "read me.txt")));
        File.Delete(Path.Combine(folder, "example, one frame.png"));
        Assert.Equal(Enum.GetValues<SentryPose>(), OwnCharacter.Add([folder]).Poses);
        foreach (var pose in Enum.GetValues<SentryPose>()) Assert.Equal(PixelSprite.FrameCounts[(int)pose], OwnCharacter.For(pose)!.Frames);
    }

    [AvaloniaFact]
    public void A_whole_sheet_is_read_row_by_row_and_later_pictures_replace_single_animations()
    {
        var sheet = Png("my knight.png", 8 * 32, 9 * 32, c =>
        {
            for (var row = 0; row < 9; row++) for (var i = 0; i < (row == 4 ? 5 : 8); i++) c.DrawRect(i * 32 + 6, row * 32 + 4, 20, 28, new SKPaint { Color = SKColors.Teal });
        });
        Assert.Equal(9, OwnCharacter.Add([sheet]).Poses.Count);
        Assert.Equal((5, 8), (OwnCharacter.For(SentryPose.Sleep)!.Frames, OwnCharacter.For(SentryPose.Idle)!.Frames));

        // Picked for one animation, the name doesn't matter.
        Assert.Equal([SentryPose.Sleep], OwnCharacter.Add([Png("untitled.png", 3 * 100, 100)], SentryPose.Sleep).Poses);
        Assert.Equal((3, 100), (OwnCharacter.For(SentryPose.Sleep)!.Frames, OwnCharacter.For(SentryPose.Sleep)!.FrameWidth));
        Assert.Equal(8, OwnCharacter.For(SentryPose.Idle)!.Frames);
    }

    [AvaloniaFact]
    public void What_cant_be_used_is_named_and_changes_nothing()
    {
        File.WriteAllText(Path.Combine(_root, "idle.png"), "not a picture");
        File.WriteAllText(Path.Combine(_root, "broken.zip"), "nor a zip");
        var empty = Png("cheer.png", 64, 64, _ => { });
        var added = OwnCharacter.Add([Path.Combine(_root, "idle.png"), Path.Combine(_root, "broken.zip"), empty, Png("portrait.png", 64, 64)]);
        Assert.Empty(added.Poses);
        Assert.Equal(4, added.Skipped.Count);
        Assert.False(OwnCharacter.Exists);
        Assert.Null(OwnCharacter.For(SentryPose.Idle));
    }

    [AvaloniaFact]
    public void Taken_out_pictures_are_moved_aside()
    {
        OwnCharacter.Add([Png("idle.png", 64, 64)]);
        OwnCharacter.Remove();
        Assert.False(OwnCharacter.Exists);
        Assert.Single(Directory.GetFiles(_root, "Idle.png", SearchOption.AllDirectories), f => f.Contains("character-"));
    }

    [Theory]
    [InlineData("walk/south/frame_01", SentryPose.Patrol)]
    [InlineData("SleepingLoop", SentryPose.Sleep)]
    [InlineData("hero_idle_front", SentryPose.Idle)]
    [InlineData("My cheer", SentryPose.Cheer)]
    [InlineData("bread", null)]
    public void Names_say_which_animation_it_is(string name, SentryPose? pose) => Assert.Equal(pose, OwnCharacter.PoseOf(name));

    [Theory]
    [InlineData(512, 56, "patrol", 8)]
    [InlineData(1024, 112, "patrol", 8)]
    [InlineData(384, 64, "patrol", 6)]
    [InlineData(300, 64, "patrol_6frames", 6)]
    [InlineData(300, 64, "patrol@5", 5)]
    [InlineData(300, 64, "patrol", 1)]
    [InlineData(64, 96, "patrol", 1)]
    public void Strips_are_cut_where_the_frames_are(int width, int height, string name, int frames) => Assert.Equal(frames, OwnCharacter.StripFrames(width, height, name + ".png"));
}
