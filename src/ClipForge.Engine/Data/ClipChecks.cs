using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Data;

/// <summary>CHK-3. Every part but the music has to answer. The names here and below are stored in the base: a used one is never renamed.</summary>
public enum CheckPart { File, Subtitles, Speech, Donations, Frames, Music }

/// <summary>In the order of weight: a refusal, a doubt, a note, which changes nothing in the result.</summary>
public enum FindingKind { Refusal, Doubt, Note }

public enum FindingCategory
{
    // TECH-1…TECH-5
    FileMissing, FileBroken, BlackFrame, FrozenPicture, NoSound, TooQuiet, SubtitlesTooWide, SubtitlesOutOfSync, WordCutAtStart, WordCutAtEnd,

    // SAFE-3: the first three depend on the setting QSET-1 (the lists `mat`, `slur` and `rude`)
    Swearing, Slur, Rudeness, Hate, PersonalData, Threat, SelfHarm, Drugs, Betting, Sexual, Extremism, OtherTopic, Nudity,

    /// <summary>This build does not have the part. One doubt for all such parts, see <see cref="Finding.Also"/>.</summary>
    NotChecked,

    /// <summary>CHK-5: the answer of the model about the speech or about a frame could not be read.</summary>
    Unreadable,

    // SAFE-6
    DonationNotRead, DonationsNotChecked,

    // MUS-1, MUS-2
    Music, MusicNotChecked,
}

/// <summary>QSET-1: what is refused of ordinary swearing. Nothing; `mat` and `slur`; `rude` too.</summary>
public enum Swearing { Allowed, NoSwearing, NoRudeness }

/// <summary>One thing a part of the check has found; its words are in ClipWords.</summary>
/// <param name="From">Seconds from the beginning of the clip.</param>
/// <param name="Phrase">What was said or written in the stream: for the screen, the base and the journal of decisions, never for the log (LOG-2).</param>
public sealed record Finding(CheckPart Part, FindingCategory Category, FindingKind Kind, double? From = null, double? To = null, string? Phrase = null)
{
    /// <summary>NotChecked: the other parts this build does not have.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<CheckPart>? Also { get; init; }

    /// <summary>Of safety, not of the file: shown first (CHK-2).</summary>
    [JsonIgnore]
    public bool IsDangerous => Category != FindingCategory.NotChecked && Part is CheckPart.Speech or CheckPart.Donations or CheckPart.Frames;
}

/// <summary>What one part says about one file. It keeps everything it found, allowed swearing too.</summary>
/// <param name="Version">Its rules, request, model and dictionaries: an answer of another version is asked again (CHK-5).</param>
/// <param name="Error">CHK-6: it did not work out, so this is not an answer yet; what was found is kept.</param>
public sealed record PartAnswer(CheckPart Part, string? Sha256, string Version, IReadOnlyList<Finding> Findings, string? Error = null)
{
    /// <summary>CHK-5: about this very file and by the present version.</summary>
    public bool IsGood(string? sha256, string? version) => Error is null && Sha256 == sha256 && Version == version;
}

/// <summary>The result of the check (CHK-3).</summary>
/// <param name="State">Refused, Doubt or Waiting.</param>
/// <param name="Reasons">Refusals and doubts, the dangerous first.</param>
/// <param name="Swearing">The setting it was made with.</param>
public sealed record Verdict(ClipState State, IReadOnlyList<Finding> Reasons, IReadOnlyList<Finding> Notes, Swearing Swearing)
{
    private static readonly CheckPart[] Required = [CheckPart.File, CheckPart.Subtitles, CheckPart.Speech, CheckPart.Donations, CheckPart.Frames];

    /// <summary>INB-4: there is nothing to accept.</summary>
    [JsonIgnore]
    public bool HasNoFile => Reasons.Any(IsNoFile);

    /// <summary>Null: not every required part has a good answer yet, the clip stays in Checking.</summary>
    /// <param name="sha256">Of the file the clip has now.</param>
    /// <param name="versions">The present version of every part.</param>
    public static Verdict? Of(IEnumerable<PartAnswer> answers, string? sha256, IReadOnlyDictionary<CheckPart, string> versions, Swearing swearing)
    {
        var good = answers.Where(a => a.IsGood(sha256, versions.GetValueOrDefault(a.Part))).ToDictionary(a => a.Part);
        if (good.TryGetValue(CheckPart.File, out var file) && file.Findings.Any(IsNoFile))
            return new(ClipState.Refused, [.. file.Findings.Where(IsNoFile)], [], swearing);
        if (sha256 is null || !Required.All(good.ContainsKey)) // without a file there is no other result
            return null;

        var found = good.Values.SelectMany(a => a.Findings).Where(f => !IsAllowed(f.Category, swearing)).ToList();
        if (found.FindAll(f => f.Category == FindingCategory.NotChecked) is [var first, ..] missing)
        {
            found.RemoveAll(missing.Contains);
            found.Add(first with { Also = [.. missing.Skip(1).Select(f => f.Part)] });
        }

        if (!good.ContainsKey(CheckPart.Music)) // MUS-2
            found.Add(new(CheckPart.Music, FindingCategory.MusicNotChecked, FindingKind.Note));
        return new(
            found.Exists(f => f.Kind == FindingKind.Refusal) ? ClipState.Refused
                : found.Exists(f => f.Kind == FindingKind.Doubt) ? ClipState.Doubt
                : ClipState.Waiting,
            [.. found.Where(f => f.Kind != FindingKind.Note).OrderByDescending(f => f.IsDangerous).ThenBy(f => f.Kind).ThenBy(f => f.From)],
            [.. found.Where(f => f.Kind == FindingKind.Note)], swearing);
    }

