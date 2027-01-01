using System.Media;

namespace ClipForge.App;

/// <summary>NOTE-4: the only sound of the program.</summary>
internal static class Sound
{
    private static readonly SoundPlayer Player = new(typeof(Sound).Assembly.GetManifestResourceStream("notify.wav")!);

    /// <summary>The tests give their own.</summary>
    internal static Action Device { get; set; } = Player.PlaySync;

    /// <summary>Not on the thread that asks. Without a device there is just no sound. PlaySync: it keeps the sound in its place in memory while Windows reads it.</summary>
    public static void Play() => Task.Run(Device);
}
