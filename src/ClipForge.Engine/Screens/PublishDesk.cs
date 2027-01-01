using ClipForge.Engine.Data;
using ClipForge.Engine.Logs;
using ClipForge.Engine.Publishing;

namespace ClipForge.Engine.Screens;

/// <summary>SET-8: what the settings ask of Zernio. One for the session, so the names are not asked at every opening. Called on the thread of the window, works on another one.</summary>
/// <param name="run">The exit waits for it.</param>
public sealed class PublishDesk(Publisher publisher, TechLog log, Func<Func<Task<string?>>, Task<string?>> run, CancellationToken stop)
{
    private Task looking = Task.CompletedTask;

    /// <summary>Null: not known.</summary>
    public IReadOnlyList<TikTokAccount>? Accounts { get; private set; }

    /// <summary>Why the last question brought no names; empty: it did, or nobody has asked.</summary>
    public string Error { get; private set; } = "";
    public bool IsAsked { get; private set; }

    /// <summary>Redraws the block that was opened last.</summary>
    public Action Changed { get; set; } = () => { };

    public Task LookAsync() => looking.IsCompleted ? looking = AskAsync() : looking;

    /// <returns>Null: saved; otherwise what to say.</returns>
    public async Task<string?> SaveKeyAsync(string typed)
    {
        var error = await TryAsync(() => publisher.SaveKeyAsync(typed, stop));
        if (error is null)
        {
            await ForgetAsync();
            _ = LookAsync();
        }

        return error;
    }

    public async Task<string?> DeleteKeyAsync()
    {
        var error = await TryAsync(() =>
        {
            publisher.DeleteKey();
            return Task.CompletedTask;
        });
        if (error is null)
            await ForgetAsync();
        return error;
    }

    /// <returns>The page to open; null: what to say instead.</returns>
    public async Task<(Uri? Page, string? Error)> ConnectAsync()
    {
        Uri? page = null;
        var error = await TryAsync(async () => page = await publisher.ConnectAsync(stop));
        return (page, error);
    }

    /// <summary>ONCE-5: the user has looked at TikTok.</summary>
    public Task<string?> ResolveAsync(Guid release, bool isOut) => TryAsync(() => publisher.ResolveAsync(release, isOut));

    /// <param name="account">Null: the common stop.</param>
    public Task<string?> AllowAsync(string? account) => TryAsync(() => publisher.AllowAsync(account));

    /// <summary>The names belong to the former key; its question may still be on the way.</summary>
    private async Task ForgetAsync()
    {
        await looking;
        (Accounts, Error) = (null, "");
        Changed();
    }

    private async Task AskAsync()
    {
        (IsAsked, Error) = (true, "");
        Changed();
        List<TikTokAccount>? found = null;
        var error = await TryAsync(async () => found = await publisher.AccountsAsync(stop));
        (IsAsked, Error, Accounts) = (false, error ?? "", found ?? Accounts);
        Changed();
    }

    private Task<string?> TryAsync(Func<Task> act) => run(async () =>
    {
        try
        {
            await act();
            return null;
        }
        catch (RefusedException e)
        {
            return $"{e.Message.TrimEnd('.')}.";
        }
        catch (Exception e)
        {
            if (!stop.IsCancellationRequested)
                log.Write("the settings of publishing", e);
            return "Не получилось: ошибка программы.";
        }
    });
}
