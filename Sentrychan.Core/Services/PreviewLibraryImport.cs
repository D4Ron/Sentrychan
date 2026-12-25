using Microsoft.Data.Sqlite;
using Sentrychan.Core.Secrets;

namespace Sentrychan.Core.Services;

/// <summary>
/// "Sentrychan Preview" used to be an app of its own, with its own data folder. There's one app now;
/// this carries a preview's library into it. The preview's folder is only read (plain file copies,
/// never opened for writing), so nothing is lost if the answer turns out wrong.
///
/// Two steps, because this app's own database is already open by the time anyone can answer a dialog:
/// <list type="number">
/// <item><see cref="Stage"/> (while running) copies the preview's data into a staging folder inside
/// the data directory and fixes the copy up. Nothing live is touched.</item>
/// <item><see cref="ApplyStaged"/> (next startup, before anything opens the database) swaps the
/// staged files in. What they replace is kept in a dated backup folder, not deleted.</item>
/// </list>
/// </summary>
public static class PreviewLibraryImport
{
    /// <summary>AppConfigs key: the offer has been answered (or this library came from a preview).</summary>
    public const string AnsweredKey = "PreviewImportAnswered";

    private const string StagingName    = "import-from-preview";
    private const string StagingTmpName = StagingName + ".tmp";
    public const string BackupPrefix    = "before-preview-import-";
    private const string DatabaseName   = "sentrychan.db";
    private const string VaultKeyName   = "vault.key";

    // Everything else comes along: covers, source packs, downloads in progress, the Mihon helper
    // and its own database (manga from it are stored under that database's ids).
    private static bool LeftBehind(string name) =>
        name is "logs" or DatabaseName + "-shm"
        || name.StartsWith("import-from-", StringComparison.Ordinal)
        || name.StartsWith("before-", StringComparison.Ordinal);

    /// <summary>What a data folder holds, for the dialog that asks which library to keep.</summary>
    public sealed record Library(int Shows, int Manga, DateTime LastUsed)
    {
        public bool IsEmpty => Shows + Manga == 0;
    }

