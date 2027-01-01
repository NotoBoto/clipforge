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
    Task CancelAsync(string post, CancellationToken cancel);
}

/// <param name="Body">What will be sent, as it was checked.</param>
/// <param name="Refusal">The service will not take this clip; null: it will.</param>
internal sealed record Prepared(byte[] Body, string? Refusal);

internal enum Progress { Going, Out, NotOut, Unknown, Postponed }

/// <param name="Reason">For the user.</param>
internal sealed record Outcome(Progress Progress, string? Post = null, string? Url = null, string? Reason = null);
