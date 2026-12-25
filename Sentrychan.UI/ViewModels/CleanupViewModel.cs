using ReactiveUI;
using Sentrychan.Core.Cleanup;
using Sentrychan.Core.Vault;
using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reactive;
using System.Threading.Tasks;

namespace Sentrychan.UI.ViewModels;

public sealed class CleanupRowVm : ViewModelBase
{
    public CleanupRowVm(CleanupItem item, Action changed)
    {
        Item = item;
        _selected = item.Suggested;
        this.WhenAnyValue(x => x.Selected).Subscribe(_ => changed());
    }

    public CleanupItem Item { get; }
    public string Title => Item.Title;
    public string Explanation => Item.Explanation;
    public string Amount => Item.Bytes > 0 ? $"{Item.Count:N0}  ·  {VaultService.FormatSize(Item.Bytes)}" : $"{Item.Count:N0}";
    public string Examples => string.Join("\n", Item.Examples) + (Item.Count > Item.Examples.Count ? $"\nand {Item.Count - Item.Examples.Count:N0} more" : "");

    private bool _selected;
    public bool Selected { get => _selected; set => this.RaiseAndSetIfChanged(ref _selected, value); }
}

/// <summary>The Clean up dialog: what could go, how much it is, and the button that does it.</summary>
public sealed class CleanupViewModel : ViewModelBase
{
    private readonly CleanupService _cleanup;

    public CleanupViewModel(CleanupService cleanup)
    {
        _cleanup = cleanup;
        CleanCommand = ReactiveCommand.CreateFromTask(CleanAsync,
            this.WhenAnyValue(x => x.IsBusy, x => x.HasSelection, (busy, any) => !busy && any));
    }

    public ObservableCollection<CleanupRowVm> Rows { get; } = [];
    public ReactiveCommand<Unit, Unit> CleanCommand { get; }

    private bool _isBusy = true;
    public bool IsBusy { get => _isBusy; private set { this.RaiseAndSetIfChanged(ref _isBusy, value); this.RaisePropertyChanged(nameof(IsClean)); } }

    private bool _hasSelection;
    public bool HasSelection { get => _hasSelection; private set => this.RaiseAndSetIfChanged(ref _hasSelection, value); }

    private string _cleanText = "Clean up";
    public string CleanText { get => _cleanText; private set => this.RaiseAndSetIfChanged(ref _cleanText, value); }

    private string _status = string.Empty;
    public string Status { get => _status; private set => this.RaiseAndSetIfChanged(ref _status, value); }

    public bool IsClean => !IsBusy && Rows.Count == 0;

    public async Task LoadAsync()
    {
        IsBusy = true;
        try
        {
            var items = await _cleanup.ScanAsync();
            Rows.Clear();
            foreach (var item in items) Rows.Add(new CleanupRowVm(item, Count));
            Count();
        }
        catch (Exception ex) { Status = $"Couldn't look around: {ex.Message}"; }
        finally { IsBusy = false; }
    }

    private void Count()
    {
        var picked = Rows.Where(r => r.Selected).ToList();
        HasSelection = picked.Count > 0;
        var bytes = picked.Sum(r => r.Item.Bytes);
        CleanText = bytes > 0 ? $"Clean up {VaultService.FormatSize(bytes)}" : "Clean up";
    }

    private async Task CleanAsync()
    {
        IsBusy = true;
        try
        {
            var r = await _cleanup.CleanAsync(Rows.Where(x => x.Selected).Select(x => x.Item.Key).ToList());
            Status = $"{r.Removed:N0} removed{(r.Bytes > 0 ? $", {VaultService.FormatSize(r.Bytes)} freed" : "")}."
                     + (r.Failed > 0 ? $" {r.Failed:N0} couldn't be: they're in use, or can't go to the Recycle Bin." : "");
        }
        catch (Exception ex) { Status = $"Stopped: {ex.Message}"; }
        await LoadAsync();
    }
}
