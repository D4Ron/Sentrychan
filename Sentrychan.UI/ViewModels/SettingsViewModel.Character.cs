using Avalonia.Platform.Storage;
using ReactiveUI;
using Sentrychan.UI.Controls;
using Sentrychan.UI.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using System.Threading.Tasks;

namespace Sentrychan.UI.ViewModels;

/// <summary>One animation of the user's own character.</summary>
public sealed record OwnPose(SentryPose Pose, string Name, string Tip, bool Has, ReactiveCommand<Unit, Unit> Pick)
{
    public string State => Has ? "yours" : "missing";
    public double Strength => Has ? 1 : 0.35;
}

/// <summary>Settings → Appearance → Look → Your own. Pictures are kept at once; only the choice of the look waits for Save.</summary>
public partial class SettingsViewModel
{
    private static readonly (SentryPose Pose, string Name, string Tip)[] PoseNames =
    [
        (SentryPose.Idle, "Idle", "Standing about. Stands in for every animation that's missing"),
        (SentryPose.Patrol, "Patrol", "Walking, while something loads"),
        (SentryPose.Search, "Search", "Looking for something"),
        (SentryPose.Catch, "Catch", "Catching a download"),
        (SentryPose.Sleep, "Sleep", "Nothing going on, or monitoring paused"),
        (SentryPose.Error, "Error", "Something went wrong"),
        (SentryPose.Cheer, "Cheer", "Something worked"),
        (SentryPose.Read, "Read", "Manga, novels and news"),
        (SentryPose.Watch, "Watch", "The watch party"),
    ];

    public bool IsOwnLook => Look.Look == AppLook.Own;
    public bool HasOwnPictures => OwnCharacter.Exists;
    public IReadOnlyList<OwnPose> OwnPoses => PoseNames.Select(p => new OwnPose(p.Pose, p.Name, p.Tip, OwnCharacter.Has(p.Pose), ReactiveCommand.CreateFromTask(() => PickOwnAsync(p.Pose)))).ToList();

    private string? _ownLookNote;
    public string OwnLookStatus
    {
        get
        {
            var have = PoseNames.Count(p => OwnCharacter.Has(p.Pose));
            var state = have == 0 ? "No pictures yet, so Sentry-chan stays until you add some."
                : have == PoseNames.Length ? "All nine animations are yours."
                : $"{have} of {PoseNames.Length} animations are yours. {(OwnCharacter.Has(SentryPose.Idle) ? "Idle" : "The first one")} stands in for the rest.";
            return _ownLookNote == null ? state : $"{_ownLookNote} {state}";
        }
    }

    private ReactiveCommand<Unit, Unit>? _addOwn, _addOwnFolder, _saveOwn, _removeOwn;
    public ReactiveCommand<Unit, Unit> AddOwnPicturesCommand => _addOwn ??= ReactiveCommand.CreateFromTask(() => PickOwnAsync(null));
    public ReactiveCommand<Unit, Unit> AddOwnFolderCommand => _addOwnFolder ??= ReactiveCommand.CreateFromTask(async () =>
    {
        if (_owner == null) return;
        var picked = await _owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "The folder with your animations" });
        if (picked.Count > 0) await AddOwnAsync([picked[0].Path.LocalPath]);
    });
    public ReactiveCommand<Unit, Unit> SaveOwnExamplesCommand => _saveOwn ??= ReactiveCommand.CreateFromTask(async () =>
    {
        if (_owner == null) return;
        var picked = await _owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Where to put the examples" });
        if (picked.Count == 0) return;
        try
        {
            var folder = await Task.Run(() => OwnCharacter.SaveStartingSet(picked[0].Path.LocalPath, AppLook.Classic));
            Say($"The examples are in \"{System.IO.Path.GetFileName(folder)}\", with a note on what each animation shows.");
            ShellLauncher.OpenFolder(folder);
        }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException) { Fail($"The examples couldn't be saved: {e.Message}"); }
    });
    public ReactiveCommand<Unit, Unit> RemoveOwnPicturesCommand => _removeOwn ??= ReactiveCommand.Create(() =>
    {
        try { OwnCharacter.Remove(); Say("Taken out. The files are still in the app's data folder, in case you want them back."); }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException) { Fail($"The pictures couldn't be moved: {e.Message}"); }
    });

    private async Task PickOwnAsync(SentryPose? pose)
    {
        if (_owner == null) return;
        var picked = await _owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = pose == null ? "Pictures of your character" : $"Pictures for \"{pose}\"",
            AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType("Pictures and zips") { Patterns = ["*.gif", "*.png", "*.webp", "*.zip"] }],
        });
        if (picked.Count > 0) await AddOwnAsync(picked.Select(f => f.Path.LocalPath).ToList(), pose);
    }

    public async Task AddOwnAsync(IReadOnlyList<string> paths, SentryPose? pose = null)
    {
        try
        {
            var added = await Task.Run(() => OwnCharacter.Add(paths, pose));
            var left = added.Skipped.Count == 0 ? "" : $" Left out: {string.Join("; ", added.Skipped.Take(3))}{(added.Skipped.Count > 3 ? $", and {added.Skipped.Count - 3} more" : "")}.";
            Say(added.Poses.Count == 0 ? $"Nothing was added.{(left == "" ? " There were no pictures in it." : left)}" : $"Added {string.Join(", ", added.Poses)}.{left}");
        }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException) { Fail($"The pictures couldn't be kept: {e.Message}"); }
    }

    private void Say(string note)
    {
        _ownLookNote = note;
        this.RaisePropertyChanged(nameof(OwnLookStatus));
        this.RaisePropertyChanged(nameof(OwnPoses));
        this.RaisePropertyChanged(nameof(HasOwnPictures));
        PixelSprite.LookChanged();
    }
}
