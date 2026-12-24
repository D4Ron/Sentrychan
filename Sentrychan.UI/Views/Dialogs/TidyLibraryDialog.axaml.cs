using Sentrychan.UI.Controls;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Sentrychan.UI.Views.Dialogs;

public partial class TidyLibraryDialog : AppDialog
{
    public TidyLibraryDialog()
    {
        InitializeComponent();
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
