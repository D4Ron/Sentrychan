using Avalonia.Controls;
using MediatR;
using Microsoft.EntityFrameworkCore;
using ReactiveUI;
using Sentrychan.Core.Data;
using Sentrychan.Core.Events;
using Sentrychan.Core.Interfaces;
using Sentrychan.Core.Models;
using Sentrychan.UI.Views.Dialogs;
using System;
using System.Collections.ObjectModel;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using Unit = System.Reactive.Unit;
using Sentrychan.Core.Services;
using System.IO;
using Sentrychan.UI.Services;
using Sentrychan.UI.Interfaces;
using System.Windows.Input;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Sentrychan.Core;

namespace Sentrychan.UI.ViewModels;

// What happens when the app opens: first-run questions, what's new, the sources guide, appearance.
public partial class MainWindowViewModel
{
    private int _initStarted;

    /// <summary>Startup work, once. Called when the main window opens — the dialogs need it.</summary>
    public async Task InitializeAsync()
    {
        // This used to run twice (the constructor started it as well as the window), so a new
        // user got every first-run dialog and the tutorial twice, stacked on top of each other.
        if (System.Threading.Interlocked.Exchange(ref _initStarted, 1) == 1) return;
        // Read before the first-run steps below mark themselves done.
        var usedBefore = await WasUsedBeforeAsync();
        await LoadSeriesAsync();
        await LoadAppearanceAsync();
        if (await MaybeOfferPreviewLibraryAsync()) return; // restarting into the copied library
        await MaybeAskStartupOptionsAsync();
        await CheckFirstRunAsync();
        await MaybeShowTutorialAsync();
        await MaybeShowSourcesGuideAsync();
        await MaybeShowWhatsNewAsync(usedBefore);
        await SyncMonitoringStateAsync();
        if (BuildInfo.IsTestBuild) _ = RunFirstStartDiagnosisAsync();
    }

