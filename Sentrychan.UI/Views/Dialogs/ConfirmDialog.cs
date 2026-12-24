using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Sentrychan.UI.Controls;
using System.Threading.Tasks;

namespace Sentrychan.UI.Views.Dialogs;

/// <summary>"Are you sure?", asked by the character. The safe answer is the plain button and Escape.</summary>
public sealed class ConfirmDialog : AppDialog
{
    private ConfirmDialog(string question, string text, string yes, bool danger)
    {
        Title = "Hold on";
        Width = 480;
        var ok = new Button { Content = yes, Classes = { danger ? "danger" : "accent" } };
        ok.Click += (_, _) => Close(true);
        var no = new Button { Content = "Never mind", Classes = { "ghost" } };
        no.Click += (_, _) => Close(false);
        var words = new StackPanel
        {
            Spacing = 8, VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = question, Classes = { "h2" }, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                new TextBlock { Text = text, Classes = { "hint" } },
            },
        };
        Grid.SetColumn(words, 1);
        Content = new StackPanel
        {
            Margin = new Thickness(18, 16, 20, 18), Spacing = 14,
            Children =
            {
                new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 12, Children = { new PixelSprite { Pose = SentryPose.Idle, Scale = 2 }, words } },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Right, Children = { no, ok } },
            },
        };
    }

    public static async Task<bool> AskAsync(string question, string text, string yes, bool danger = false) =>
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow is { } owner
        && await new ConfirmDialog(question, text, yes, danger).ShowDialog<bool>(owner);
}
