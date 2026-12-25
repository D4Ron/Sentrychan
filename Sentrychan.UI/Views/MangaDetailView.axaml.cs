using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Sentrychan.UI.ViewModels;

namespace Sentrychan.UI.Views;

public partial class MangaDetailView : UserControl
{
    private MangaDetailViewModel? _vm;

    public MangaDetailView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (_vm != null) _vm.ChaptersListed -= ShowChapter;
            _vm = DataContext as MangaDetailViewModel;
            if (_vm != null) _vm.ChaptersListed += ShowChapter;
        };
    }

    // A chapter or two above the one to read, so it's clear where in the book this is.
    private void ShowChapter(int index) => Dispatcher.UIThread.Post(() =>
    {
        if (index < 6 || index >= ChapterList.ItemCount) return;
        UpdateLayout();
        ChapterList.ScrollIntoView(index);
        UpdateLayout();
        // That leaves it as the last row; what comes after it is what matters.
        if (ChapterList.FindAncestorOfType<ScrollViewer>() is { } list && ChapterList.ContainerFromIndex(index) is { } row)
            list.Offset = new Vector(0, list.Offset.Y + Math.Max(0, list.Viewport.Height - row.Bounds.Height * 3));
    }, DispatcherPriority.Loaded);
}
