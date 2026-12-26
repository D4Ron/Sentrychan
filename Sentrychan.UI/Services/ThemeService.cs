using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Sentrychan.Core.Interfaces;
using System;

namespace Sentrychan.UI.Services;

public class ThemeService : IThemeService, ISecretModeService
{
    /// <summary>ISecretModeService implementation — mirrors IsSecretMode.</summary>
    public bool IsSecretModeActive => _isSecretMode;

    // Secret mode unlock phrase — change this to personalise your build.
    // Enter this phrase in Settings → the unlock box at the bottom, then press Enter.
    private const string PASSWORD = "ZABEAST";

    private bool _isSecretMode;
    private bool _hasUnlockedThisSession;
    private string _currentTheme = "Yoru";

    public bool IsSecretMode => _isSecretMode;
    public bool HasUnlockedThisSession => _hasUnlockedThisSession;

    public event Action<bool>? ThemeChanged;

    // The single ResourceDictionary we push into Application.Resources.MergedDictionaries.
    // Application.Resources outranks Application.Styles resources in Avalonia's
    // DynamicResource lookup, so whatever we put here overrides the GlobalStyles
    // palette — and swapping the dictionary raises the change notification that
    // every DynamicResource consumer listens for. This is the ONLY thing that
    // reliably repaints a running Avalonia app.
    private ResourceDictionary? _override;

    // ── Public API ─────────────────────────────────────────────────────
    public void ApplyNamedTheme(string themeName)
    {
        _currentTheme = string.IsNullOrWhiteSpace(themeName) ? "Yoru" : themeName;
        Rebuild();
    }

    public void ApplyLook(AppLook look)
    {
        if (AppLooks.Current == look) return;
        AppLooks.Current = look;
        Rebuild();
        Dispatcher.UIThread.Post(Controls.PixelSprite.LookChanged);
    }

    public bool TryUnlock(string password)
    {
        // A PIN the user set replaces the built-in code, which anyone can read in the source.
        var ok = SecretPin.IsSet ? SecretPin.Verify(password) : password == PASSWORD;
        if (ok) _hasUnlockedThisSession = true;
        return ok;
    }

    /// <summary>Requires the code again before secret mode can be re-entered.</summary>
    public void Lock() => _hasUnlockedThisSession = false;

    public void ActivateSecretMode()
    {
        if (_isSecretMode) return;
        _isSecretMode = true;
        Controls.AsyncImage.PrivateMode = true;
        Controls.PixelSprite.IsSentrykun = true;
        Rebuild();
        ThemeChanged?.Invoke(true);
    }

    public void DeactivateSecretMode()
    {
        if (!_isSecretMode) return;
        _isSecretMode = false;
        Controls.AsyncImage.PrivateMode = false;
        Controls.PixelSprite.IsSentrykun = false;
        Rebuild();
        ThemeChanged?.Invoke(false);
    }

    public void ToggleSecretMode()
    {
        if (_isSecretMode) DeactivateSecretMode();
        else ActivateSecretMode();
    }

    // ── Core: build the effective palette and swap it in ───────────────
    private void Rebuild()
    {
        Dispatcher.UIThread.Invoke(() =>
        {
            var app = Application.Current;
            if (app?.Resources == null) return;

            var next = Palette.Build(_currentTheme, _isSecretMode, AppLooks.Current == AppLook.Serious);
            // Menus, scroll bars and the like come from the system theme, which has a light and a dark side.
            app.RequestedThemeVariant = Palette.IsLight(_currentTheme, _isSecretMode)
                ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark;

            var merged = app.Resources.MergedDictionaries;
            if (_override != null) merged.Remove(_override);
            merged.Add(next);
            _override = next;
        });
    }
}
