using ClipForge.Engine.Data;
using ClipForge.Engine.Screens.State;

namespace ClipForge.Engine.Screens;

/// <summary>SET-2: a video on the disk.</summary>
/// <param name="IsLeft">REC-5: marked as deleted, but the file is still here.</param>
/// <param name="IsAsked">UI-9: its question is open.</param>
public sealed record DiskRow(OverviewRow Row, DeletionQuestion Deletion, bool IsLeft, bool IsAsked)
{
    public string Offer => IsLeft ? ScreenActions.Of(ScreenAction.DeleteAgain) : "Удалить видео";
}

/// <summary>What the user has opened in the block.</summary>
/// <param name="Asked">The recording whose video the question is about; one at a time.</param>
public sealed record DiskOpen(bool All = false, string? Asked = null);

/// <summary>SET-1, SET-2: the place on the disk, the limit of the recordings and what takes the place, the biggest on top.</summary>
/// <param name="Limit">GB.</param>
/// <param name="More">As in <see cref="Overview"/>.</param>
/// <param name="Others">The videos that count towards the limit, but are not in the list; empty: there are none.</param>
public sealed record DiskBlock(DiskWords? Room, int Limit, Same<DiskRow> Rows, string More, string Others)
{
    private const int Few = 5, Least = 50, Most = 100_000;

    /// <returns>Null: not known now.</returns>
    public static DiskBlock? From(ScreenState state, DiskOpen open)
    {
        if (state.Disk is not { } disk)
            return null;
        List<DiskRow> rows = [.. from item in state.Recordings.Items
                                 let question = DeletionQuestion.Of(state.Recordings, item)
                                 where question is not null
                                 orderby item.VideoBytes descending
                                 select new DiskRow(Overview.Row(state, item), question, item.VideoLeft, item.Row.Id == open.Asked)];
        return new(Overview.Room(disk), (int)(disk.Limit >> 30), new(rows.Take(open.All ? int.MaxValue : Few)), Overview.More(open.All, rows.Count - Few, "остальные"),
            Unlisted([.. state.Recordings.Items.Where(i => (i.VideoBytes ?? i.UnknownBytes) is not null && !rows.Exists(r => r.Row.Id == i.Row.Id))]));
    }

    /// <summary>FILE-4: how much they take and where they are; the program does not delete them.</summary>
    private static string Unlisted(List<RecordingItem> items) => items.Count == 0 ? ""
        : $"{Russian.Gb(items.Sum(i => i.VideoBytes ?? i.UnknownBytes ?? 0))} занимают видео, которых нет в списке: в базе не отмечено, что их скачала программа. Так бывает после возврата к копии базы. "
            + "Сама программа эти файлы не удаляет. Они лежат в папке данных: " + string.Join(", ", items.Take(Few).Select(i => $@"recordings\{i.Row.Id}\video.mp4")) + (items.Count > Few ? $" и ещё {items.Count - Few}." : ".");

    public static Saved Save(Database database, string text) => database.Write(transaction =>
    {
        var saved = Saved.Of(text, CommonSettings.Read(database.Connection).LimitGb, Least, Most);
        if (saved.Before is not null)
            CommonSettings.Change(transaction, database.Clock, s => s with { RecordingsLimitGb = saved.Value });
        return saved;
    });
}
