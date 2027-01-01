using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using ClipForge.Engine.Data;

namespace ClipForge.Engine.Publishing;

/// <summary>ONCE-2: releases.jsonl next to the base; a return to a copy of the base does not touch it. A line is the whole row, the last one of a release counts.</summary>
internal sealed class ReleaseFile(DataFolder folder)
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    private readonly string path = Path.Combine(folder.Root, "releases.jsonl");

    /// <summary>The line is on the disk when this returns. Never makes the file: a lost one must be noticed.</summary>
    public void Append(Release row)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read);
        file.Seek(0, SeekOrigin.End);
        file.Write(Line(row));
        file.Flush(flushToDisk: true);
    }

    /// <summary>ONCE-4, before every sending. Brings the base and the file together.</summary>
    /// <returns>Why nothing may be sent until the user says so; null: everything agrees.</returns>
    public string? Agree(Database database)
    {
        var (rows, broken) = Read();
        var mine = Releases.Read(database.Connection, "step > 0 OR state = 'Queued'").ToDictionary(r => r.Id);
        var sent = mine.Values.Where(r => r.Step > 0).ToList();
        var before = PublishCommon.Read(database.Connection).Stopped;
        if (rows is null && sent.Count == 0 && before is null)
        {
            Write([]); // the first use
            return null;
        }

        var lost = sent.Count(r => rows?.ContainsKey(r.Id) != true);
        var isOld = rows?.Keys.Any(id => !mine.ContainsKey(id)) == true; // the base writes first, so this one is from before
        // Stopped by a refusal of the service, the file is looked at all the same: the user must be told about it too.
        var stopped = before is not null && !before.StartsWith(Publisher.Refused, StringComparison.Ordinal) ? before
            : rows is null ? "Файл отправок releases.jsonl пропал"
            : broken ? "Файл отправок releases.jsonl повреждён"
            : lost > 1 ? "В файле отправок releases.jsonl не хватает строк"
            : isOld ? "База старше файла отправок"
            : before;
        database.Write(transaction =>
        {
            // In the order of the file and not of the clock of the PC, which may have been set back; what did not go first, so it holds nothing.
            foreach (var row in rows?.Values.Where(r => !mine.TryGetValue(r.Id, out var known) || known.Step < r.Step).OrderBy(r => r.State != ReleaseState.NotOut).ToList() ?? [])
            {
                // Of the same clip and still in the queue: the one that went takes its place.
                Releases.Drop(transaction, database.Clock, row.Clip, "клип уже уходил: строка в releases.jsonl", Actor.Program);
                var state = row.State;
                // A clip is sent again only when the former sending is known not to have gone, so a line that said it was lost.
                if (state != ReleaseState.NotOut && Releases.Of(database.Connection, row.Clip) is { State: not ReleaseState.NotOut } other && other.Id != row.Id)
                    if (rows!.IndexOf(other.Id) > rows.IndexOf(row.Id))
                        state = ReleaseState.NotOut;
                    else
                        Releases.Save(transaction, database.Clock, other with { State = ReleaseState.NotOut, Reason = "не вышел: после этой отправки была новая" });
                Releases.Save(transaction, database.Clock, mine.TryGetValue(row.Id, out var known)
                    ? known with { State = state, Step = row.Step, SentAt = row.SentAt, ChangedAt = row.ChangedAt, PostId = row.PostId, Reason = null }
                    : row with { State = state });
            }

            if (stopped is null || stopped == before)
                return;
            Releases.Clear(transaction, database.Clock, stopped);
            PublishSettings.Stop(database.Connection, null, stopped);
        });
        if (stopped is null)
            foreach (var row in sent.Where(r => !rows!.TryGetValue(r.Id, out var there) || there.Step < r.Step))
                Append(row);
        return stopped;
    }

    /// <summary>ONCE-6, after the word of the user: the file is written anew from the base, which has taken all of it in; the former one stays aside.</summary>
    public void Renew(Database database)
    {
        Agree(database);
        ReadyFile.PutAside(path, database.Clock);
        Write(Releases.Read(database.Connection, "step > 0 ORDER BY rowid"));
    }

    private static byte[] Line(Release row) => [.. JsonSerializer.SerializeToUtf8Bytes(row, Json), (byte)'\n'];

    private void Write(IEnumerable<Release> rows)
    {
        File.WriteAllBytes(ReadyFile.Part(path), [.. rows.SelectMany(Line)]);
        ReadyFile.Commit(path, _ => null);
    }

    /// <summary>Null rows: there is no file. An end torn by a crash is cut off: the base has it, it is written first.</summary>
    private (OrderedDictionary<Guid, Release>? Rows, bool Broken) Read()
    {
        if (!File.Exists(path))
            return (null, false);
        var bytes = File.ReadAllBytes(path);
        OrderedDictionary<Guid, Release> rows = [];
        var broken = false;
        for (var start = 0; start < bytes.Length;)
        {
            var end = Array.IndexOf(bytes, (byte)'\n', start);
            var row = Parse(bytes.AsSpan(start, (end < 0 ? bytes.Length : end) - start));
            if (row is null)
                broken |= end >= 0;
            else if (!rows.TryGetValue(row.Id, out var known) || known.Step < row.Step)
                rows[row.Id] = row;
            if (end < 0)
            {
                using (var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read))
                {
                    file.SetLength(start);
                    file.Flush(flushToDisk: true);
                }

                if (row is not null) // only the end of the line was lost
                    Append(row);
                break;
            }

            start = end + 1;
        }

        return (rows, broken);
    }

    private static Release? Parse(ReadOnlySpan<byte> line)
    {
        try
        {
            return JsonSerializer.Deserialize<Release>(line, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
