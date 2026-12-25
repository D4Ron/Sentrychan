using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Sentrychan.UI.Controls;
using System.Threading.Tasks;

namespace Sentrychan.UI.Views.Dialogs;

/// <summary>Closing the dialog any other way is a no.</summary>
public enum ConfirmAnswer { No, Yes, Instead }

/// <summary>"Are you sure?", asked by the character. The safe answer is the plain button and Escape.</summary>
public sealed class ConfirmDialog : AppDialog
{
    private ConfirmDialog(string question, string text, string yes, bool danger, string? instead = null)
    {
        Title = "Hold on";
        Width = 480;
        var ok = new Button { Content = yes, Classes = { danger ? "danger" : "accent" } };
        ok.Click += (_, _) => Close(ConfirmAnswer.Yes);
        var no = new Button { Content = "Never mind", Classes = { "ghost" } };
        no.Click += (_, _) => Close(ConfirmAnswer.No);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Right, Children = { no } };
        if (instead != null)
        {
            var other = new Button { Content = instead, Classes = { "accent" } };
            other.Click += (_, _) => Close(ConfirmAnswer.Instead);
            buttons.Children.Add(other);
        }
        buttons.Children.Add(ok);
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
                buttons,
            },
        };
    }

    public static async Task<bool> AskAsync(string question, string text, string yes, bool danger = false) =>
        await ShowAsync(new ConfirmDialog(question, text, yes, danger)) == ConfirmAnswer.Yes;

    /// <summary>For a question with a milder way out: <paramref name="instead"/> is the button that does less.</summary>
    public static Task<ConfirmAnswer> ChooseAsync(string question, string text, string yes, string instead) =>
        ShowAsync(new ConfirmDialog(question, text, yes, danger: true, instead));

    private static async Task<ConfirmAnswer> ShowAsync(ConfirmDialog dialog) =>
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow is { } owner
            ? await dialog.ShowDialog<ConfirmAnswer>(owner) : ConfirmAnswer.No;
}
