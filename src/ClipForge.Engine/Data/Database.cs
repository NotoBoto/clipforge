using System.Buffers.Binary;
using System.Globalization;
using System.Reflection;
using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Data;

/// <summary>
/// DB-1, DB-2: a connection to clipforge.db. Not for use from several threads at once: every thread that works on its own opens
/// its own. Writing — only with <see cref="Write{T}"/> and never on the thread of the window: it waits for the writing of the others.
/// </summary>
public sealed class Database : IDisposable
{
    // PRAGMA application_id tells our base, and a copy of it, from any other SQLite file.
    internal const int BaseMark = 0x436C4672;
    internal const int CopyMark = 0x436C4363;

    private const string RestoreCommand = "restore <файл из папки backup>";

    internal static readonly IReadOnlyList<string> Migrations = ReadMigrations();

    private Database(DataFolder folder, TimeProvider clock, SqliteConnection connection) =>
        (Folder, Clock, Connection) = (folder, clock, connection);

    public DataFolder Folder { get; }
    public TimeProvider Clock { get; }
    public SqliteConnection Connection { get; }

    public static Database Open(DataFolder folder, TimeProvider? clock = null) =>
        Open(folder, clock ?? TimeProvider.System, Migrations);

    internal static Database Open(DataFolder folder, TimeProvider clock, IReadOnlyList<string> migrations)
    {
        _ = IsThere(folder);
        SqliteConnection? connection = null;
        try
        {
            connection = Connect(folder.Database);
            var version = Version(connection);
            var isNew = version == 0 && connection.Scalar<long>("SELECT count(*) FROM sqlite_master") == 0;
            if (!isNew && connection.Scalar<long>("PRAGMA application_id") != BaseMark)
                throw new RefusedException("clipforge.db — не база ClipForge");
            if (version > migrations.Count)
                throw new RefusedException("база новее программы; обновите программу");

            connection.Execute("PRAGMA journal_mode=WAL");
            var database = new Database(folder, clock, connection);
            if (!isNew && version < migrations.Count)
                Backup.Make(database, $"{Backup.Upgrade}-v{version}");
            Migrate(connection, clock, migrations);
            return database;
        }
        catch (Exception e)
        {
            connection?.Dispose();
            if (Damaged(e) is { } refused)
                throw refused;
            throw;
        }
    }

    /// <summary>CMD-4, `status`: only for reading, next to a working `run`. Null: there is no base yet.</summary>
    public static Database? OpenToRead(DataFolder folder, TimeProvider? clock = null)
    {
        SqliteConnection? connection = null;
        try
        {
            if (!IsThere(folder))
                return null;
            connection = Connect(folder.Database, SqliteOpenMode.ReadOnly);
            // The tables first: the mark comes in one transaction with them, and that may end between the two reads.
            var isEmpty = connection.Scalar<long>("SELECT count(*) FROM sqlite_master") == 0;
            var mark = connection.Scalar<long>("PRAGMA application_id");
            if (isEmpty && mark == 0) // another command is creating the base right now
            {
                connection.Dispose();
                return null;
            }

            if (mark != BaseMark)
                throw new RefusedException("clipforge.db — не база ClipForge");
            if (Version(connection) != Migrations.Count)
                throw new RefusedException("база другой версии: старую обновит run, для новой обновите программу");
            return new Database(folder, clock ?? TimeProvider.System, connection);
        }
        catch (Exception e)
        {
            connection?.Dispose();
            if (e is IOException or SqliteException { SqliteErrorCode: 14 }) // SQLITE_CANTOPEN: `restore` is moving the files
                throw new RefusedException("базу сейчас не открыть: идёт restore, или её держит другая программа; повторите позже", e);
            if (Damaged(e) is { } refused)
                throw refused;
            throw;
        }
    }

    /// <summary>All changes go through here: everything inside is saved together or not at all.</summary>
    public T Write<T>(Func<SqliteTransaction, T> change)
    {
        using var transaction = Connection.BeginTransaction();
        var result = change(transaction);
        transaction.Commit();
        return result;
    }

    public void Write(Action<SqliteTransaction> change) => Write(transaction =>
    {
        change(transaction);
        return true;
    });

    public string Now() => Stamp(Clock);

    public void Dispose() => Connection.Dispose();

    internal static string Stamp(TimeProvider clock) => Stamp(clock.GetUtcNow())!;

    internal static string? Stamp(DateTimeOffset? time) =>
        time?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>For names of files and folders, in local time: the user reads them.</summary>
    internal static string FileStamp(TimeProvider clock) =>
        clock.GetLocalNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);

    internal static bool IsThere(DataFolder folder)
    {
        if (!Directory.Exists(folder.Root))
            throw new RefusedException("папки данных нет");
        if (new FileInfo(folder.Database) is not { Exists: true, Length: > 0 })
            return Restore.IsUnfinished(folder)
                ? throw new RefusedException($"возврат не закончен, повторите {RestoreCommand}")
                : false;
        // Before SQLite touches the file: a -wal of the former base may lie next to a copy put here by hand.
        if (Mark(folder.Database) == CopyMark)
            throw new RefusedException($"на месте базы лежит копия; вернитесь к ней командой {RestoreCommand}");
        return true;
    }

    internal static RefusedException? Damaged(Exception e) => e is SqliteException { SqliteErrorCode: 11 or 26 } // SQLITE_CORRUPT, SQLITE_NOTADB
        ? new RefusedException($"база повреждена; вернитесь к копии командой {RestoreCommand}", e)
        : null;

    /// <summary>Without the pool: a closed connection really lets go of the file, or it could not be renamed.</summary>
    internal static SqliteConnection Connect(string path, SqliteOpenMode mode = SqliteOpenMode.ReadWriteCreate)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            ForeignKeys = true,
            Pooling = false,
        }.ToString());
        try
        {
            connection.Open();
            connection.Execute("PRAGMA synchronous=FULL");
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    internal static long Version(SqliteConnection connection) => connection.Scalar<long>("PRAGMA user_version");

    internal static void Migrate(SqliteConnection connection, TimeProvider clock, IReadOnlyList<string> migrations)
    {
        for (var version = (int)Version(connection); version < migrations.Count; version++)
        {
            using var transaction = connection.BeginTransaction();
            connection.Execute(migrations[version], ("$now", Stamp(clock)));
            connection.Execute($"PRAGMA application_id={BaseMark}");
            connection.Execute($"PRAGMA user_version={version + 1}");
            transaction.Commit();
        }
    }

    /// <summary>The application_id in the header of the file, 0 when it is not an SQLite file; SQLite is not involved.</summary>
    internal static int Mark(string path)
    {
        var header = new byte[100];
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) == header.Length
            && header.AsSpan().StartsWith("SQLite format 3\0"u8)
            ? BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(68))
            : 0;
    }

    private static string[] ReadMigrations()
    {
        var assembly = Assembly.GetExecutingAssembly();
        const string prefix = "ClipForge.Engine.Migrations.";
        var names = assembly.GetManifestResourceNames().Where(n => n.StartsWith(prefix, StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).ToArray();
        for (var i = 0; i < names.Length; i++)
            if (!names[i].StartsWith($"{prefix}{i + 1:000}_", StringComparison.Ordinal))
                throw new InvalidOperationException($"migration {i + 1:000} is missing");
        return [.. names.Select(name =>
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            return reader.ReadToEnd();
        })];
    }
}
