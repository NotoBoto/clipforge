using System.Buffers.Binary;
using System.ComponentModel;
using System.Globalization;
using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Logs;
using ClipForge.Engine.Montage;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Pipeline.Work;
using ClipForge.Engine.Processes;

namespace ClipForge.Engine.Cameras;

/// <summary>What the screen of the camera opens with.</summary>
/// <param name="Recording">Null: there is no video to take the frames of.</param>
/// <param name="Draft">CAM-12: null: nothing is begun.</param>
/// <param name="VideoGone">There was a video and it is deleted.</param>
/// <param name="New">CHN-4: what a new marking begins with; null: there is no recording.</param>
public sealed record CameraStart(string ChannelId, string? Recording, DateTimeOffset? Date, double Length, CameraDraft? Draft, bool VideoGone, CameraDraft? New = null);

/// <summary>What the screen of the camera needs from the disk and the base. One for the whole session: saving and reading take turns through it.</summary>
public sealed class CameraDesk(DataFolder folder, Helpers helpers, TimeProvider clock, TechLog? log)
{
    private const double Sigma = 30; // BAN-3, of a frame 1920 points wide
    private readonly SemaphoreSlim kinds = new(1);

    internal HangLimit Hang { get; init; } = new(TimeSpan.FromSeconds(30)); // chosen: a frame takes a second

    /// <summary>The camera is saved: the recordings that waited for it are in the queue.</summary>
    public Action OnSaved { get; init; } = () => { };

    public TimeProvider Clock => clock;

    /// <summary>A draft is saved or read: a screen opened again waits for what the former one is still saving (UI-12).</summary>
    public SemaphoreSlim One { get; } = new(1);

    /// <summary>At the start: a killed program leaves its frames.</summary>
    public void Clean()
    {
        if (Directory.Exists(folder.Frames))
            foreach (var file in Directory.EnumerateFiles(folder.Frames))
                Worker.Delete(file, log);
    }

    /// <summary>CAM-12, CHN-4: the recording of the draft, otherwise the newest one with its video on the disk.</summary>
    /// <param name="channel">Our id.</param>
    /// <param name="onlyBanners">CHN-4: "Отметить баннеры"; a draft that is begun goes on as it was.</param>
    /// <returns>Null: the base cannot be read; why is in the technical log.</returns>
    public CameraStart? Read(string channel, bool onlyBanners = false)
    {
        try
        {
            using var database = Database.OpenToRead(folder, clock) ?? throw new RefusedException("базы нет");
            var row = WatchedChannel.Read(database.Connection).Single(c => c.Id == channel);
            var draft = row.Draft is null ? null : CameraDraft.Parse(row.Draft);
            var all = database.Connection.Query(
                "SELECT id, coalesce(stream_started_at, added_at) AS at, length_s, video_deleted_at IS NOT NULL FROM recordings WHERE channel_id = $id ORDER BY at DESC",
                r => (Id: r.GetString(0), At: r.GetDateTimeOffset(1), Length: r.IsDBNull(2) ? 0 : r.GetDouble(2), Deleted: r.GetBoolean(3)), ("$id", row.Id));
            var one = all.FirstOrDefault(r => (draft is null || r.Id == draft.Recording) && !r.Deleted && r.Length > 0 && File.Exists(folder.Video(r.Id)));
            return new(row.Id, one.Id, one.Id is null ? null : one.At, one.Length, draft, draft is not null || all.Exists(r => r.Deleted),
                one.Id is null ? null : CameraDraft.Of(Channel.Read(database.Connection, row.Id), row.Scenes, one.Id, one.Length, onlyBanners));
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
    public bool Save(string channelId, CameraDraft? draft) => Write("the draft of the camera",
        database => database.Write(transaction => WatchedChannel.Change(transaction, clock, channelId, c => c with { Draft = draft?.ToJson() })));

    /// <summary>WIN-6: "Сохранить". The draft becomes the marking.</summary>
    /// <returns>False: nothing has changed; why is in the technical log.</returns>
    public bool Finish(string channelId, CameraDraft draft)
    {
        if (!Write("the marking of the camera", database => Channel.Mark(database, channelId, draft)))
            return false;
        OnSaved();
        return true;
    }

    /// <summary>CAM-13: a frame of the video on the disk; on the processor, outside the queue, during a pause too.</summary>
    /// <returns>Null: ffmpeg could not, or the recording is being cancelled or deleted (WIN-3, WIN-4).</returns>
    public Task<Picture?> TakeAsync(string recording, double at, CancellationToken cancel) => WorkAsync(recording, async (file, stop) =>
        await RunAsync(stop, [.. Frame(recording, at), "-vf", $"scale={Picture.Width}:{Picture.Height}", "-pix_fmt", "bgr24", "-f", "rawvideo", file]) ? await ReadAsync(file, stop) : null, cancel);

    /// <summary>CHN-4: the kind of the scene of one frame, in the words of the banners of the profile. One at a time: the answer takes seconds of the processor.</summary>
    /// <returns>Null: not known.</returns>
    public async Task<string?> KindAsync(string recording, double at, Camera camera, CancellationToken cancel)
    {
        await kinds.WaitAsync(CancellationToken.None);
        try
        {
            return await WorkAsync(recording, async (file, stop) =>
            {
                // As large as the video is, unlike the picture on the screen: a smaller one has other borders.
                if (!await RunAsync(stop, [.. Frame(recording, at), "-c:v", "png", "-f", "image2", "-update", "1", file]))
                    return null;
                var head = new byte[24];
                using (var png = File.OpenRead(file))
                    await png.ReadExactlyAsync(head, stop);
                return await new FrameKind(folder, log).AskAsync(file, BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(16)), BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(20)), camera, stop);
            }, cancel);
        }
        finally
        {
            kinds.Release();
        }
    }

