using Avalonia.Controls;
using Avalonia.Input;
using Sentrychan.UI.ViewModels;
using System;

namespace Sentrychan.UI.Controls;

/// <summary>A show from Latest or Seasonal: its poster opens the details.</summary>
public partial class AnimeTile : UserControl
{
    public AnimeTile() => InitializeComponent();

    private void OnPosterTapped(object? sender, TappedEventArgs e) =>
        (DataContext as SeasonalAnimeVm)?.OpenDetailsCommand.Execute().Subscribe(_ => { }, _ => { });
}
