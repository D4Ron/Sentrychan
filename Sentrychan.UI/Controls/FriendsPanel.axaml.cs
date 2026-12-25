using Avalonia.Controls;
using Avalonia.Interactivity;
using Sentrychan.UI.ViewModels;

namespace Sentrychan.UI.Controls;

public partial class FriendsPanel : UserControl
{
    public FriendsPanel() => InitializeComponent();

    private async void CopyId_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is AccountViewModel vm && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(vm.UserId);
            vm.FriendsStatus = "Copied. Send it to a friend; they paste it here.";
        }
    }
}
