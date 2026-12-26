using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Sentrychan.UI.Controls;
using Sentrychan.UI.Services;
using Sentrychan.UI.ViewModels;
using Sentrychan.UI.Views;

namespace Sentrychan.Tests.UiSmoke;

/// <summary>The looks to choose from: every state in every one of them, changed while it's on screen.</summary>
[Collection("own character")]
public sealed class LookSmokeTests
{
    [AvaloniaFact]
    public async Task Your_own_character_moves_in_picture_by_picture()
    {
        var root = Path.Combine(Path.GetTempPath(), "sentrychan-own-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        OwnCharacter.FolderForTests = Path.Combine(root, "character");
        OwnCharacter.Forget();
        var vm = new SettingsViewModel { SelectedTab = SettingsViewModel.SourcesTab + 1 };
        var window = new Window { Width = 1200, Height = 1000, Content = new SettingsView { DataContext = vm } };
        window.Show();
        try
        {
            vm.Look = LookChoice.All.Single(l => l.Look == AppLook.Own);
            Assert.StartsWith("No pictures yet", vm.OwnLookStatus);
            Capture(window, "look-own-empty");
            File.WriteAllBytes(Path.Combine(root, "idle.gif"), Convert.FromBase64String(OwnCharacterTests.Gif));
            var examples = OwnCharacter.SaveStartingSet(root, AppLook.GrownUp);
            await vm.AddOwnAsync([Path.Combine(root, "idle.gif"), Path.Combine(examples, "watch.png"), Path.Combine(examples, "error.png")]);
            Assert.Equal("Added Idle, Error, Watch. 3 of 9 animations are yours. Idle stands in for the rest.", vm.OwnLookStatus);
            Capture(window, "look-own");
        }
        finally { window.Close(); OwnCharacter.FolderForTests = null; OwnCharacter.Forget(); Directory.Delete(root, true); }
    }

    [AvaloniaFact]
    public void Every_look_shows_every_state_and_changes_at_once()
    {
        var themes = new ThemeService();
        var states = new WrapPanel { Width = 1180 };
        foreach (var pose in Enum.GetValues<SentryPose>())
            states.Children.Add(new SentryState { Pose = pose, Title = pose.ToString(), Text = "What's going on, in a sentence.", Scale = 2, Width = 230 });
        var seats = new StackPanel { Orientation = Orientation.Horizontal };
        for (var i = 0; i <= PixelSprite.Guests; i++) seats.Children.Add(new PixelSprite { Variant = i, IsPerson = true });
        seats.Children.Add(new Border { Classes = { "bar" }, Child = new TextBlock { Text = "A title" } });
        var body = new StackPanel { Margin = new Thickness(16), Spacing = 12, Children = { new TextBlock { Classes = { "h1" }, Text = "A heading" }, states, new Border { Classes = { "panel" }, Child = seats } } };
        var window = new Window { Width = 1220, Height = 860, Content = body };
        var settings = new Window { Width = 1200, Height = 900, Content = new SettingsView { DataContext = new SettingsViewModel { SelectedTab = SettingsViewModel.SourcesTab + 1 } } };
        window.Show();
        settings.Show();
        try
        {
            double drawn = 0;
            foreach (var look in new[] { AppLook.Edgy, AppLook.GrownUp, AppLook.Serious, AppLook.Classic })
            {
                themes.ApplyLook(look);
                Capture(window, "look-" + look);
                Capture(settings, "look-settings-" + look);
                var sprite = window.GetVisualDescendants().OfType<PixelSprite>().First();
                if (look == AppLook.Serious) Assert.True(sprite.Bounds.Height < 60);
                else drawn = sprite.Bounds.Height;
            }
            Assert.Equal(PixelSprite.FrameHeight * 2, drawn);
            // The one to pick from keeps its own look, whatever the app wears.
            Assert.Equal(LookChoice.All.Select(c => (AppLook?)c.Look), settings.GetVisualDescendants().OfType<PixelSprite>().Where(s => s.Look != null).Select(s => s.Look));
            Assert.Equal("Dela Gothic One", body.Children.OfType<TextBlock>().First().FontFamily.Name.Split(',')[0]);
        }
        finally { themes.ApplyLook(AppLook.Classic); window.Close(); settings.Close(); }
    }

    [Fact]
    public void An_unknown_look_is_the_usual_one()
    {
        Assert.Equal(AppLook.Classic, AppLooks.Parse(null));
        Assert.Equal(AppLook.Classic, AppLooks.Parse("17"));
        Assert.Equal(AppLook.GrownUp, AppLooks.Parse("GrownUp"));
    }

    private static void Capture(Window window, string name)
    {
        for (var i = 0; i < 6; i++) Dispatcher.UIThread.RunJobs();
        var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        if (Environment.GetEnvironmentVariable("SENTRYCHAN_SCREENSHOTS") is not { Length: > 0 } dir) return;
        Directory.CreateDirectory(dir);
        frame!.Save(Path.Combine(dir, name + ".png"));
    }
}
