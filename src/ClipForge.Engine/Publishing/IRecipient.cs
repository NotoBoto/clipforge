namespace ClipForge.Engine.Publishing;

/// <summary>Where a clip goes (docs/CONCEPT.md, section 9). Everything but <see cref="SendAsync"/> can be repeated.</summary>
internal interface IRecipient
{
    /// <summary>All that can be done before the sending; nobody sees anything yet.</summary>
    Task<Prepared> PrepareAsync(Stream video, string account, string text, CancellationToken cancel);

    /// <summary>The only call that publishes. Called once for a release.</summary>
    Task<Outcome> SendAsync(Guid release, Prepared prepared);

    Task<Outcome> LookAsync(string post, CancellationToken cancel);

    /// <summary>Asks not to send what still waits. What has begun may go out all the same.</summary>
    /// <returns>False: the service refused to.</returns>
    Task<bool> CancelAsync(string post, CancellationToken cancel);
}

/// <param name="Body">What will be sent, as it was checked.</param>
/// <param name="Refusal">The service will not take this clip; null: it will.</param>
/// <param name="Warning">The service would take it, but something may go not as asked: the user decides (SEND-2).</param>
internal sealed record Prepared(byte[] Body, string? Refusal, string? Warning = null);

internal enum Progress { Going, Out, NotOut, Unknown, Postponed }

/// <param name="Reason">For the user.</param>
/// <param name="Stops">The refusal is about the account, not about this clip: the next one would be refused too.</param>
/// <param name="StopsAll">It is about the key or the payment, so it is the same for every account.</param>
/// <param name="Wait">How long the service asked to wait.</param>
/// <param name="IsWaitOfAccount">Only this account waits; otherwise all of them.</param>
internal sealed record Outcome(Progress Progress, string? Post = null, string? Url = null, string? Reason = null, bool Stops = false, bool StopsAll = false, TimeSpan? Wait = null, bool IsWaitOfAccount = false);
