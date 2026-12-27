using Avalonia.Controls;

namespace Sentrychan.UI.Views;

public partial class VaultView : UserControl
{
    public VaultView()
    {
        InitializeComponent();
        // The wall can be a hundred screens long, and its filters are at the top.
        Page.ScrollChanged += (_, _) => ShowToTop();
        Page.PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty) ShowToTop(); };
        ToTop.Click += (_, _) => Page.Offset = default;
    }

    private void ShowToTop()
    {
        ToTop.IsVisible = Page.IsVisible && Page.Offset.Y > 2 * Page.Viewport.Height;
    }
}
