using Avalonia.Interactivity;
using Sentrychan.UI.Controls;

namespace Sentrychan.UI.Views.Dialogs;

public partial class CleanupDialog : AppDialog
{
    public CleanupDialog() => InitializeComponent();

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
