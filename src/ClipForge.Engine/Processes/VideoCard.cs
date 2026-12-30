using ClipForge.Engine.Logs;
using System.ComponentModel;
using System.Globalization;

namespace ClipForge.Engine.Processes;

public sealed record CardReading(int UsedMiB, int TemperatureC)
{
    public override string ToString() => $"{UsedMiB} MiB, {TemperatureC} C";
}

public interface ICardMeter
{
    /// <summary>Null: the card did not answer.</summary>
    Task<CardReading?> ReadAsync(CancellationToken cancel);
}

public sealed class NvidiaSmi(string file = "nvidia-smi") : ICardMeter
{
    private static readonly HangLimit Limit = new(TimeSpan.FromSeconds(3));

    public async Task<CardReading?> ReadAsync(CancellationToken cancel)
    {
        string? first = null;
        try
        {
            var end = await RunningProgram.RunAsync(
                new ProgramStart(file, ["--query-gpu=memory.used,temperature.gpu", "--format=csv,noheader,nounits"])
                {
                    Hang = Limit,
                    OrdinaryPriority = true,
                    OnOutput = line => first ??= line,
                },
                log: null,
                cancel);
            cancel.ThrowIfCancellationRequested();
            return end.Succeeded ? Parse(first) : null;
        }
        catch (Win32Exception)
        {
            return null; // nvidia-smi is missing or cannot be started
        }
    }

    internal static CardReading? Parse(string? line) =>
        line?.Split(',') is [var used, var temperature]
        && int.TryParse(used, CultureInfo.InvariantCulture, out var mib)
        && int.TryParse(temperature, CultureInfo.InvariantCulture, out var c)
            ? new CardReading(mib, c)
            : null;
}

/// <summary>GPU-1…GPU-3: when a step of the video card may start and when it has to be closed.</summary>
public sealed class CardGuard(ICardMeter meter, TimeProvider? time = null)
{
    public const int DefaultStartMiB = 4000;
    public const int StartC = 78;
    public const int StopMiB = 11900;
    public const int StopC = 83;
    private const int NoAnswers = 3;

    private readonly TimeProvider time = time ?? TimeProvider.System;

    // The meter has its own limit; this one is for a meter that cannot even be closed (the driver hangs).
    internal TimeSpan AnswerLimit { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>GPU-1, GPU-3: one look before a step; the caller waits and asks again.</summary>
    public async Task<CardCheck> CheckStartAsync(int startMiB = DefaultStartMiB, CancellationToken cancel = default)
    {
        var now = await AskAsync(cancel);
        return new CardCheck(now is not null && now.UsedMiB <= startMiB && now.TemperatureC <= StartC, now, startMiB);
    }

    /// <summary>GPU-2, GPU-3: looks once a second; returns the reason once the program has to be closed.</summary>
    internal async Task<string> WatchAsync(TechLog? log, CancellationToken cancel)
    {
        var silent = 0;
        for (var n = 0; ; n++)
        {
            var now = await AskAsync(cancel);
            silent = now is null ? silent + 1 : 0;
            if (n % 10 == 0)
            {
                log?.Write($"video card: {now?.ToString() ?? "no answer"}");
            }

            if (silent == NoAnswers)
            {
                return "видеокарта не отвечает"; // for `status` (STEP-2)
            }

            if (now is not null && (now.UsedMiB >= StopMiB || now.TemperatureC >= StopC))
            {
                return $"занято {now.UsedMiB} МиБ, нужно меньше {StopMiB}; {now.TemperatureC} °C, нужно меньше {StopC}";
            }

            await Task.Delay(TimeSpan.FromSeconds(1), time, cancel);
        }
    }

    private async Task<CardReading?> AskAsync(CancellationToken cancel)
    {
        try
        {
            return await meter.ReadAsync(cancel).WaitAsync(AnswerLimit, time, cancel);
        }
        catch (TimeoutException)
        {
            return null;
        }
    }
}

/// <param name="Now">Null: the card did not answer.</param>
/// <param name="StartMiB">The step starts at this much memory in use or less.</param>
public sealed record CardCheck(bool MayStart, CardReading? Now, int StartMiB);
