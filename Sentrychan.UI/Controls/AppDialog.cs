using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ReactiveUI;
using System;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;

namespace Sentrychan.UI.Controls;

/// <summary>
/// A pop-up that belongs to the app: a panel over the dimmed window rather than a window of the operating
/// system with its own title bar, its own place on the screen and its own way of getting lost behind others.
/// It keeps the parts of <see cref="Window"/> the dialogs were written against — ShowDialog, Close, Opened,
/// OnClosing — so a dialog reads the same as before.
/// </summary>
public class AppDialog : ContentControl
{
    public static readonly StyledProperty<string?> TitleProperty = AvaloniaProperty.Register<AppDialog, string?>(nameof(Title));

    /// <summary>Off for the few that must be answered (a folder that has to be picked, a copy that's running).</summary>
    public static readonly StyledProperty<bool> CanDismissProperty = AvaloniaProperty.Register<AppDialog, bool>(nameof(CanDismiss), true);

    public string? Title { get => GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public bool CanDismiss { get => GetValue(CanDismissProperty); set => SetValue(CanDismissProperty, value); }

    public event EventHandler? Opened;
    public event EventHandler? Closed;

    /// <summary>Raised for every dialog that opens (test builds take a picture of it).</summary>
    public static event Action<AppDialog>? AnyOpened;

    private TaskCompletionSource<object?>? _answer;
    private DialogHost? _host;

    protected override Type StyleKeyOverride => typeof(AppDialog);

    public IStorageProvider StorageProvider =>
        TopLevel.GetTopLevel(this)?.StorageProvider ?? throw new InvalidOperationException("The dialog isn't open.");

    public Task ShowDialog(Visual owner) => ShowDialog<object?>(owner);

    public async Task<TResult?> ShowDialog<TResult>(Visual owner)
    {
        if (_answer != null) throw new InvalidOperationException("The dialog is already open.");
        _answer = new TaskCompletionSource<object?>();
        _host = DialogHost.For(owner);
        _host.Add(this);
        Dispatcher.UIThread.Post(() =>
        {
            if (_host == null) return;
            Opened?.Invoke(this, EventArgs.Empty);
            AnyOpened?.Invoke(this);
        }, DispatcherPriority.Loaded);
        return await _answer.Task is TResult result ? result : default;
    }

    public void Close() => Close(null);

    public void Close(object? result)
    {
        if (_host == null) return;
        var e = new CancelEventArgs();
        OnClosing(e);
        if (e.Cancel || _host == null) return;
        var host = _host;
        _host = null;
        host.Remove(this);
        var answer = _answer;
        _answer = null;
        Closed?.Invoke(this, EventArgs.Empty);
        answer?.TrySetResult(result);
    }

    protected virtual void OnClosing(CancelEventArgs e) { }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        if (e.NameScope.Find<Button>("PART_Close") is { } close) close.Click += (_, _) => { if (CanDismiss) Close(); };
    }
}

/// <summary>An <see cref="AppDialog"/> with a typed view-model, for WhenActivated and code-behind bindings.</summary>
public class AppDialog<TViewModel> : AppDialog, IViewFor<TViewModel> where TViewModel : class
{
    public TViewModel? ViewModel { get => DataContext as TViewModel; set => DataContext = value; }
    object? IViewFor.ViewModel { get => DataContext; set => DataContext = value; }
}

/// <summary>
/// Where the pop-ups of a window live: over everything else in it, the last one on top. Whatever is
/// underneath can't be clicked or tabbed into until it's answered.
/// </summary>
public sealed class DialogHost : Panel
{
    private readonly System.Collections.Generic.List<(AppDialog Dialog, Panel Layer, IInputElement? FocusBefore)> _open = [];

    public DialogHost() => IsVisible = false;

    public bool HasOpen => _open.Count > 0;

    /// <summary>The window's own host, or one put over it (a window that has none, a test).</summary>
    public static DialogHost For(Visual owner)
    {
        var top = TopLevel.GetTopLevel(owner) ?? throw new InvalidOperationException("The owner isn't on screen.");
        if (top.GetVisualDescendants().OfType<DialogHost>().FirstOrDefault() is { } own) return own;
        var layer = OverlayLayer.GetOverlayLayer(top) ?? throw new InvalidOperationException("The window can't show dialogs.");
        var host = new DialogHost();
        void Fit() { host.Width = top.ClientSize.Width; host.Height = top.ClientSize.Height; }
        Fit();
        top.PropertyChanged += (_, e) => { if (e.Property == TopLevel.ClientSizeProperty) Fit(); };
        layer.Children.Add(host);
        return host;
    }

    internal void Add(AppDialog dialog)
    {
        var scrim = new Border { Classes = { "scrim" } };
        var layer = new Panel { Children = { scrim, dialog } };
        KeyboardNavigation.SetTabNavigation(layer, KeyboardNavigationMode.Cycle);
        // Clicking beside it doesn't close it — half-typed answers would be lost — but it does say
        // where to look.
        scrim.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            dialog.Classes.Remove("nudge");
            Dispatcher.UIThread.Post(() => dialog.Classes.Add("nudge"), DispatcherPriority.Background);
        };
        layer.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Escape || !dialog.CanDismiss) return;
            e.Handled = true;
            dialog.Close();
        });
        var before = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        _open.Add((dialog, layer, before));
        Children.Add(layer);
        IsVisible = true;
        Fit(dialog);
        Dispatcher.UIThread.Post(() => FocusInto(dialog), DispatcherPriority.Loaded);
    }

    private static void FocusInto(AppDialog dialog)
    {
        if (!dialog.IsAttachedToVisualTree()) return;
        if (TopLevel.GetTopLevel(dialog)?.FocusManager?.GetFocusedElement() is Visual v && dialog.IsVisualAncestorOf(v)) return;
        var first = dialog.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(t => t.IsEffectivelyVisible && t.IsEffectivelyEnabled) as InputElement
                    ?? dialog.GetVisualDescendants().OfType<InputElement>().FirstOrDefault(c => c.Focusable && c.IsEffectivelyVisible && c.Name != "PART_Close");
        (first ?? dialog).Focus();
    }

    /// <summary>Closes everything that's open, unanswered.</summary>
    public void CloseAll()
    {
        foreach (var (dialog, _, _) in _open.ToList()) dialog.Close();
    }

    internal void Remove(AppDialog dialog)
    {
        var i = _open.FindIndex(o => o.Dialog == dialog);
        if (i < 0) return;
        var (_, layer, before) = _open[i];
        _open.RemoveAt(i);
        layer.Children.Clear();
        Children.Remove(layer);
        IsVisible = _open.Count > 0;
        before?.Focus();
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        foreach (var (dialog, _, _) in _open) Fit(dialog);
    }

    /// <summary>Never larger than the window; what doesn't fit scrolls inside the dialog as it did before.</summary>
    private void Fit(AppDialog dialog)
    {
        var size = Bounds.Size is { Width: > 0 } b ? b : TopLevel.GetTopLevel(this)?.ClientSize ?? default;
        if (size.Width <= 0) return;
        dialog.MinWidth = Math.Min(dialog.MinWidth, size.Width - 32);
        dialog.MinHeight = Math.Min(dialog.MinHeight, size.Height - 32);
        dialog.MaxWidth = size.Width - 32;
        dialog.MaxHeight = size.Height - 32;
    }
}
