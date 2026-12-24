using Sentrychan.UI.Controls;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Sentrychan.UI.Views.Dialogs;

public partial class LibraryScanDialog : AppDialog
{
    public LibraryScanDialog()
    {
        InitializeComponent();
    }

    private void OnDone(object? sender, RoutedEventArgs e) => Close();
}
