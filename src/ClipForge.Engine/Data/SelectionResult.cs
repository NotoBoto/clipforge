using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Data;

/// <summary>Everything the selection returned about one piece. MergedFrom, ChatBursts and Donations are JSON.</summary>
/// <param name="NotClipReason">Null: it becomes a clip.</param>
/// <param name="ErasedCaption">The caption the swear word check erased (CAP-2); Caption is empty then.</param>
public sealed record Candidate(
    int? Place, double Start, double End, double FirstScore, string FirstReason, double Score, string Reason,
    string? NotClipReason = null, string MergedFrom = "[]", string ChatBursts = "[]", string Donations = "[]",
    string Caption = "", string? ErasedCaption = null);

/// <summary>What the choice was made with. Design is JSON.</summary>
public sealed record SelectionSettings(string Model, string RequestsVersion, int MinLength, int MaxLength, int Clips, string Design);

public static class SelectionResult
{
    /// <summary>
    /// DB-4, DB-5: candidates, clips, their steps, the journal and the mark "done" in one transaction. A step that is
    /// already done changes nothing, so a repeat makes no second set of clips.
    /// </summary>
    /// <param name="noClipsReason">Why there are no clips (SEL-14); needed when no candidate becomes one.</param>
    /// <param name="cut">How many of the proposed were cut by the longest clip (SEL-6).</param>
    public static void Save(Database database, long step, IReadOnlyList<Candidate> candidates, SelectionSettings settings,
        string? noClipsReason = null, int cut = 0) => database.Write(transaction =>
    {
        var connection = database.Connection;
        var (recording, state) = connection.Query("SELECT recording_id, state FROM steps WHERE id = $id AND name = $name",
            r => (r.GetString(0), r.GetString(1)), ("$id", step), ("$name", nameof(StepName.Selection))).Single();
        if (state == nameof(StepState.Done))
            return;

        using var design = JsonDocument.Parse(settings.Design);
        var used = JsonSerializer.Serialize(new
        {
            model = settings.Model,
            requests_version = settings.RequestsVersion,
            min_length = settings.MinLength,
            max_length = settings.MaxLength,
            clips = settings.Clips,
            design = design.RootElement,
        }, Journal.Json);
        foreach (var candidate in candidates)
            Save(transaction, database, recording, candidate, settings, used);
        if (cut > 0)
            Journal.Write(transaction, database.Clock, new JournalEntry(Actor.Program, JournalEvent.CandidatesCut, $"обрезано до {settings.MaxLength} с: {cut}")
            {
                RecordingId = recording,
                Settings = used,
            });
        if (candidates.All(c => c.NotClipReason is not null))
            FinishWithoutClips(transaction, database.Clock, recording,
                noClipsReason ?? throw new ArgumentNullException(nameof(noClipsReason)), used);
        Steps.Complete(transaction, database.Clock, step);
    });

    /// <summary>SEL-14, ASR-4: the recording is finished, and that is not an error.</summary>
    public static void FinishWithoutClips(SqliteTransaction transaction, TimeProvider clock, string recording, string reason,
        string? settings = null)
    {
        transaction.Connection!.Execute("UPDATE recordings SET no_clips_reason = $reason WHERE id = $id",
            ("$reason", reason), ("$id", recording));
        Journal.Write(transaction, clock, new JournalEntry(Actor.Program, JournalEvent.FinishedWithoutClips, reason)
        {
            RecordingId = recording,
            Settings = settings,
        });
    }

    /// <summary>The words are the model's: an empty answer must not stop the selection for good (the journal wants a reason).</summary>
    private static string Said(string reason) => string.IsNullOrWhiteSpace(reason) ? "модель не назвала причину" : reason;

    private static void Save(SqliteTransaction transaction, Database database, string recording, Candidate candidate,
        SelectionSettings settings, string used)
    {
        var connection = database.Connection;
        var id = connection.Scalar<long>(
            """
            INSERT INTO candidates (recording_id, place, start_s, end_s, first_score, first_reason, score, reason, merged_from, not_clip_reason)
            VALUES ($recording, $place, $start, $end, $first_score, $first_reason, $score, $reason, $merged, $not_clip)
            RETURNING id
            """,
            ("$recording", recording), ("$place", candidate.Place), ("$start", candidate.Start), ("$end", candidate.End),
            ("$first_score", candidate.FirstScore), ("$first_reason", candidate.FirstReason), ("$score", candidate.Score),
            ("$reason", candidate.Reason), ("$merged", candidate.MergedFrom), ("$not_clip", candidate.NotClipReason));
        var entry = new JournalEntry(Actor.Program, JournalEvent.CandidateDropped, candidate.NotClipReason ?? Said(candidate.Reason))
        {
            RecordingId = recording,
            CandidateId = id,
            Scores = JsonSerializer.Serialize(new { first = candidate.FirstScore, second = candidate.Score }, Journal.Json),
            Settings = used,
        };
        if (candidate.NotClipReason is not null)
        {
            Journal.Write(transaction, database.Clock, entry);
            return;
        }

        var clip = Guid.NewGuid();
        connection.Execute(
            """
            INSERT INTO clips (id, recording_id, candidate_id, start_s, end_s, first_score, first_reason, score, reason,
                chat_bursts, donations, model, requests_version, min_length_s, max_length_s, design, caption, video_path, sheet_path)
            VALUES ($id, $recording, $candidate, $start, $end, $first_score, $first_reason, $score, $reason,
                $bursts, $donations, $model, $requests, $min_length, $max_length, $design, $caption, $video, $sheet)
            """,
            ("$id", clip.ToString()), ("$recording", recording), ("$candidate", id), ("$start", candidate.Start),
            ("$end", candidate.End), ("$first_score", candidate.FirstScore), ("$first_reason", candidate.FirstReason),
            ("$score", candidate.Score), ("$reason", candidate.Reason), ("$bursts", candidate.ChatBursts),
            ("$donations", candidate.Donations), ("$model", settings.Model), ("$requests", settings.RequestsVersion),
            ("$min_length", settings.MinLength), ("$max_length", settings.MaxLength), ("$design", settings.Design), ("$caption", candidate.Caption),
            ("$video", database.Folder.Relative(database.Folder.Clip(clip))),
            ("$sheet", database.Folder.Relative(database.Folder.Sheet(recording, clip))));
        Steps.Add(transaction, recording, clip.ToString(), StepName.Layout, StepName.Render);

        entry = entry with { Event = JournalEvent.ClipCreated, ClipId = clip.ToString() };
        Journal.Write(transaction, database.Clock, entry);
        if (candidate.ErasedCaption is { } erased)
            Journal.Write(transaction, database.Clock, entry with
            {
                Event = JournalEvent.CaptionErased,
                Reason = "в подписи брань",
                Details = JsonSerializer.Serialize(new { caption = erased }, Journal.Json),
            });
    }
}
