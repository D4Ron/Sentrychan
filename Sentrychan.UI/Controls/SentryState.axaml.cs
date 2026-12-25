using Avalonia;
using Avalonia.Controls;
using System.Windows.Input;

namespace Sentrychan.UI.Controls;

/// <summary>
/// One look for loading, empty and failed screens: the character acting it out, and a speech bubble that
/// says in plain words what's going on and, where there is one, the button that does something about it.
/// </summary>
public partial class SentryState : UserControl
{
    public static readonly StyledProperty<SentryPose> PoseProperty = AvaloniaProperty.Register<SentryState, SentryPose>(nameof(Pose), SentryPose.Sleep);
    public static readonly StyledProperty<string?> TitleProperty = AvaloniaProperty.Register<SentryState, string?>(nameof(Title));
    public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<SentryState, string?>(nameof(Text));
    public static readonly StyledProperty<string?> ActionTextProperty = AvaloniaProperty.Register<SentryState, string?>(nameof(ActionText));
    public static readonly StyledProperty<ICommand?> CommandProperty = AvaloniaProperty.Register<SentryState, ICommand?>(nameof(Command));
    public static readonly StyledProperty<int> ScaleProperty = AvaloniaProperty.Register<SentryState, int>(nameof(Scale), 3);
    public static readonly StyledProperty<double> ProgressProperty = AvaloniaProperty.Register<SentryState, double>(nameof(Progress), double.NaN);

    public SentryPose Pose { get => GetValue(PoseProperty); set => SetValue(PoseProperty, value); }
    public string? Title { get => GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string? Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public string? ActionText { get => GetValue(ActionTextProperty); set => SetValue(ActionTextProperty, value); }
    public ICommand? Command { get => GetValue(CommandProperty); set => SetValue(CommandProperty, value); }
    public int Scale { get => GetValue(ScaleProperty); set => SetValue(ScaleProperty, value); }

    /// <summary>0–100 shows a bar in the bubble; not a number (the default) shows none.</summary>
    public double Progress { get => GetValue(ProgressProperty); set => SetValue(ProgressProperty, value); }

    public SentryState() => InitializeComponent();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ProgressProperty && Bar != null) Bar.IsVisible = !double.IsNaN(Progress);
    }
}
