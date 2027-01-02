using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Data;

public enum Actor { Program, User }

/// <summary>DB-6. The names are stored in the base: a used one is never renamed.</summary>
public enum JournalEvent
{
    ClipCreated,
    CandidateDropped,
    FinishedWithoutClips,
    CaptionErased,
    VideoDeleted,
    ClipDeleted,
    RecordingCancelled,
    RecordingRequeued,
    ProfileChanged,
    CameraChanged,
    Restored,
    ChannelAdded,
    ChannelUnwatched,
    ChannelWatched,
    RecordingAdded,
    MaxLengthChanged,
    CandidatesCut,
    ClipRendered,
    ClipCheckAsked,
    ClipChecked,
    ClipAccepted,
    ClipDeclined,
    ClipDecisionUndone,
    ClipReturned,
    ClipCheckedAnew,
    ReleaseAsked,
    ReleaseWithdrawn,
    ReleaseChanged,
    PublishingChanged,
    PublishingAllowed,
    ChannelDeleted,
    RecordingDeleted,
}

/// <summary>Scores, Settings and Details are JSON.</summary>
public sealed record JournalEntry(Actor Actor, JournalEvent Event, string Reason)
{
    public string? ChannelId { get; init; }
    public string? RecordingId { get; init; }
    public long? CandidateId { get; init; }
    public string? ClipId { get; init; }
    public string? Scores { get; init; }
    public string? Settings { get; init; }
    public string? Details { get; init; }
}

/// <summary>The journal of decisions (rule 8 of docs/INVARIANTS.md).</summary>
public static class Journal
{
    /// <summary>JSON inside the base: Russian text stays readable.</summary>
    internal static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Takes a transaction, not a connection: a decision and its row are saved together.</summary>
    public static void Write(SqliteTransaction transaction, TimeProvider clock, JournalEntry entry) =>
        transaction.Connection!.Execute(
            """
            INSERT INTO journal (at, actor, event, channel_id, recording_id, candidate_id, clip_id, reason, scores, settings, details)
            VALUES ($at, $actor, $event, $channel, $recording, $candidate, $clip, $reason, $scores, $settings, $details)
            """,
            ("$at", Database.Stamp(clock)), ("$actor", entry.Actor.ToString()), ("$event", entry.Event.ToString()),
            ("$channel", entry.ChannelId), ("$recording", entry.RecordingId), ("$candidate", entry.CandidateId),
            ("$clip", entry.ClipId), ("$reason", entry.Reason), ("$scores", entry.Scores),
            ("$settings", entry.Settings), ("$details", entry.Details));
}
