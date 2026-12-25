using Avalonia.Interactivity;
using Sentrychan.UI.Controls;
using Sentrychan.UI.ViewModels;

namespace Sentrychan.UI.Views.Dialogs;

public partial class NewsSourcesDialog : AppDialog
{
    public NewsSourcesDialog() => InitializeComponent();

    public NewsSourcesDialog(NewsViewModel page) : this()
    {
        page.RefreshSources();
        DataContext = page;
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
