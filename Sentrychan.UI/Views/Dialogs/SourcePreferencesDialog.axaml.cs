using Sentrychan.UI.Controls;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Sentrychan.UI.Views.Dialogs;

public partial class SourcePreferencesDialog : AppDialog
{
    public SourcePreferencesDialog()
    {
        InitializeComponent();
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
