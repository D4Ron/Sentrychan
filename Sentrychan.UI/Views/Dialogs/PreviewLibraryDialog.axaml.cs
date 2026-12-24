using Sentrychan.UI.Controls;
using Avalonia.Interactivity;
using Sentrychan.Core;
using Sentrychan.Core.Secrets;
using Sentrychan.Core.Services;
using System;
using System.Threading.Tasks;

namespace Sentrychan.UI.Views.Dialogs;

/// <summary>
/// Asked once, when an old "Sentrychan Preview" left a library behind: which of the two to go on
/// with. Closes with true once a copy is staged (the app then restarts to use it), false for
/// "Keep this one", or null if dismissed — in which case it's asked again next launch.
/// </summary>
public partial class PreviewLibraryDialog : AppDialog
{
    private const string ClosePreviewFirst =
        "Close Sentrychan Preview first (also from the tray). Its library can only be copied while nothing is changing it.";

    public PreviewLibraryDialog() : this(new(0, 0, DateTime.Now), new(0, 0, DateTime.Now)) { }

    public PreviewLibraryDialog(PreviewLibraryImport.Library preview, PreviewLibraryImport.Library own)
    {
        InitializeComponent();
        Intro.Text = "Sentrychan and Sentrychan Preview are the same app again. " + (own.IsEmpty
            ? "Your Preview library is still there. Shall I move in with it?"
            : "You have a library in each. Which one should I go on with?");
        (PreviewHolds.Text, PreviewUsed.Text) = Describe(preview);
        (OwnHolds.Text, OwnUsed.Text) = Describe(own);
        if (own.IsEmpty) OwnUsed.Text = "";
        if (InstanceGuard.PausedForOtherInstance) ShowNotice(ClosePreviewFirst);
    }

    private static (string Holds, string Used) Describe(PreviewLibraryImport.Library l)
    {
        static string Count(int n, string one, string many) => $"{n} {(n == 1 ? one : many)}";
        return (l.IsEmpty ? "Nothing in it yet" : $"{Count(l.Shows, "show", "shows")}, {l.Manga} manga",
                $"Last used {l.LastUsed.ToString("d MMMM yyyy", System.Globalization.CultureInfo.InvariantCulture)}");
    }

    private async void OnBring(object? sender, RoutedEventArgs e)
    {
        // Checked now rather than at startup: the user may have closed it since.
        if (InstanceGuard.IsHeldElsewhere(InstanceGuard.PreviewInstanceMutex))
        {
            ShowNotice(ClosePreviewFirst);
            return;
        }

        SetBusy(true);
        ShowNotice("Carrying everything over. With a lot of covers this takes a minute…");
        try
        {
            await Task.Run(() => PreviewLibraryImport.Stage(AppPaths.PreviewDataDir, AppPaths.DataDir, SecretStores.OfPreview()));
            // Clear the busy flag first: OnClosing refuses to close while busy.
            SetBusy(false);
            Close(true);
        }
        catch (Exception ex)
        {
            ShowNotice($"That didn't work, and nothing was changed: {ex.Message}");
            SetBusy(false);
        }
    }

    private void OnKeep(object? sender, RoutedEventArgs e) => Close(false);

    private void ShowNotice(string text)
    {
        NoticeText.Text = text;
        NoticeBox.IsVisible = true;
    }

    private bool _busy;

    private void SetBusy(bool busy)
    {
        _busy = busy;
        Working.IsVisible = busy;
        BringButton.IsEnabled = !busy;
        KeepButton.IsEnabled = !busy;
    }

    // A copy finishing after the dialog is gone would be applied on the next launch without the
    // user having seen it succeed.
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_busy) e.Cancel = true;
        base.OnClosing(e);
    }
}