    private static bool IsNoFile(Finding finding) => finding.Category is FindingCategory.FileMissing or FindingCategory.FileBroken;

    private static bool IsAllowed(FindingCategory category, Swearing swearing) => category switch
    {
        FindingCategory.Swearing or FindingCategory.Slur => swearing == Swearing.Allowed,
        FindingCategory.Rudeness => swearing != Swearing.NoRudeness,
        _ => false,
    };
}

/// <summary>The answers of the parts in the base.</summary>
public static class ClipChecks
{
    internal static readonly JsonSerializerOptions Json = new(Journal.Json) { Converters = { new JsonStringEnumConverter() } };

    /// <summary>CHK-5: false and nothing is written when the clip is not in Checking any more or has another file.</summary>
    public static bool Save(SqliteTransaction transaction, Guid clip, PartAnswer answer) => transaction.Connection!.Execute(
        """
        INSERT INTO checks (clip_id, part, sha256, version, findings, error)
        SELECT id, $part, $sha, $version, $findings, $error FROM clips
        WHERE id = $clip AND state = 'Checking' AND sha256 IS $sha AND file_deleted_at IS NULL
        ON CONFLICT (clip_id, part) DO UPDATE SET sha256 = excluded.sha256, version = excluded.version, findings = excluded.findings, error = excluded.error
        """,
        ("$clip", clip.ToString()), ("$part", answer.Part.ToString()), ("$sha", answer.Sha256), ("$version", answer.Version),
        ("$findings", JsonSerializer.Serialize(answer.Findings, Json)), ("$error", answer.Error)) > 0;

    /// <summary>CHK-6: the part begins with this clip. A process that dies on it leaves the mark, and next time the clip is the last.</summary>
    internal static void Begin(SqliteTransaction transaction, Guid clip, CheckPart part, string? sha256, string version) =>
        Save(transaction, clip, new(part, sha256, version, [], Begun));

    /// <summary>In the column of the error: the part has begun with the clip and has not answered. Only the order of the clips needs it.</summary>
    private const string Begun = "";

    /// <summary>CHK-5: the clips the part has to look at: no good answer and no error. Those a process died on are the last.</summary>
    internal static List<Guid> Lacking(SqliteConnection connection, string recording, CheckPart part, string version) =>
        [.. InChecking(connection, recording).Where(c => Lacks(connection, c, part, version))
            .OrderBy(c => connection.Scalar<long?>($"SELECT rowid FROM checks WHERE clip_id = $clip AND part = $part AND error = '{Begun}'", ("$clip", c.ToString()), ("$part", part.ToString())) ?? 0)];

    /// <summary>A process died while the part was at a clip.</summary>
    internal static bool HasBegun(SqliteConnection connection, string recording, CheckPart part) => connection.Scalar<long>(
        $"SELECT EXISTS (SELECT 1 FROM checks JOIN clips ON clips.id = clip_id WHERE recording_id = $id AND {AreInChecking} AND part = $part AND error = '{Begun}')",
        ("$id", recording), ("$part", part.ToString())) != 0;

    /// <summary>CHK-6: the last attempt ended at this clip.</summary>
    internal static bool HasBegun(SqliteConnection connection, Guid clip, CheckPart part) => connection.Scalar<long>(
        $"SELECT count(*) FROM checks WHERE clip_id = $clip AND part = $part AND error = '{Begun}'", ("$clip", clip.ToString()), ("$part", part.ToString())) != 0;

    internal static bool Lacks(SqliteConnection connection, Guid clip, CheckPart part, string version)
    {
        var sha256 = connection.Scalar<string>("SELECT sha256 FROM clips WHERE id = $id", ("$id", clip.ToString()));
        return Read(connection, clip).Find(a => a.Part == part) is not { } answer || (answer.Error is null && !answer.IsGood(sha256, version));
    }

    internal static List<Guid> InChecking(SqliteConnection connection, string recording) => connection.Query(
        $"SELECT id FROM clips WHERE recording_id = $id AND {AreInChecking} ORDER BY rowid", r => r.GetGuid(0), ("$id", recording));

    /// <summary>A clip the check waits for; for SQL over the clips.</summary>
    internal const string AreInChecking = "clips.state = 'Checking' AND file_deleted_at IS NULL AND edit IS NULL";

    public static List<PartAnswer> Read(SqliteConnection connection, Guid clip) => connection.Query(
        $"SELECT part, sha256, version, findings, error FROM checks WHERE clip_id = $clip AND error IS NOT '{Begun}' ORDER BY rowid",
        r => new PartAnswer(Enum.Parse<CheckPart>(r.GetString(0)), r.Text(1), r.GetString(2),
            JsonSerializer.Deserialize<List<Finding>>(r.GetString(3), Json)!, r.Text(4)), ("$clip", clip.ToString()));
}
