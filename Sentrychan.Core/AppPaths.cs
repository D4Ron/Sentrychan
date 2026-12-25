namespace Sentrychan.Core;

/// <summary>
/// Where Sentrychan keeps its own files: database, logs, caches, source packs, keys.
/// Everything that used to build <c>%AppData%/Sentrychan</c> by hand asks here instead, so
/// the preview flavour and tests can point the whole app somewhere else in one place.
/// </summary>
public static class AppPaths
{
    /// <summary>
    /// Environment variable that replaces the data directory outright. Needed for tests and
    /// manual testing: .NET resolves the roaming folder through the shell, not %APPDATA%, so
    /// redirecting that variable doesn't move anything.
    /// </summary>
    public const string DataDirVariable = "SENTRYCHAN_DATA_DIR";

    public const string FolderName = "Sentrychan";

    private static string RoamingRoot => PlatformRoot(CurrentOs,
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Environment.GetEnvironmentVariable("XDG_DATA_HOME"));

    public enum Os { Windows, MacOS, Linux }

    public static Os CurrentOs =>
        OperatingSystem.IsWindows() ? Os.Windows : OperatingSystem.IsMacOS() ? Os.MacOS : Os.Linux;

    /// <summary>
    /// The per-user folder that holds an app's data on each system, separated from the
    /// environment so it can be tested: %AppData% (Roaming) on Windows, as it always was;
    /// ~/Library/Application Support on macOS; $XDG_DATA_HOME, or ~/.local/share, on Linux.
    /// .NET's own ApplicationData maps to ~/.config on both of the latter, which is for settings,
    /// not a database and caches.
    /// </summary>
    public static string PlatformRoot(Os os, string windowsAppData, string home, string? xdgDataHome) => os switch
    {
        Os.Windows => windowsAppData,
        Os.MacOS => Path.Combine(home, "Library", "Application Support"),
        // The spec says a relative XDG_DATA_HOME is invalid and must be ignored.
        _ => !string.IsNullOrWhiteSpace(xdgDataHome) && Path.IsPathRooted(xdgDataHome)
            ? xdgDataHome
            : Path.Combine(home, ".local", "share"),
    };

    /// <summary>The app's data directory. Not created here — see <see cref="EnsureDataDir"/>.</summary>
    public static string DataDir => ResolveDataDir(Environment.GetEnvironmentVariable(DataDirVariable), RoamingRoot);

    /// <summary>
    /// Where "Sentrychan Preview", once an app of its own, kept its data; only read, to bring a
    /// library over (see <c>PreviewLibraryImport</c>). It sits beside an overridden data folder too,
    /// so trying that out never reaches for the real one.
    /// </summary>
    public static string PreviewDataDir => DataDir + " Preview";

    public static string Database => Path.Combine(DataDir, "sentrychan.db");
    public static string Logs     => Path.Combine(DataDir, "logs");
    public static string Sources  => Path.Combine(DataDir, "sources");
    public static string VaultKey => Path.Combine(DataDir, "vault.key");

    /// <summary>The Mihon extension bridge: the helper server it downloads and that server's own data.</summary>
    public static string MihonBridge => Path.Combine(DataDir, "mihon-bridge");

    /// <summary>A path inside the data directory.</summary>
    public static string Combine(params string[] parts) => Path.Combine([DataDir, .. parts]);

    public static string EnsureDataDir()
    {
        var dir = DataDir;
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>
    /// The rule behind <see cref="DataDir"/>, separated from the environment so it can be tested:
    /// a non-blank override wins (made absolute); otherwise a folder under the application-data root.
    /// </summary>
    public static string ResolveDataDir(string? overrideDir, string roamingRoot) =>
        string.IsNullOrWhiteSpace(overrideDir) ? Path.Combine(roamingRoot, FolderName) : Path.GetFullPath(overrideDir.Trim());
}