    /// <summary>Looks into a data folder without changing it. Null when there's no readable library there.</summary>
    public static Library? Peek(string dir)
    {
        var path = Path.Combine(dir, DatabaseName);
        if (!File.Exists(path)) return null;
        try
        {
            // immutable: SQLite takes no lock and leaves no -shm or -wal file behind.
            using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = new Uri(path).AbsoluteUri + "?immutable=1",
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString());
            conn.Open();
            int Count(string table)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"SELECT COUNT(*) FROM {table}";
                return Convert.ToInt32(cmd.ExecuteScalar());
            }
            var used = File.GetLastWriteTime(path);
            var wal = path + "-wal";
            if (File.Exists(wal) && File.GetLastWriteTime(wal) > used) used = File.GetLastWriteTime(wal);
            return new Library(Count("Series"), Count("Manga"), used);
        }
        catch (SqliteException) { return null; }
    }

    /// <summary>
    /// A preview library is there and this app hasn't been told what to do about it. Call at startup,
    /// before anything opens the database.
    /// </summary>
    public static bool IsUnanswered(string previewDir, string dataDir)
    {
        // A library that was already brought over once is never up for replacement again.
        if (IsStaged(dataDir) || Directory.Exists(dataDir) && Directory.EnumerateDirectories(dataDir, BackupPrefix + "*").Any()) return false;
        if (Peek(previewDir) is null or { IsEmpty: true }) return false;

        var own = Path.Combine(dataDir, DatabaseName);
        if (!File.Exists(own)) return true;
        try
        {
            // Not Peek's "immutable": that skips the -wal, and an app that was killed leaves its answer there.
            using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = own, Mode = SqliteOpenMode.ReadWrite, Pooling = false,
            }.ToString());
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM AppConfigs WHERE Key = $k";
            cmd.Parameters.AddWithValue("$k", AnsweredKey);
            return Convert.ToInt32(cmd.ExecuteScalar()) == 0;
        }
        // Unreadable: leave it alone. Startup says what's wrong with it.
        catch (SqliteException) { return false; }
    }

    /// <summary>Whether a staged copy is waiting for the next startup.</summary>
    public static bool IsStaged(string dataDir) => Directory.Exists(Path.Combine(dataDir, StagingName));

    /// <summary>
    /// Copies the preview's data into <c>&lt;dataDir&gt;/import-from-preview</c> and adjusts the copy.
    /// Only call while the preview isn't running: its database is copied as files, which is consistent
    /// only when nothing is writing to it. The folder appears under its final name only once complete,
    /// so an interrupted copy is never applied.
    /// </summary>
    /// <param name="previewStore">
    /// What the preview sealed its secrets with, where that isn't what this app uses: macOS and Linux
    /// keep one key per app name, so there the vault's key has to be sealed again. Null on Windows.
    /// </param>
    public static void Stage(string previewDir, string dataDir, ISecretStore? previewStore = null, ISecretStore? ownStore = null)
    {
        if (!File.Exists(Path.Combine(previewDir, DatabaseName)))
            throw new FileNotFoundException("There's no Sentrychan Preview library here.", Path.Combine(previewDir, DatabaseName));

        var tmp   = Path.Combine(dataDir, StagingTmpName);
        var final = Path.Combine(dataDir, StagingName);
        if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        if (Directory.Exists(final)) Directory.Delete(final, recursive: true);
        Directory.CreateDirectory(tmp);

        // A -wal left by an unclean exit holds committed data; it goes along and SQLite folds it in
        // when the copy is opened below. The -shm is only an index and is rebuilt.
        foreach (var file in Directory.EnumerateFiles(previewDir))
            if (!LeftBehind(Path.GetFileName(file))) File.Copy(file, Path.Combine(tmp, Path.GetFileName(file)));
        foreach (var dir in Directory.EnumerateDirectories(previewDir))
        {
            var name = Path.GetFileName(dir);
            // The sign-in is sealed with the preview's key too; signing in again is easier than explaining that.
            if (LeftBehind(name) || name == "Auth" && previewStore != null) continue;
            CopyDirectory(dir, Path.Combine(tmp, name));
        }

        var key = Path.Combine(tmp, VaultKeyName);
        if (previewStore != null && File.Exists(key))
            File.WriteAllBytes(key, (ownStore ?? SecretStores.Current).Protect(
                previewStore.Unprotect(File.ReadAllBytes(key), Vault.VaultService.KeyEntropy), Vault.VaultService.KeyEntropy));

        FixUpDatabase(Path.Combine(tmp, DatabaseName), previewDir, dataDir, previewStore, ownStore);
        Directory.Move(tmp, final);
    }

    /// <summary>
    /// Swaps a staged copy in. Must run before anything opens the database. Returns false when
    /// nothing was staged. Whatever the copy replaces moves to a new
    /// <c>before-preview-import-&lt;timestamp&gt;</c> folder — new each time, so a retry after a
    /// failed swap can't overwrite the backup of the first attempt.
    /// </summary>
    public static bool ApplyStaged(string dataDir)
    {
        var staged = Path.Combine(dataDir, StagingName);
        if (!Directory.Exists(staged)) return false;

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var backup = Path.Combine(dataDir, $"{BackupPrefix}{stamp}");
        for (var n = 2; Directory.Exists(backup); n++)
            backup = Path.Combine(dataDir, $"{BackupPrefix}{stamp}-{n}");
        Directory.CreateDirectory(backup);

        // The database goes last: if a move before it fails, the next start still finds the copy
        // staged and this app's own library in place.
        foreach (var from in Directory.EnumerateFileSystemEntries(staged).ToList()
                     .OrderBy(p => Path.GetFileName(p) == DatabaseName))
        {
            var to = Path.Combine(dataDir, Path.GetFileName(from));
            if (Path.GetFileName(from) == DatabaseName)
                foreach (var suffix in new[] { "-wal", "-shm" }) MoveAside(to + suffix, backup);
            MoveAside(to, backup);
            if (Directory.Exists(from)) Directory.Move(from, to);
            else File.Move(from, to);
        }

        Directory.Delete(staged, recursive: true);
        return true;
    }

    /// <summary>
    /// Adjusts the copied database. Plain SQL rather than EF: the copy may be at an older schema
    /// version, and the normal startup migration brings it up to date.
    /// </summary>
    private static void FixUpDatabase(string dbPath, string previewDir, string dataDir, ISecretStore? previewStore, ISecretStore? ownStore)
    {
        // Pooling off so the connection really closes, which checkpoints the WAL into the file.
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ToString());
        conn.Open();
        using var tx = conn.BeginTransaction();

        void Exec(string sql, params (string Name, object Value)[] ps)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
            cmd.ExecuteNonQuery();
        }

        string? Config(string key)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT Value FROM AppConfigs WHERE Key = $k";
            cmd.Parameters.AddWithValue("$k", key);
            return cmd.ExecuteScalar() as string;
        }

        void SetConfig(string key, string value)
        {
            Exec("DELETE FROM AppConfigs WHERE Key = $k", ("$k", key));
            Exec("INSERT INTO AppConfigs (Key, Value) VALUES ($k, $v)", ("$k", key), ("$v", value));
        }

        // The preview's vault stays where it is. Normally its place is on record; if it never was,
        // the folder the preview would have picked, not the one this app would.
        if (string.IsNullOrWhiteSpace(Config("VaultRoot")) && Config("LibraryPath") is { Length: > 0 } library
            && Directory.Exists(Path.Combine(library, ".cache-preview")))
            SetConfig("VaultRoot", Path.Combine(library, ".cache-preview"));

        // Posters, covers and some settings point into the preview's folder; the copies live in ours.
        // Compared with substr, not LIKE, so '_' and '%' in a path are literal.
        var oldPrefix = Path.TrimEndingDirectorySeparator(previewDir) + Path.DirectorySeparatorChar;
        var newPrefix = Path.TrimEndingDirectorySeparator(dataDir) + Path.DirectorySeparatorChar;
        foreach (var (table, column) in new[] { ("Series", "PosterPath"), ("Manga", "CoverPath"), ("AppConfigs", "Value") })
            Exec($"UPDATE {table} SET {column} = $new || substr({column}, length($old) + 1) " +
                 $"WHERE substr({column}, 1, length($old)) = $old",
                 ("$old", oldPrefix), ("$new", newPrefix));

        if (previewStore != null)
        {
            var secrets = new List<(string Key, string Value)>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT Key, Value FROM AppConfigs";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    if (!reader.IsDBNull(1) && SecretProtector.IsProtected(reader.GetString(1)))
                        secrets.Add((reader.GetString(0), reader.GetString(1)));
            }
            foreach (var (key, value) in secrets)
                SetConfig(key, SecretProtector.Protect(SecretProtector.Unprotect(value, previewStore), ownStore));
        }

        SetConfig(AnsweredKey, "true");
        tx.Commit();
    }

    private static void MoveAside(string path, string backup)
    {
        var dest = Path.Combine(backup, Path.GetFileName(path));
        if (File.Exists(path)) File.Move(path, dest);
        else if (Directory.Exists(path)) Directory.Move(path, dest);
    }

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from))
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)), overwrite: false);
        foreach (var dir in Directory.EnumerateDirectories(from))
            CopyDirectory(dir, Path.Combine(to, Path.GetFileName(dir)));
    }
}