    /// <summary>
    /// Once: what an installer's last page would ask — start at sign-in, and right after a Windows
    /// install (the installer opens the app by itself) whether to open it now at all. The Mac
    /// installer no longer opens the app, so there the question waits for the user's first start.
    /// </summary>
    private async Task MaybeAskStartupOptionsAsync()
    {
        if (!Sentrychan.UI.Services.LoginItem.IsSupported || _dbContextFactory == null) return;
        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync();
            if (await db.AppConfigs.AnyAsync(c => c.Key == Sentrychan.UI.Services.LoginItem.AskedKey)) return;
            if (GetMainWindow() is not { } owner) return;

            var justInstalled = App.JustInstalled && OperatingSystem.IsWindows();
            var choices = await new Sentrychan.UI.Views.Dialogs.InstallFinishedDialog(justInstalled)
                .ShowDialog<Sentrychan.UI.Views.Dialogs.InstallChoices?>(owner);
            if (choices == null) return; // closed without answering: ask next time
            Sentrychan.UI.Services.LoginItem.Set(choices.StartAtLogin);
            db.AppConfigs.Add(new Sentrychan.Core.Models.AppConfig { Key = Sentrychan.UI.Services.LoginItem.AskedKey, Value = choices.StartAtLogin ? "on" : "off" });
            await db.SaveChangesAsync();
            Console.WriteLine($"[Startup] start at sign-in: {choices.StartAtLogin}, open now: {choices.KeepOpen}");

            // "Open now" unticked: the installer's launch was all this was. Quit, the way an
            // installer that never started the app would leave things.
            if (!choices.KeepOpen && Avalonia.Application.Current?.ApplicationLifetime
                    is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime d)
                d.Shutdown();
        }
        catch (Exception ex) { Console.WriteLine($"[Startup] start-at-sign-in question failed: {ex}"); }
    }

    /// <summary>Test builds: the "Report a problem" pill in the top bar.</summary>
    public bool IsTestBuild => BuildInfo.IsTestBuild;

    public async Task ShowProblemReportAsync()
    {
        if (GetMainWindow() is { } owner) await new Sentrychan.UI.Views.Dialogs.ProblemReportDialog().ShowDialog(owner);
    }

    /// <summary>
    /// Test builds check themselves once per version, a little after the first start (once the
    /// title database and first-start dialogs have had their turn), and save the result for the
    /// tester to send — so a report exists even if they never think to make one.
    /// </summary>
    private async Task RunFirstStartDiagnosisAsync()
    {
        if (_dbContextFactory == null) return;
        try
        {
            // The informational version is the package's ("1.0.0-preview.16"); the assembly version never changes.
            var entry = System.Reflection.Assembly.GetEntryAssembly();
            var version = (entry?.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                              .FirstOrDefault() as System.Reflection.AssemblyInformationalVersionAttribute)?.InformationalVersion
                          ?? entry?.GetName().Version?.ToString() ?? "?";
            await using (var db = await _dbContextFactory.CreateDbContextAsync())
                if ((await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == Sentrychan.Core.Diagnostics.DiagnosticReport.FirstRunKey))?.Value == version)
                    return;

            await Task.Delay(TimeSpan.FromSeconds(20));
            var file = await Sentrychan.UI.Services.Diagnostics.WriteReportAsync("first start of this test version");

            await using (var db = await _dbContextFactory.CreateDbContextAsync())
            {
                var row = await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == Sentrychan.Core.Diagnostics.DiagnosticReport.FirstRunKey);
                if (row == null) db.AppConfigs.Add(new Sentrychan.Core.Models.AppConfig { Key = Sentrychan.Core.Diagnostics.DiagnosticReport.FirstRunKey, Value = version });
                else row.Value = version;
                await db.SaveChangesAsync();
            }

            Console.WriteLine($"[Diagnosis] first-start report saved: {file}");
            if (GetMainWindow() is { IsVisible: true } owner)
                await Sentrychan.UI.Views.Dialogs.ProblemReportDialog.ForExisting(file).ShowDialog(owner);
            else ShowToast("Report saved for the developer", file);
        }
        catch (Exception ex) { Console.WriteLine($"[Diagnosis] first-start report failed: {ex}"); }
    }

    /// <summary>An install that has a library or got past the tutorial — not one opening for the first time.</summary>
    private async Task<bool> WasUsedBeforeAsync()
    {
        if (_dbContextFactory == null) return false;
        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync();
            return await db.Series.AnyAsync() || await db.AppConfigs.AnyAsync(c => c.Key == "TutorialShown");
        }
        catch { return false; }
    }

    /// <summary>Once after an update: the notes that are new since the last start.</summary>
    private async Task MaybeShowWhatsNewAsync(bool usedBefore)
    {
        if (_dbContextFactory == null) return;
        try
        {
            var notes = Sentrychan.UI.Views.Dialogs.WhatsNewDialog.Notes();
            string? lastSeen;
            await using (var db = await _dbContextFactory.CreateDbContextAsync())
                lastSeen = (await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == Sentrychan.Core.Updates.Changelog.SeenKey))?.Value;

            var (show, remember) = Sentrychan.Core.Updates.Changelog.Unseen(notes, lastSeen, usedBefore);
            // Remembered first: a crash in the window mustn't bring it back at every start.
            if (remember != null)
            {
                await using var db = await _dbContextFactory.CreateDbContextAsync();
                var row = await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == Sentrychan.Core.Updates.Changelog.SeenKey);
                if (row == null) db.AppConfigs.Add(new Sentrychan.Core.Models.AppConfig { Key = Sentrychan.Core.Updates.Changelog.SeenKey, Value = remember });
                else row.Value = remember;
                await db.SaveChangesAsync();
            }
            if (show.Count > 0) await ShowWhatsNewAsync(show, "Since you last opened the app:");
        }
        catch (Exception ex) { Console.WriteLine($"[WhatsNew] {ex.Message}"); }
    }

    /// <summary>Opens the update notes (after an update, or every note from Settings → About).</summary>
    public async Task ShowWhatsNewAsync(IReadOnlyList<Sentrychan.Core.Updates.ChangelogEntry>? entries = null, string? subtitle = null)
    {
        if (GetMainWindow() is not { } owner) return;
        entries ??= Sentrychan.UI.Views.Dialogs.WhatsNewDialog.Notes();
        if (entries.Count == 0) return;
        await new Sentrychan.UI.Views.Dialogs.WhatsNewDialog(entries, subtitle ?? "Every update so far, newest first.").ShowDialog(owner);
    }

    /// <summary>
    /// The app ships with no sources, so a new user would otherwise meet an app that silently finds
    /// nothing. While there are none, the guide opens at every launch until the user opts out.
    /// </summary>
    private async Task MaybeShowSourcesGuideAsync()
    {
        if (_dbContextFactory == null) return;
        try
        {
            if (await SourcesGuideViewModel.HasAnySourcesAsync(_dbContextFactory)) return;
            if (await SourcesGuideViewModel.IsDismissedAsync(_dbContextFactory)) return;
            await ShowSourcesGuideAsync();
        }
        catch (Exception ex) { Console.WriteLine($"[SourcesGuide] {ex.Message}"); }
    }

    /// <summary>Opens the sources guide (at launch, or from Settings → Sources).</summary>
    public async Task ShowSourcesGuideAsync()
    {
        var owner = GetMainWindow();
        if (owner == null || _dbContextFactory == null) return;
        var vm = new SourcesGuideViewModel(_dbContextFactory, GetMainWindow);
        await vm.RefreshAsync();
        var exit = await new Sentrychan.UI.Views.Dialogs.SourcesGuideDialog { DataContext = vm }
            .ShowDialog<SourcesGuideExit?>(owner);
        if (exit == SourcesGuideExit.FeedSettings) await OpenSettingsAtAsync(SettingsViewModel.DownloadsTab);
        else if (exit == SourcesGuideExit.SourceSettings) await OpenSettingsAtAsync(SettingsViewModel.SourcesTab);
        else if (IsShowingSettings) SettingsVm?.RssFeedsVm?.LoadFeedsCommand.Execute().Subscribe();
    }

    /// <summary>
    /// Imports sources from whatever was picked or dropped, then shows what happened together with
    /// a live check — so a user can see at once whether the import really took.
    /// </summary>
    public async Task ImportSourcesAsync(IReadOnlyList<string> paths)
    {
        string summary;
        try { summary = (await Sentrychan.UI.Services.SourcesFileActions.ImportPathsAsync(paths)).Summary(); }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sources] import failed: {ex}");
            summary = "That couldn't be imported: " + ex.Message;
        }
        if (IsShowingSettings) SettingsVm?.RssFeedsVm?.LoadFeedsCommand.Execute().Subscribe();
        await ShowSourcesCheckAsync(summary, live: true);
    }

    /// <summary>The sources check, optionally under what an import just did.</summary>
    public async Task ShowSourcesCheckAsync(string? importSummary, bool live)
    {
        var owner = GetMainWindow();
        if (owner == null) return;
        var vm = new SourcesCheckViewModel { ImportSummary = importSummary };
        var dialog = new Sentrychan.UI.Views.Dialogs.SourcesCheckDialog { DataContext = vm };
        _ = vm.RunAsync(live);
        await dialog.ShowDialog(owner);
    }

    /// <summary>Reflect the real monitor state at startup so the button/label are honest.</summary>
    private async Task SyncMonitoringStateAsync()
    {
        try
        {
            var paused = false;
            if (_dbContextFactory != null)
            {
                await using var db = await _dbContextFactory.CreateDbContextAsync();
                paused = (await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == "MonitoringPaused"))?.Value == "true";
            }
            IsMonitoring = !paused && !IsPausedForOtherInstance;
        }
        catch { /* leave the default state */ }
    }

    /// <summary>
    /// Once, when an old "Sentrychan Preview" left a library behind: go on with that one or this one
    /// (see PreviewLibraryImport). Closing the dialog asks again next launch. Returns true when the
    /// app is restarting to open the copy.
    /// </summary>
    private async Task<bool> MaybeOfferPreviewLibraryAsync()
    {
        if (_dbContextFactory == null) return false;
        try
        {
            // Copied last session but not restarted since (the restart failed, or was interrupted).
            if (PreviewLibraryImport.IsStaged(AppPaths.DataDir))
            {
                ShowToast("Library copied", "Restart Sentrychan to open the library from Sentrychan Preview.");
                return false;
            }

            await using var db = await _dbContextFactory.CreateDbContextAsync();
            if (await db.AppConfigs.AnyAsync(c => c.Key == PreviewLibraryImport.AnsweredKey)) return false;
            var preview = await Task.Run(() => PreviewLibraryImport.Peek(AppPaths.PreviewDataDir));
            if (preview is null or { IsEmpty: true }) return false;
            var own = new PreviewLibraryImport.Library(await db.Series.CountAsync(), await db.Manga.CountAsync(), await LastUsedAsync(db));

            var owner = GetMainWindow();
            if (owner == null) return false;
            var brought = await new Sentrychan.UI.Views.Dialogs.PreviewLibraryDialog(preview, own).ShowDialog<bool?>(owner);
            if (brought == null) return false;
            if (brought == false)
            {
                db.AppConfigs.Add(new Sentrychan.Core.Models.AppConfig { Key = PreviewLibraryImport.AnsweredKey, Value = "true" });
                await db.SaveChangesAsync();
                // Everything waited for this answer (InstanceGuard.LibraryChoice); a restart sets it going.
                if (!InstanceGuard.LibraryChoice || App.Restart == null) return false;
                App.Restart();
                return true;
            }

            Services.LoginItem.ReplacePreview();
            // The copy is swapped in at startup, before the database is opened.
            if (App.Restart == null)
            {
                ShowToast("Library copied", "Restart Sentrychan to open it.");
                return false;
            }
            App.Restart();
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[PreviewImport] {ex.Message}");
            return false;
        }
    }

    // The database file itself was written a moment ago, by this start.
    private static async Task<DateTime> LastUsedAsync(AppDbContext db)
    {
        var times = new List<DateTime?>
        {
            await db.DownloadJobs.MaxAsync(j => (DateTime?)j.CreatedAt),
            await db.WatchHistory.MaxAsync(h => (DateTime?)h.WatchedAt),
            await db.Series.MaxAsync(x => (DateTime?)x.AddedAt),
            await db.Manga.MaxAsync(m => (DateTime?)m.AddedAt),
        };
        return (times.Max() ?? DateTime.UtcNow).ToLocalTime();
    }

    /// <summary>
    /// First-run setup: if the download/library folders aren't configured yet,
    /// prompt for them so monitoring and organizing actually do something.
    /// </summary>
    /// <summary>Shows the skippable how-to tour once, after the folder setup on first launch.</summary>
    private async Task MaybeShowTutorialAsync()
    {
        if (_dbContextFactory == null) return;
        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync();
            var shown = (await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == "TutorialShown"))?.Value;
            if (shown == "true") return;

            var owner = GetMainWindow();
            if (owner == null) return;

            await new Sentrychan.UI.Views.Dialogs.TutorialDialog().ShowDialog(owner);

            var e = await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == "TutorialShown");
            if (e != null) e.Value = "true";
            else db.AppConfigs.Add(new Sentrychan.Core.Models.AppConfig { Key = "TutorialShown", Value = "true" });
            await db.SaveChangesAsync();
        }
        catch (Exception ex) { Console.WriteLine($"[Tutorial] {ex.Message}"); }
    }

    /// <summary>Re-open the tour on demand (from Settings → About).</summary>
    public async Task ShowTutorialAsync()
    {
        var owner = GetMainWindow();
        if (owner == null) return;
        await new Sentrychan.UI.Views.Dialogs.TutorialDialog().ShowDialog(owner);
    }

    private async Task CheckFirstRunAsync()
    {
        if (_dbContextFactory == null) return;
        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync();
            async Task<string?> Get(string k) => (await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == k))?.Value;

            var download = await Get("DownloadPath");
            var library  = await Get("LibraryPath");

            // Both already set → nothing to do.
            if (!string.IsNullOrWhiteSpace(download) && !string.IsNullOrWhiteSpace(library)) return;

            // Only prompt once — a user who skipped shouldn't be nagged every launch.
            if (await Get("FirstRunPromptShown") == "true") return;

            var owner = GetMainWindow();
            if (owner == null) return;

            var dialog = new Sentrychan.UI.Views.Dialogs.FirstRunDialog();
            var result = await dialog.ShowDialog<(string Download, string Library)?>(owner);

            async Task Set(string k, string v)
            {
                var e = await db.AppConfigs.FirstOrDefaultAsync(c => c.Key == k);
                if (e != null) e.Value = v;
                else db.AppConfigs.Add(new Sentrychan.Core.Models.AppConfig { Key = k, Value = v });
            }

            await Set("FirstRunPromptShown", "true");
            if (result is { } r)
            {
                if (!string.IsNullOrWhiteSpace(r.Download)) await Set("DownloadPath", r.Download);
                if (!string.IsNullOrWhiteSpace(r.Library)) await Set("LibraryPath", r.Library);
                ShowToast("Setup complete", "Folders saved — you're ready to add series.");
            }
            await db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[FirstRun] {ex.Message}");
        }
    }

    private async Task LoadAppearanceAsync()
    {
        if (_dbContextFactory == null) return;
        await ReloadMangaUiStyleAsync();
        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync();
            var bgEntry = await db.AppConfigs
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Key == "BackgroundImagePath");
            BackgroundImagePath = bgEntry?.Value ?? string.Empty;

            var themeEntry = await db.AppConfigs
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Key == "SelectedTheme");
            var themeName = themeEntry?.Value;
            if (!string.IsNullOrEmpty(themeName))
                Avalonia.Threading.Dispatcher.UIThread.Post(() => _themeService?.ApplyNamedTheme(themeName));

            var look = Services.AppLooks.Parse((await db.AppConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.Key == Services.AppLooks.Key))?.Value);
            Avalonia.Threading.Dispatcher.UIThread.Post(() => _themeService?.ApplyLook(look));

            Controls.PixelSprite.Animate = (await db.AppConfigs.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Key == SettingsViewModel.AnimationsKey))?.Value != "false";
            Sentrychan.Core.Vault.AiContent.Hide = (await db.AppConfigs.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Key == Sentrychan.Core.Vault.AiContent.HideKey))?.Value == "true";

            var layout = (await db.AppConfigs.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Key == "LayoutMode"))?.Value;
            if (!string.IsNullOrEmpty(layout))
                Avalonia.Threading.Dispatcher.UIThread.Post(() => LayoutMode = layout);
        }
        catch { /* non-fatal */ }
    }
}
