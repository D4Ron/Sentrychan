using Avalonia.Controls;
using Avalonia.Threading;
using Sentrychan.UI.ViewModels;

namespace Sentrychan.UI.Views;

public partial class VaultPicturesView : UserControl
{
    private VaultViewModel? _vm;

    public VaultPicturesView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (_vm != null) _vm.ViewerClosed -= ShowOnWall;
            _vm = DataContext as VaultViewModel;
            if (_vm != null) _vm.ViewerClosed += ShowOnWall;
        };
    }

    // Closed far from where it was opened, the viewer leaves the wall at the picture it was on.
    private void ShowOnWall(VaultPictureVm picture)
    {
        if (_vm is { IsWall: true } vm) Dispatcher.UIThread.Post(() => RowList.ShowRow(vm.RowOf(picture)), DispatcherPriority.Loaded);
    }
}
