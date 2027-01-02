using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Data;

/// <summary>DB-7: copies of the base in backup\, the last seven.</summary>
public static partial class Backup
{
    internal const string Daily = "daily";
    internal const string Upgrade = "upgrade";
    private const int Keep = 7;

    /// <summary>The first call of a calendar day makes a copy.</summary>
    public static void MakeDaily(Database database)
    {
        var today = Database.FileStamp(database.Clock)[..8];
        if (!Copies(database.Folder).Any(path =>
                Path.GetFileName(path) is var name && name.Contains($"-{today}-") && name.Contains(Daily)))
            Make(database, Daily);
    }

    /// <summary>The copies, oldest first. Other files in the folder are not ours and are never touched.</summary>
    public static List<string> Copies(DataFolder folder) => !Directory.Exists(folder.Backups)
        ? []
        : [.. Directory.EnumerateFiles(folder.Backups).Where(p => OurName().IsMatch(Path.GetFileName(p)))
            .Order(StringComparer.Ordinal)];

    internal static string Make(Database database, string why)
    {
        Directory.CreateDirectory(database.Folder.Backups);
        var part = Path.Combine(database.Folder.Backups, "clipforge.part.db");
        Write(database.Connection, part);
        var stem = Path.Combine(database.Folder.Backups, $"clipforge-{Database.FileStamp(database.Clock)}-{why}");
        var path = $"{stem}.db";
        for (var n = 2; File.Exists(path); n++)
            path = $"{stem}-{n}.db";
        ReadyFile.Move(part, path);

        // An update that fails at every start must not push out the daily copies: one copy per former version is enough.
        if (why.StartsWith(Upgrade, StringComparison.Ordinal))
            foreach (var old in Copies(database.Folder).Where(p => p != path && OurName().Match(Path.GetFileName(p)).Groups[1].Value == why))
                ReadyFile.Patiently(() => File.Delete(old));

        // The new copy stays even if the clock went back and it looks the oldest.
        foreach (var old in Copies(database.Folder).Where(p => p != path).SkipLast(Keep - 1))
            ReadyFile.Patiently(() => File.Delete(old));
        return path;
    }

    /// <summary>INST-1: a copy of the base as it is, before a new program updates it. The caller holds the lock of the folder.</summary>
    public static void To(DataFolder folder, string path)
    {
        if (!Path.IsPathFullyQualified(path) || Path.Exists(path) || !Directory.Exists(Path.GetDirectoryName(path)))
            throw new RefusedException("нужен полный путь к новому файлу в папке, которая уже есть");
        if (!Database.IsThere(folder))
            throw new RefusedException("базы нет, копировать нечего");
        try
        {
            using var connection = Database.Connect(folder.Database, SqliteOpenMode.ReadWrite);
            if (connection.Scalar<long>("PRAGMA application_id") != Database.BaseMark)
                throw new RefusedException("clipforge.db — не база ClipForge");
            var part = ReadyFile.Part(path);
            Write(connection, part);
            ReadyFile.Move(part, path);
        }
        catch (SqliteException e) when (Database.Damaged(e) is { } refused)
        {
            throw refused;
        }
    }

    private static void Write(SqliteConnection from, string part)
    {
        Clean(part);
        using (var copy = Database.Connect(part))
        {
            from.BackupDatabase(copy);
            // One file without a -wal of its own; the mark sits in the header itself.
            copy.Execute("PRAGMA journal_mode=DELETE");
            copy.Execute($"PRAGMA application_id={Database.CopyMark}");
            if (copy.Scalar<string>("PRAGMA integrity_check") != "ok")
                throw new RefusedException("база повреждена: целой копии сделать не удалось");
        }

        ReadyFile.Flush(part);
    }

    [GeneratedRegex(@"\Aclipforge-\d{8}-\d{6}-(daily|upgrade-v\d+)(-\d+)?\.db\z")]
    private static partial Regex OurName();

    /// <summary>A journal left by a crash would be played into the new file of the same name.</summary>
    internal static void Clean(string path)
    {
        foreach (var suffix in (string[])["", "-journal", "-wal", "-shm"])
            File.Delete(path + suffix);
    }
}
