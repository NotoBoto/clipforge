using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace PlayerProbe;

/// <summary>SpeedRatio: does the picture keep up, is there sound, does the voice keep its pitch.</summary>
internal static partial class Program
{
    private const int Rate = 48000;
    private static Recorder? _recorder;

    private static async Task SpeedAsync(string folder)
    {
        var moving = Path.Combine(folder, "moving.mp4");
        var clips = Directory.GetFiles(folder, "c?.mp4").Order().ToList();
        var window = new Window { Width = 270, Height = 480, Left = 0, Top = 0, WindowStyle = WindowStyle.None, ShowActivated = false, ShowInTaskbar = false };
        window.SourceInitialized += (_, _) => SetWindowPos(new WindowInteropHelper(window).Handle, 1, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
        var stage = new Grid();
        window.Content = stage;
        var player = New(stage, 0.01);
        window.Show();

        // does the volume obey: the recording is taken after it
        Console.WriteLine($"     the PC before playing: {await PcAsync():0.00000}");
        await PlayAsync(player, moving);
        await VolumeAsync("set before opening");
        foreach (var volume in new[] { 0.02, 0, 0.01 })
        {
            player.Volume = volume;
            await VolumeAsync("set while it plays");
        }
        await PlayAsync(player, moving);
        await VolumeAsync("the next clip");
        await PlayAsync(player, clips[0]);
        await VolumeAsync("a ready clip");
        await PlayAsync(player, moving);
        player.SpeedRatio = 1.25;
        await Task.Delay(1500);
        player.SpeedRatio = 1;
        await VolumeAsync("x1 after another speed");
        foreach (var volume in new[] { 0.02, 0, 0.01 })
        {
            player.Volume = volume;
            await VolumeAsync("set while it plays, x1 after another speed");
        }

        async Task VolumeAsync(string how)
        {
            await Task.Delay(1500);
            var (_, sound) = await RecordAsync(player, 1);
            Console.WriteLine($"     volume {player.Volume}, {how}: loudness {Loudness(sound):0.000000}, {sound.Length / (double)Rate:0.0} s recorded, before the volume {await LoudestAsync(0.3):0.0000}, the whole PC {await PcAsync():0.00000}");
        }

        static async Task<double> PcAsync()
        {
            double most = 0;
            for (var n = 0; n < 25; n++)
            {
                most = Math.Max(most, DevicePeak());
                await Task.Delay(20);
            }
            return most;
        }

        double[] speeds = [1, 1.25, 1.5, 1.75, 2, 2.5, 3];
        foreach (var speed in speeds)
        {
            await PlayAsync(player, moving);
            player.SpeedRatio = speed;
            await Task.Delay(2500); // the change itself is judged apart, below
            await CheckAsync(player, speed, $"tone, x{speed}", true);
        }
        foreach (var speed in speeds)
        {
            await PlayAsync(player, clips[0]);
            player.SpeedRatio = speed;
            await Task.Delay(2500); // the change itself is judged apart, below
            await CheckAsync(player, speed, $"ready clip, x{speed}", false);
        }

        // on the move: the change itself is inside the recording
        await PlayAsync(player, moving);
        player.SpeedRatio = 1;
        await Task.Delay(500);
        foreach (var (how, change) in new (string, Action<double>)[]
        {
            ("on the move", speed => player.SpeedRatio = speed),
            ("on the move, with a jump to the same place", speed => { player.SpeedRatio = speed; player.Position = player.Position; }),
            ("between Pause and Play", speed => { player.Pause(); player.SpeedRatio = speed; player.Play(); }),
        })
        {
            foreach (var speed in new[] { 2, 1.25, 3, 1 })
            {
                player.Position = TimeSpan.FromSeconds(1);
                await Task.Delay(2500); // the sound of the jump itself settles
                var (shown, sound) = await RecordAsync(player, 3.5, () => change(speed));
                Say(shown.Stood <= 0.15 && Heard(sound, 3.5) && Gap(sound) <= 0.15,
                    $"change to x{speed} {how}: picture stood {shown.Stood:0.00} s, sound was gone {Gap(sound):0.00} s ({sound.Length / (double)Rate:0.0} s recorded)");
            }
        }

        // the speed is set once and the next clip is opened in the same element
        player.SpeedRatio = 2;
        await PlayAsync(player, moving);
        await Task.Delay(500);
        Console.WriteLine($"     SpeedRatio after opening: {player.SpeedRatio}");
        await CheckAsync(player, 2, "next clip, nothing set again", true);
        player.Position = TimeSpan.Zero;
        player.Play();
        await Task.Delay(500);
        await CheckAsync(player, 2, "once more after a jump to the start", true);
        var ended = false;
        player.MediaEnded += (_, _) => ended = true;
        player.Position = TimeSpan.FromSeconds(18);
        await UntilAsync(() => ended, 5);
        player.Position = TimeSpan.Zero;
        player.Play();
        await Task.Delay(500);
        await CheckAsync(player, 2, "once more after the end", true);

        // prepared beforehand in the second element, the speed set while it stands
        var spare = New(stage, 0.01);
        spare.Source = new Uri(moving);
        spare.Pause();
        await UntilAsync(() => Seen(Look(spare)), 5);
        spare.SpeedRatio = 2;
        await Task.Delay(300);
        var stands = spare.Position;
        Close(player);
        spare.Play();
        await Task.Delay(500);
        await CheckAsync(spare, 2, $"prepared clip (stood at {stands.TotalSeconds:0.00} s)", true);
        Close(spare);
        Console.WriteLine(_failed == 0 ? "ALL WITHIN THE BAR" : $"NOT WITHIN THE BAR: {_failed}");
    }

    private static async Task CheckAsync(MediaElement player, double speed, string name, bool tone)
    {
        var (shown, sound) = await RecordAsync(player, 2);
        var pitch = tone ? Pitch(sound) : 440;
        // a real clip has pauses in the speech and may have a still picture: only its speed and the presence of sound are judged
        Say(Math.Abs(shown.Speed / speed - 1) <= 0.1 && Heard(sound, 2) && (!tone || (shown.Stood <= 0.15 && Gap(sound) <= 0.15 && Math.Abs(pitch - 440) <= 10)),
            $"{name}: goes at x{shown.Speed:0.00}, picture stood {shown.Stood:0.00} s at most ({shown.Pictures} pictures seen in 2 s), loudness {Loudness(sound):0.000000}, "
            + $"sound gone {Gap(sound):0.00} s{(tone ? $", tone {pitch:0} Hz" : "")}");
    }

    /// <summary>Watches the picture and records the sound of this program for some seconds.</summary>
    private static async Task<((double Speed, double Stood, int Pictures) Shown, float[] Sound)> RecordAsync(MediaElement player, double seconds, Action? inside = null)
    {
        var recorder = _recorder ??= await Recorder.StartAsync(); // Windows does not open a second one in the same process
        await Task.Delay(100);
        recorder.Take();
        var sound = new List<float>();
        double from = Watch.Elapsed.TotalSeconds, changed = from, stood = 0;
        var at = player.Position;
        var last = Look(player);
        var pictures = 0;
        while (Watch.Elapsed.TotalSeconds - from < seconds)
        {
            if (inside is not null && Watch.Elapsed.TotalSeconds - from > 0.5)
            {
                inside();
                inside = null;
            }
            await Task.Delay(5);
            var picture = Look(player);
            stood = Math.Max(stood, Watch.Elapsed.TotalSeconds - changed);
            if (!Same(last, picture))
            {
                (last, changed) = (picture, Watch.Elapsed.TotalSeconds);
                pictures++;
            }
            sound.AddRange(recorder.Take());
        }
        return (((player.Position - at).TotalSeconds / (Watch.Elapsed.TotalSeconds - from), stood, pictures), [.. sound]);
    }

    /// <summary>An empty or a short recording has no gaps in it and proves nothing.</summary>
    private static bool Heard(float[] sound, double seconds) => sound.Length >= 0.9 * seconds * Rate && Loudness(sound) > 0;

    private static double Loudness(ReadOnlySpan<float> sound)
    {
        double sum = 0;
        foreach (var v in sound)
        {
            sum += v * v;
        }
        return sound.Length == 0 ? 0 : Math.Sqrt(sum / sound.Length);
    }

    /// <summary>The longest time, in steps of 10 ms, when the sound is ten times quieter than on the whole.</summary>
    private static double Gap(float[] sound)
    {
        var whole = Loudness(sound);
        int longest = 0, now = 0;
        for (var at = 0; at + Rate / 100 <= sound.Length; at += Rate / 100)
        {
            now = Loudness(sound.AsSpan(at, Rate / 100)) <= whole / 10 ? now + 1 : 0;
            longest = Math.Max(longest, now);
        }
        return longest / 100.0;
    }

    /// <summary>The strongest frequency from 100 to 2000 Hz in the last second.</summary>
    private static double Pitch(float[] sound)
    {
        var part = sound.Length > Rate ? sound[^Rate..] : sound;
        return Enumerable.Range(20, 381).Select(n => n * 5.0).MaxBy(hz =>
        {
            double re = 0, im = 0;
            for (var n = 0; n < part.Length; n++)
            {
                var (sin, cos) = Math.SinCos(2 * Math.PI * hz * n / Rate);
                re += part[n] * cos;
                im += part[n] * sin;
            }
            return re * re + im * im;
        });
    }

    /// <summary>The sound of this process alone (process loopback of Windows), one channel, 48 kHz.</summary>
    private sealed class Recorder
    {
        private readonly List<float> _heard = [];

        /// <summary>Everything about the recording goes on in the pool: these objects do not work in the thread of a window.</summary>
        public static async Task<Recorder> StartAsync()
        {
            var recorder = new Recorder();
            var started = new TaskCompletionSource();
            _ = Task.Run(async () =>
            {
                try
                {
                    var (client, capture) = await OpenAsync();
                    started.SetResult();
                    client.Start();
                    while (true)
                    {
                        recorder.Read(capture);
                        await Task.Delay(5);
                    }
                }
                catch (Exception error) when (started.TrySetException(error))
                {
                }
            });
            await started.Task;
            return recorder;
        }

        private static async Task<(IAudioClient Client, IAudioCaptureClient Capture)> OpenAsync()
        {
            var done = new Done();
            var what = Marshal.AllocHGlobal(12); // AUDIOCLIENT_ACTIVATION_PARAMS: loopback of a process and its children
            Marshal.WriteInt32(what, 0, 1);
            Marshal.WriteInt32(what, 4, Environment.ProcessId);
            Marshal.WriteInt32(what, 8, 0);
            var variant = new Blob { Kind = 65, Size = 12, Data = what };
            var id = typeof(IAudioClient).GUID;
            Marshal.ThrowExceptionForHR(ActivateAudioInterfaceAsync(@"VAD\Process_Loopback", ref id, ref variant, done, out _));
            var client = (IAudioClient)await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Marshal.FreeHGlobal(what);
            var format = new Format { Tag = 3, Channels = 1, Rate = Rate, Bytes = Rate * 4, Block = 4, Bits = 32 };
            Marshal.ThrowExceptionForHR(client.Initialize(0, 0x00020000 | unchecked((int)0x80000000), 2_000_000, 0, ref format, 0));
            var service = typeof(IAudioCaptureClient).GUID;
            Marshal.ThrowExceptionForHR(client.GetService(ref service, out var capture));
            return (client, (IAudioCaptureClient)capture);
        }

        public float[] Take()
        {
            lock (_heard)
            {
                float[] all = [.. _heard];
                _heard.Clear();
                return all;
            }
        }

        private void Read(IAudioCaptureClient capture)
        {
            while (capture.GetNextPacketSize(out var size) == 0 && size > 0)
            {
                Marshal.ThrowExceptionForHR(capture.GetBuffer(out var data, out var frames, out var flags, out _, out _));
                var part = new float[frames];
                if ((flags & 2) == 0) // not marked as silence
                {
                    Marshal.Copy(data, part, 0, frames);
                }
                lock (_heard)
                {
                    _heard.AddRange(part);
                }
                capture.ReleaseBuffer(frames);
            }
        }
    }

    [ComVisible(true)]
    private sealed class Done : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        private readonly TaskCompletionSource<object> _source = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<object> Task => _source.Task;

        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation)
        {
            operation.GetActivateResult(out var result, out var found);
            if (result < 0)
            {
                _source.SetException(Marshal.GetExceptionForHR(result)!);
            }
            else
            {
                _source.SetResult(found);
            }
        }
    }

    [DllImport("Mmdevapi.dll", CharSet = CharSet.Unicode)]
    private static extern int ActivateAudioInterfaceAsync(
        string device, ref Guid id, ref Blob parameters, IActivateAudioInterfaceCompletionHandler done, out IActivateAudioInterfaceAsyncOperation operation);

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob
    {
        public ushort Kind;
        public ushort A, B, C;
        public int Size;
        public nint Data;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct Format
    {
        public ushort Tag, Channels;
        public int Rate, Bytes;
        public ushort Block, Bits, Extra;
    }

    [ComImport, Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAgileObject;

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceCompletionHandler
    {
        void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation);
    }

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceAsyncOperation
    {
        void GetActivateResult(out int result, [MarshalAs(UnmanagedType.IUnknown)] out object found);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int mode, int flags, long buffer, long period, ref Format format, nint session);

        [PreserveSig] int GetBufferSize(out int frames);

        [PreserveSig] int GetStreamLatency(out long latency);

        [PreserveSig] int GetCurrentPadding(out int frames);

        [PreserveSig] int IsFormatSupported(int mode, nint format, out nint closest);

        [PreserveSig] int GetMixFormat(out nint format);

        [PreserveSig] int GetDevicePeriod(out long usual, out long least);

        [PreserveSig] int Start();

        [PreserveSig] int Stop();

        [PreserveSig] int Reset();

        [PreserveSig] int SetEventHandle(nint handle);

        [PreserveSig] int GetService(ref Guid id, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out nint data, out int frames, out int flags, out long position, out long time);

        [PreserveSig] int ReleaseBuffer(int frames);

        [PreserveSig] int GetNextPacketSize(out int frames);
    }
}
