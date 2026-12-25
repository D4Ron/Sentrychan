using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Layout;
using Sentrychan.UI.Controls;
using System.Linq;
using System.Threading.Tasks;

namespace Sentrychan.UI.Views.Dialogs;

/// <summary>Asks for a line of text or two. Enter accepts, Escape leaves things as they were.</summary>
public sealed class PromptDialog : AppDialog
{
    private PromptDialog(string title, string yes, (string Label, string Value)[] fields)
    {
        Title = title;
        Width = 480;
        var boxes = fields.Select(f => new TextBox { Text = f.Value }).ToArray();
        void Accept() => Close(boxes.Select(b => b.Text?.Trim() ?? "").ToArray());

        var ok = new Button { Content = yes, Classes = { "accent" } };
        ok.Click += (_, _) => Accept();
        var no = new Button { Content = "Never mind", Classes = { "ghost" } };
        no.Click += (_, _) => Close(null);

        var form = new StackPanel { Margin = new Thickness(20, 16, 20, 18), Spacing = 14 };
        for (var i = 0; i < boxes.Length; i++)
        {
            boxes[i].KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Accept(); } };
            form.Children.Add(new StackPanel { Spacing = 5, Children = { new TextBlock { Text = fields[i].Label, Classes = { "hint" } }, boxes[i] } });
        }
        form.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Right, Children = { no, ok } });
        Content = form;
        AttachedToVisualTree += (_, _) => { boxes[0].Focus(); boxes[0].SelectAll(); };
    }

    /// <summary>The fields as filled in, or null when it was called off.</summary>
    public static async Task<string[]?> AskAsync(string title, string yes, params (string Label, string Value)[] fields) =>
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow is { } owner
            ? await new PromptDialog(title, yes, fields).ShowDialog<string[]?>(owner) : null;
}
