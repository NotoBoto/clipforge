using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace ClipForge.Engine.Logs;

/// <summary>
/// LOG-1: the technical log, text files in <c>logs\</c>: one a day for the application, one for every
/// start of a step. Everything goes through <see cref="AddressFilter"/> (LOG-2). Our own code writes only
/// numbers, ids, names of steps and its own phrases; an exception — with <see cref="Write(string, Exception)"/>.
/// </summary>
public sealed class TechLog : IDisposable
{
    private static readonly TimeSpan Kept = TimeSpan.FromDays(14);

    private readonly Lock gate = new();
    private readonly TimeProvider time;
    private readonly Func<DateTimeOffset, string> name;
    private StreamWriter? writer;
    private string? opened;
    private bool disposed;

    private TechLog(TimeProvider? time, Func<DateTimeOffset, string> name)
    {
        this.time = time ?? TimeProvider.System;
        this.name = name;
    }

    /// <summary>The log of the application: a new file every day.</summary>
    public static TechLog Daily(string logsFolder, TimeProvider? time = null) =>
        new(time, now => Path.Combine(logsFolder, now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".log"));

    /// <summary>The log of one start of a step.</summary>
    public static TechLog ForStep(string logsFolder, string step, TimeProvider? time = null)
    {
        var started = (time ?? TimeProvider.System).GetLocalNow().ToString("yyyy-MM-dd-HHmmss-fff", CultureInfo.InvariantCulture);
        return new(time, _ => Path.Combine(logsFolder, $"{started}-{step}.log"));
    }

    /// <summary>Deletes the logs older than 14 days: only <c>*.log</c> lying in the folder itself.</summary>
    public static void DeleteOld(string logsFolder, TimeProvider? time = null)
    {
        if (!Directory.Exists(logsFolder))
        {
            return;
        }

        var edge = (time ?? TimeProvider.System).GetUtcNow().UtcDateTime - Kept;
        foreach (var file in Directory.EnumerateFiles(logsFolder, "*.log"))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(file) < edge)
                {
                    File.Delete(file);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Open in another program: the next clean-up takes it.
            }
        }
    }

    /// <summary>A log that cannot be written (the disk is full) does not stop the work.</summary>
    /// <returns>False: the line is not in the log.</returns>
    public bool Write(string line)
    {
        lock (gate)
        {
            if (disposed)
            {
                return false;
            }

            var now = time.GetLocalNow();
            try
            {
                Open(name(now)).WriteLine($"{now:HH:mm:ss.fff} {AddressFilter.Clean(line)}");
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Close();
                return false;
            }
        }
    }

    /// <summary>LOG-2: the types and the place of an exception, without its text: the text may hold speech or chat.</summary>
    /// <returns>False: the log does not hold it all.</returns>
    public bool Write(string what, Exception error)
    {
        var written = true;
        for (var e = error; e is not null; e = e.InnerException)
        {
            var frames = new StackTrace(e, fNeedFileInfo: true).GetFrames();
            var frame = frames.FirstOrDefault(f => f.GetMethod()?.DeclaringType?.Namespace?.StartsWith("ClipForge") == true) ?? frames.FirstOrDefault();
            var method = frame?.GetMethod();
            written &= Write($"{what}: {e.GetType().Name} in {method?.DeclaringType?.Name}.{method?.Name}, line {frame?.GetFileLineNumber() ?? 0}");
        }

        return written;
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            Close();
        }
    }

    private StreamWriter Open(string path)
    {
        if (writer is null || opened != path)
        {
            Close();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            writer = new StreamWriter(file, new UTF8Encoding(false)) { AutoFlush = true };
            opened = path;
        }

        return writer;
    }

    private void Close()
    {
        try
        {
            writer?.Dispose();
        }
        catch (IOException)
        {
            // The rest of the buffer did not fit on the disk.
        }

        writer = null;
    }
}
