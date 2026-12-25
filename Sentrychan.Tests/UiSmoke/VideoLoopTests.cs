using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Sentrychan.Core;
using Sentrychan.UI.Services;
using Sentrychan.UI.ViewModels;

namespace Sentrychan.Tests.UiSmoke;

/// <summary>Short videos loop. Played for real, with silent sound files so that no video window opens.</summary>
[Collection(EnvironmentCollection.Name)]
public sealed class VideoLoopTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sentrychan-loop-").FullName;
    private readonly string? _dataDirBefore = Environment.GetEnvironmentVariable(AppPaths.DataDirVariable);

    public VideoLoopTests() => Environment.SetEnvironmentVariable(AppPaths.DataDirVariable, Path.Combine(_root, "data"));

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(AppPaths.DataDirVariable, _dataDirBefore);
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Theory]
    [InlineData(90, false, false, true)]
    [InlineData(90, false, true, true)]   // a clip in a list
    [InlineData(180, true, false, true)]
    [InlineData(90, true, true, false)]   // a short episode: the next one plays
    [InlineData(181, false, false, false)]
    [InlineData(1440, true, true, false)]
    [InlineData(0, false, false, false)]  // length not known yet
    public void Short_videos_loop_unless_an_episode_follows(int seconds, bool episode, bool hasNext, bool loops) =>
        Assert.Equal(loops, VideoPlayerViewModel.LoopsByDefault(seconds * 1000L, episode, hasNext));

    private string Silence(string name, int seconds)
    {
        const int rate = 8000;
        var path = Path.Combine(_root, name);
        using var w = new BinaryWriter(File.Create(path));
        var size = rate * seconds * 2;
        w.Write("RIFF"u8); w.Write(36 + size); w.Write("WAVEfmt "u8); w.Write(16);
        w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(size); w.Write(new byte[size]);
        return path;
    }

    private static async Task<bool> Until(Func<bool> done, int milliseconds)
    {
        for (var end = Environment.TickCount64 + milliseconds; Environment.TickCount64 < end; await Task.Delay(20))
        {
            Dispatcher.UIThread.RunJobs();
            if (done()) return true;
        }
        return false;
    }

    [AvaloniaFact]
    public async Task A_short_video_starts_over_until_looping_is_turned_off()
    {
        VideoSupport.Initialize();
        if (!VideoSupport.IsAvailable) return; // Linux without VLC installed

        var path = Silence("clip.wav", 2);
        using var vm = new VideoPlayerViewModel([new("Clip", path), new("After", Silence("after.wav", 2))], 0, null, null);
        await vm.InitializeAsync();
        Assert.True(await Until(() => vm.Loop, 10_000), "A two-second file loops by itself.");

        // Round twice: near the end, then back near the start, still on the first of the list.
        for (var round = 0; round < 2; round++)
        {
            Assert.True(await Until(() => vm.Position > 600, 8_000), $"round {round}: never got near the end");
            Assert.True(await Until(() => vm.Position < 400, 8_000), $"round {round}: didn't start over");
            Assert.Equal("Clip", vm.Title);
        }
        // Being part-way through another round doesn't make it unfinished.
        var saved = PlaybackPositionStore.Get(path);
        Assert.NotNull(saved);
        Assert.True(saved.Value.Position >= saved.Value.Duration - 0.1, $"saved at {saved}");

        vm.ToggleLoop();
        Assert.True(await Until(() => vm.Title == "After", 8_000), "With looping off the next one plays.");
        await Until(() => false, 500);
        Assert.False(vm.Loop); // the choice holds for the next one, short as it is
    }
}
