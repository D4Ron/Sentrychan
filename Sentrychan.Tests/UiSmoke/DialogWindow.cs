using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Headless;
using Avalonia.Threading;
using Sentrychan.UI.Controls;

namespace Sentrychan.Tests.UiSmoke;

/// <summary>Dialogs open inside a window: these put one there the way the app does.</summary>
internal static class DialogWindow
{
    public static Window Host(this AppDialog dialog)
    {
        if (TopLevel.GetTopLevel(dialog) is Window open) return open;
        var window = new Window { Width = 1200, Height = 800, Content = new Panel { Children = { new DialogHost() } } };
        window.Show();
        _ = dialog.ShowDialog(window);
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    public static void Show(this AppDialog dialog) => dialog.Host();
    public static WriteableBitmap? CaptureRenderedFrame(this AppDialog dialog) => dialog.Host().CaptureRenderedFrame();
}
