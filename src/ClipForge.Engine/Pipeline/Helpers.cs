namespace ClipForge.Engine.Pipeline;

/// <summary>
/// WIN-3: what works for a recording right now: the step of the loop, and from tasks 3.13a and 3.13 on also the look at the kind of
/// a frame (CHN-4) and ffmpeg for the frames (CAM-13). Everything of the kind takes a turn here first and gives it back when its
/// programs are gone.
/// </summary>
/// <param name="limit">How long a turn may take to end after it was asked to.</param>
public sealed class Helpers(TimeSpan limit)
{
    private readonly TimeSpan limit = limit;
    private readonly Lock gate = new();
    private readonly HashSet<Turn> turns = [];
    private readonly HashSet<string> held = [];

    /// <summary>Null: the recording is being cancelled or its video deleted, nothing begins for it.</summary>
    /// <param name="cancel">The exit; <see cref="Turn.Stop"/> is for the work itself.</param>
    public Turn? Begin(string recording, CancellationToken cancel, bool isStep = false)
    {
        lock (gate)
        {
            if (held.Contains(recording))
                return null;
            var turn = new Turn(this, recording, isStep, cancel);
            turns.Add(turn);
            return turn;
        }
    }

    public bool IsHeld(string recording)
    {
        lock (gate)
            return held.Contains(recording);
    }

    /// <summary>WIN-2: the step of the loop; the frames are made during a pause too (CAM-13).</summary>
    public Task<bool> StopStepAsync() => StopAsync(t => t.IsStep);

    /// <summary>Does the work while nothing works for these recordings; the others go on.</summary>
    /// <returns>False: a program did not close, and the work was not done.</returns>
    public async Task<bool> WithoutAsync(IReadOnlyCollection<string> recordings, Action work)
    {
        lock (gate)
            held.UnionWith(recordings);
        try
        {
            if (!await StopAsync(t => recordings.Contains(t.Recording)))
                return false;
            work();
            return true;
        }
        finally
        {
            lock (gate)
                held.ExceptWith(recordings);
        }
    }

    private async Task<bool> StopAsync(Func<Turn, bool> which)
    {
        Task all;
        lock (gate)
            all = Task.WhenAll([.. turns.Where(which).Select(t => t.CloseAsync())]);
        try
        {
            await all;
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    public sealed class Turn : IDisposable
    {
        private readonly Helpers all;
        private readonly CancellationTokenSource stop;
        private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task? closing;

        internal Turn(Helpers all, string recording, bool isStep, CancellationToken cancel) =>
            (this.all, Recording, IsStep, stop) = (all, recording, isStep, CancellationTokenSource.CreateLinkedTokenSource(cancel));

        public string Recording { get; }
        public bool IsStep { get; }
        public CancellationToken Stop => stop.Token;

        /// <summary>Asked again, it still counts from the first time: what was late once is not taken for closed.</summary>
        internal Task CloseAsync()
        {
            if (closing is null)
            {
                _ = stop.CancelAsync(); // on another thread: here the gate is held
                closing = ended.Task.WaitAsync(all.limit);
            }

            return closing;
        }

        public void Dispose()
        {
            lock (all.gate)
            {
                all.turns.Remove(this);
                if (!stop.IsCancellationRequested) // otherwise those it tells may still be running
                    stop.Dispose();
            }

            ended.TrySetResult();
        }
    }
}
