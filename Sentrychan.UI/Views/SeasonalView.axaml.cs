using Avalonia.Controls;

namespace Sentrychan.UI.Views;

public partial class SeasonalView : UserControl
{
    public SeasonalView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is not ViewModels.SeasonalViewModel vm) return;
            // Another season starts at its top.
            vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.SeasonTitle)) Scroller.Offset = default; };
        };
    }

    private void OnScrolled(object? sender, ScrollChangedEventArgs e)
    {
        if (Scroller.Offset.Y + Scroller.Viewport.Height > Scroller.Extent.Height - 700)
            (DataContext as ViewModels.SeasonalViewModel)?.ShowMore();
    }
}
