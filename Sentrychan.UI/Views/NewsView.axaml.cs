using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Interactivity;
using Avalonia.Media;
using Sentrychan.UI.Services;
using Sentrychan.UI.ViewModels;

namespace Sentrychan.UI.Views;

/// <summary>
/// A poster is shown whole, on the dots; cut to a strip it was a pair of knees. Wide pictures fill the width.
/// </summary>
public static class PictureFit
{
    private static bool IsTall(IImage? image) => image != null && image.Size.Width < image.Size.Height * 1.15;
    public static readonly FuncValueConverter<IImage?, Stretch> Stretch = new(image => IsTall(image) ? Avalonia.Media.Stretch.Uniform : Avalonia.Media.Stretch.UniformToFill);
    public static readonly FuncValueConverter<IImage?, double> Height = new(image => image == null ? 330 : IsTall(image) ? 440 : Math.Clamp(662 / (image.Size.Width / image.Size.Height), 200, 400));
}

public partial class NewsView : UserControl
{
    private const double RoomForSide = 900;
    private NewsViewModel? _page;

    public NewsView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (_page != null) _page.BackToTop -= ToTop;
            _page = DataContext as NewsViewModel;
            if (_page != null) _page.BackToTop += ToTop;
        };
        SizeChanged += (_, e) => Side.IsVisible = e.NewSize.Width >= RoomForSide;
    }

    private void ToTop() => Scroller.Offset = default;

    private void OnScrolled(object? sender, ScrollChangedEventArgs e)
    {
        if (_page == null) return;
        _page.IsAtTop = Scroller.Offset.Y < 40;
        if (Scroller.Offset.Y + Scroller.Viewport.Height > Scroller.Extent.Height - 900) _page.ShowMore();
    }

    private void OnMention(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is NewsMention mention) ShellLauncher.OpenLink(mention.Link);
    }
}
