using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Sentrychan.UI.Controls;
using Sentrychan.UI.ViewModels;
using System;
using System.Linq;

namespace Sentrychan.UI.Views.Dialogs;

/// <summary>Closes with what happened as a sentence, or null when nothing was added.</summary>
public partial class AddTorrentsDialog : AppDialog
{
    public AddTorrentsDialog() => InitializeComponent();

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is not AddTorrentsViewModel vm) return;
        vm.Done = Close;
        vm.PickFiles = async () => (await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Pick torrents", AllowMultiple = true,
                FileTypeFilter = [new FilePickerFileType("Torrents") { Patterns = ["*.torrent"] }],
            }))
            .Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close();
}
