using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using System.Linq;

namespace Sentrychan.UI.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();

        OwnPictures.AddHandler(DragDrop.DropEvent, async (_, e) =>
        {
            var paths = (e.Data.GetFiles() ?? []).Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
            if (paths.Count == 0 || DataContext is not ViewModels.SettingsViewModel vm) return;
            e.Handled = true; // before waiting: the window would take the files for sources
            await vm.AddOwnAsync(paths);
        });

        // A closed ComboBox under the cursor takes the mouse wheel and steps through its
        // items. On a long scrolling page that silently changed settings — scrolling past
        // the Theme box switched the theme. Here the wheel always scrolls the page.
        AddHandler(PointerWheelChangedEvent, (_, e) =>
        {
            var combo = (e.Source as Visual)?.FindAncestorOfType<ComboBox>(includeSelf: true);
            if (combo == null || combo.IsDropDownOpen) return;
            e.Handled = true;
            PageScroll.Offset = PageScroll.Offset.WithY(PageScroll.Offset.Y - e.Delta.Y * 60);
        }, RoutingStrategies.Tunnel);
    }
}
