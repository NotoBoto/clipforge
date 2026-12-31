using System.ComponentModel;
using System.Globalization;
using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Logs;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Pipeline.Work;
using ClipForge.Engine.Processes;

namespace ClipForge.Engine.Cameras;

/// <summary>What the screen of the camera opens with.</summary>
/// <param name="Recording">Null: there is no video to take the frames of.</param>
/// <param name="Draft">CAM-12: null: nothing is begun.</param>
/// <param name="VideoGone">There was a video and it is deleted.</param>
public sealed record CameraStart(string ChannelId, string? Recording, DateTimeOffset? Date, double Length, CameraDraft? Draft, bool VideoGone);

/// <summary>What the screen of the camera needs from the disk and the base.</summary>
public sealed class CameraDesk(DataFolder folder, Helpers helpers, TimeProvider clock, TechLog? log)
{
    internal HangLimit Hang { get; init; } = new(TimeSpan.FromSeconds(30)); // chosen: a frame takes a second

    public TimeProvider Clock => clock;

    /// <summary>A draft is saved or read: a screen opened again waits for what the former one is still saving (UI-12).</summary>
    public SemaphoreSlim One { get; } = new(1);

    /// <summary>CAM-12, CHN-4: the recording of the draft, otherwise the newest one with its video on the disk.</summary>
    /// <returns>Null: the base cannot be read; why is in the technical log.</returns>
    public CameraStart? Read(string channel)
    {
        try
        {
            using var database = Database.OpenToRead(folder, clock) ?? throw new RefusedException("базы нет");
            var row = WatchedChannel.Read(database.Connection).Single(c => c.Name == channel);
            var draft = row.Draft is null ? null : CameraDraft.Parse(row.Draft);
            var all = database.Connection.Query(
                "SELECT id, coalesce(stream_started_at, added_at) AS at, length_s, video_deleted_at IS NOT NULL FROM recordings WHERE channel_id = $id ORDER BY at DESC",
                r => (Id: r.GetString(0), At: r.GetDateTimeOffset(1), Length: r.IsDBNull(2) ? 0 : r.GetDouble(2), Deleted: r.GetBoolean(3)), ("$id", row.Id));
            var one = all.FirstOrDefault(r => (draft is null || r.Id == draft.Recording) && !r.Deleted && r.Length > 0 && File.Exists(folder.Video(r.Id)));
            return new(row.Id, one.Id, one.Id is null ? null : one.At, one.Length, draft, draft is not null || all.Exists(r => r.Deleted));
        }
        catch (Exception e)
        {
            log?.Write("the screen of the camera", e);
            return null;
        }
    }

    /// <summary>CAM-12. The profile stays as it is.</summary>
    /// <param name="draft">Null: the changes are given up.</param>
    /// <returns>False: not saved; why is in the technical log.</returns>
    public bool Save(string channelId, CameraDraft? draft)
    {
        try
        {
            using var database = Database.Open(folder, clock);
            database.Write(transaction => WatchedChannel.Change(transaction, clock, channelId, c => c with { Draft = draft?.ToJson() }));
            return true;
        }
        catch (Exception e)
        {
            log?.Write("the draft of the camera", e);
            return false;
        }
    }

    /// <summary>CAM-13: a frame of the video on the disk; on the processor, outside the queue, during a pause too.</summary>
    /// <returns>Null: ffmpeg could not, or the recording is being cancelled or deleted (WIN-3, WIN-4).</returns>
    public async Task<Picture?> TakeAsync(string recording, double at, CancellationToken cancel)
    {
        using var turn = helpers.Begin(recording, cancel);
        if (turn is null)
            return null;
        Directory.CreateDirectory(folder.Temp);
        var file = Path.Combine(folder.Temp, $"{Guid.NewGuid()}.bgr"); // a step that begins right now may delete it: hence the second try
        for (var tries = 0; tries < 2 && !turn.Stop.IsCancellationRequested; tries++)
            try
            {
                var end = await RunningProgram.RunAsync(new(folder.Setting("ffmpeg"),
                    ["-v", "error", "-nostdin", "-y", "-ss", at.ToString("0.###", CultureInfo.InvariantCulture), "-i", folder.Video(recording), "-map", "0:v:0", "-frames:v", "1",
                        "-vf", $"scale={Picture.Width}:{Picture.Height}", "-pix_fmt", "bgr24", "-f", "rawvideo", file])
                { Hang = Hang, HalfOfCores = true }, log, turn.Stop);
                if (end.Succeeded && await File.ReadAllBytesAsync(file, turn.Stop) is { Length: Picture.Stride * Picture.Height } bytes)
                    return new(bytes);
            }
            catch (Exception e) when (e is Win32Exception or IOException or UnauthorizedAccessException or RefusedException or OperationCanceledException)
            {
                if (e is not OperationCanceledException)
                    log?.Write("a frame for the camera", e);
            }
            finally
            {
                Worker.Delete(file, log);
            }

        return null;
    }
}
