using ClipForge.Engine.Data;
using ClipForge.Engine.Logs;
using ClipForge.Engine.Publishing;

namespace ClipForge.Engine.Screens;

/// <summary>SET-8: what the settings ask of Zernio. One for the session, so the names are not asked at every opening. Called on the thread of the window, works on another one.</summary>
/// <param name="run">The exit waits for it.</param>
public sealed class PublishDesk(Publisher publisher, ZernioAddress service, TechLog log, Func<Func<Task<string?>>, Task<string?>> run, CancellationToken stop)
{
    private Task looking = Task.CompletedTask, saving = Task.CompletedTask;
    private CancellationTokenSource asks = CancellationTokenSource.CreateLinkedTokenSource(stop); // the deletion of the key ends them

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
        var cancel = asks.Token; // the one of now, not of when its turn comes
        var work = TryAsync(() => publisher.SaveKeyAsync(typed, cancel));
        saving = work;
        var error = await work;
        if (error is null)
        {
            await ForgetAsync();
            _ = LookAsync();
        }

        return error;
    }

    /// <summary>At once, whatever is being asked. A key that was on its way does not come after it.</summary>
    public async Task<string?> DeleteKeyAsync()
    {
        asks.Cancel();
        asks = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var late = saving;
        var isLate = !late.IsCompleted;
        var error = await TryAsync(Delete);
        if (isLate)
        {
            await late;
            error = await TryAsync(Delete);
        }

        if (error is null)
            await ForgetAsync();
        return error;
    }

    /// <returns>The page to open; null: what to say instead.</returns>
    public async Task<(Uri? Page, string? Error)> ConnectAsync()
    {
        Uri? page = null;
        var cancel = asks.Token;
        var error = await TryAsync(async () => page = await publisher.ConnectAsync(cancel));
        // The answer of a service is opened in the browser of the user: only the sites of docs/stage01/16_zernio.md and 17_zernio_direct.md.
        return page is null || page.Host == "www.tiktok.com" || page.Host == service.Api.Host || page.Host == service.Old.Host ? (page, error)
            : (null, $"Zernio прислал ссылку на незнакомый сайт: {page.Host}. Программа её не открыла.");
    }

    /// <summary>ONCE-6, ACC-7: another TikTok may be behind the same number by now, so the names are asked again and compared with those the user has read.</summary>
    /// <param name="account">Null: the common stop.</param>
    /// <param name="read">Of the accounts that go on, as they were at the press. Only the answer itself is compared: what is drawn may be old.</param>
    public async Task<string?> AllowAsync(string? account, IReadOnlyList<TikTokAccount> read)
    {
        if (read.Count > 0)
        {
            await LookAsync();
            if (Error != "")
                return $"Не продолжено: имя аккаунта проверить не получилось. {Error}";
            if (read.Any(r => Accounts?.Any(a => a.Id == r.Id && a.Name == r.Name) != true))
                return "Не продолжено: имя аккаунта изменилось, посмотрите ещё раз";
        }

        return await TryAsync(() => publisher.AllowAsync(account));
    }

    /// <summary>ONCE-5: the user has looked at TikTok.</summary>
    public Task<string?> ResolveAsync(Guid release, bool isOut) => TryAsync(() => publisher.ResolveAsync(release, isOut));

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
        var cancel = asks.Token;
        var error = await TryAsync(async () => found = await publisher.AccountsAsync(cancel));
        (IsAsked, Error, Accounts) = (false, error ?? "", found ?? Accounts);
        Changed();
    }

    private Task Delete()
    {
        publisher.DeleteKey();
        return Task.CompletedTask;
    }

    private Task<string?> TryAsync(Func<Task> act) => run(async () =>
    {
        try
        {
            await act();
            return null;
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        {
            return "Прервано: ключ удалён.";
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
