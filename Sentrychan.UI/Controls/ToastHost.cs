using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using System;
using System.Linq;
using System.Windows.Input;

namespace Sentrychan.UI.Controls;

public enum ToastKind { Info, Good, Bad, Download }

/// <summary>A short message in the corner. An action (Undo) is a button on it.</summary>
public sealed record ToastMessage(string Title, string Body, ToastKind Kind = ToastKind.Info, string? ActionText = null, ICommand? Action = null)
{
    /// <summary>
    /// The mood of a message nobody gave one: most of the app says what happened in the title, and
    /// a failure should look like one wherever it comes from.
    /// </summary>
    public static ToastKind Guess(string title)
    {
        bool Says(params string[] words) => words.Any(w => title.Contains(w, StringComparison.OrdinalIgnoreCase));
        if (Says("fail", "can't", "couldn't", "error", "not reachable", "invalid", "problem")) return ToastKind.Bad;
        if (Says("download", "queued")) return ToastKind.Download;
        if (Says("added", "saved", "done", "complete", "updated", "imported", "ready", "success", "copied", "removed")) return ToastKind.Good;
        return ToastKind.Info;
    }
}

/// <summary>
/// The messages in the corner, newest at the top. There used to be one, 240 pixels wide, that the next
/// message overwrote and that couldn't be clicked — so "Undo" was announced and never offered.
/// </summary>
public sealed class ToastHost : StackPanel
{
    private const int Most = 4;

    public ToastHost()
    {
        Spacing = 10;
        Width = 348;
    }

    public void Show(ToastMessage message)
    {
        // The same message again keeps the one that's there instead of piling up.
        if (Children.OfType<Toast>().FirstOrDefault(t => t.Message.Title == message.Title && t.Message.Body == message.Body && message.Action == null) is { } same)
        {
            same.Restart();
            return;
        }
        while (Children.Count >= Most) Children.RemoveAt(Children.Count - 1);
        Children.Insert(0, new Toast(message, t => Children.Remove(t)));
    }

    private sealed class Toast : Border
    {
        // Styled as the Border it is: "Border.toast" doesn't match a type derived from Border otherwise.
        protected override Type StyleKeyOverride => typeof(Border);

        public ToastMessage Message { get; }
        private readonly DispatcherTimer _timer;
        private readonly Action<Toast> _remove;

        public Toast(ToastMessage message, Action<Toast> remove)
        {
            Message = message;
            _remove = remove;
            Classes.Add("toast");
            Classes.Add(message.Kind.ToString().ToLowerInvariant());

            var text = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 8, 0, 10) };
            text.Children.Add(new TextBlock { Classes = { "toasttitle" }, Text = message.Title });
            if (!string.IsNullOrWhiteSpace(message.Body)) text.Children.Add(new TextBlock { Classes = { "toastbody" }, Text = message.Body });
            if (message.Action != null)
            {
                var act = new Button { Content = message.ActionText ?? "Undo", Classes = { "accent", "small" }, Margin = new Thickness(0, 5, 0, 2) };
                act.Click += (_, _) =>
                {
                    if (message.Action.CanExecute(null)) message.Action.Execute(null);
                    Leave();
                };
                text.Children.Add(act);
            }

            var close = new Button { Classes = { "iconx" }, VerticalAlignment = VerticalAlignment.Top };
            Avalonia.Automation.AutomationProperties.SetName(close, "Dismiss");
            close.Click += (_, _) => Leave();

            var sprite = new Border
            {
                Classes = { "toastface" },
                Child = new PixelSprite
                {
                    Scale = 1,
                    Pose = message.Kind switch
                    {
                        ToastKind.Good => SentryPose.Cheer,
                        ToastKind.Bad => SentryPose.Error,
                        ToastKind.Download => SentryPose.Catch,
                        _ => SentryPose.Idle,
                    },
                    VerticalAlignment = VerticalAlignment.Center,
                },
            };

            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
            Grid.SetColumn(text, 1);
            Grid.SetColumn(close, 2);
            grid.Children.AddRange([sprite, text, close]);
            Child = grid;

            // Long enough to read it, longer when there's something to press.
            var seconds = Math.Clamp(3.5 + (message.Title.Length + message.Body.Length) * 0.035, 4.5, 9) + (message.Action != null ? 4 : 0);
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
            _timer.Tick += (_, _) => Leave();
            _timer.Start();
        }

        public void Restart() { _timer.Stop(); _timer.Start(); }

        private void Leave()
        {
            _timer.Stop();
            if (Classes.Contains("leaving")) return;
            Classes.Add("leaving");
            DispatcherTimer.RunOnce(() => _remove(this), TimeSpan.FromMilliseconds(180));
        }

        protected override void OnPointerEntered(PointerEventArgs e) { base.OnPointerEntered(e); _timer.Stop(); }
        protected override void OnPointerExited(PointerEventArgs e) { base.OnPointerExited(e); _timer.Start(); }
    }
}