    /// <summary>CAM-14: on which of these pictures the window marked here is known to the layout. In turn with <see cref="KindAsync"/>.</summary>
    /// <returns>Null: not known.</returns>
    public async Task<IReadOnlyList<bool>?> SeenAsync(string recording, IReadOnlyList<Picture> pictures, Rect mark, CancellationToken cancel)
    {
        await kinds.WaitAsync(CancellationToken.None);
        try
        {
            return await WorkAsync(recording, async (file, stop) =>
            {
                await using (var all = File.Create(file))
                    foreach (var picture in pictures)
                        await all.WriteAsync(picture.Bytes, stop);
                return await new FrameKind(folder, log).SeenAsync(file, pictures.Count, mark, stop);
            }, cancel);
        }
        finally
        {
            kinds.Release();
        }
    }

    /// <summary>CAM-9: the same frame with these places blurred as in the clip (BAN-3).</summary>
    /// <returns>Null: ffmpeg could not.</returns>
    public Task<Picture?> BlurAsync(string recording, Picture picture, IEnumerable<Rect> places, CancellationToken cancel) => WorkAsync(recording, async (file, stop) =>
    {
        var clean = file + ".in";
        try
        {
            await File.WriteAllBytesAsync(clean, picture.Bytes, stop);
            return await RunAsync(stop, ["-f", "rawvideo", "-pixel_format", "bgr24", "-video_size", $"{Picture.Width}x{Picture.Height}", "-i", clean,
                "-filter_complex", $"[0:v]null{FfmpegClipRenderer.Blurs([.. places.Select(p => (Even(p), Sigma, "1"))])}", "-pix_fmt", "bgr24", "-f", "rawvideo", file]) ? await ReadAsync(file, stop) : null;
        }
        finally
        {
            Worker.Delete(clean, log);
        }
    }, cancel);

    /// <summary>BAN-2: an odd edge goes outwards.</summary>
    private static Crop Even(Rect p)
    {
        var (left, top) = (p.X / 2 * 2, p.Y / 2 * 2);
        return new(left, top, (p.X + p.Width + 1) / 2 * 2 - left, (p.Y + p.Height + 1) / 2 * 2 - top);
    }

    private IEnumerable<string> Frame(string recording, double at) =>
        ["-ss", at.ToString("0.###", CultureInfo.InvariantCulture), "-i", folder.Video(recording), "-map", "0:v:0", "-frames:v", "1"];

    private static async Task<Picture?> ReadAsync(string file, CancellationToken stop) =>
        await File.ReadAllBytesAsync(file, stop) is { Length: Picture.Stride * Picture.Height } bytes ? new(bytes) : null;

    private async Task<bool> RunAsync(CancellationToken stop, IEnumerable<string> arguments) =>
        (await RunningProgram.RunAsync(new(folder.Setting("ffmpeg"), ["-v", "error", "-nostdin", "-y", .. arguments]) { Hang = Hang, HalfOfCores = true }, log, stop)).Succeeded;

    /// <summary>WIN-3, WIN-4: work about a recording; its file is there only meanwhile.</summary>
    private async Task<T?> WorkAsync<T>(string recording, Func<string, CancellationToken, Task<T?>> work, CancellationToken cancel) where T : class
    {
        using var turn = helpers.Begin(recording, cancel);
        if (turn is null)
            return null;
        var file = Path.Combine(folder.Frames, Guid.NewGuid().ToString());
        try
        {
            Directory.CreateDirectory(folder.Frames);
            return await work(file, turn.Stop);
        }
        catch (Exception e) when (e is Win32Exception or IOException or UnauthorizedAccessException or RefusedException or OperationCanceledException)
        {
            if (e is not OperationCanceledException)
                log?.Write("a frame for the camera", e);
            return null;
        }
        finally
        {
            Worker.Delete(file, log);
        }
    }

    private bool Write(string what, Action<Database> change)
    {
        try
        {
            using var database = Database.Open(folder, clock);
            change(database);
            return true;
        }
        catch (Exception e)
        {
            log?.Write(what, e);
            return false;
        }
    }
}
