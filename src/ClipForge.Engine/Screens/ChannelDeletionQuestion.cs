namespace ClipForge.Engine.Screens;

/// <summary>CHN-9: what is asked before a channel is deleted (DEL-6), or why it may not be deleted now.</summary>
/// <param name="Channel">Our id.</param>
/// <param name="Accepted">The clips the user has accepted that are not in TikTok.</param>
/// <param name="Bytes">What its files take.</param>
/// <param name="IsGoing">A recording of it is being processed or waits for its turn.</param>
/// <param name="Refusal">Null: it may be deleted.</param>
public sealed record ChannelDeletionQuestion(string Channel, string Name, int Recordings, int Clips, int Accepted, long Bytes, bool IsGoing, string? Refusal)
{
    public bool MayDelete => Refusal is null;

    public string Title => MayDelete ? $"Удалить канал «{Name}» вместе с записями и клипами?" : $"Канал «{Name}» сейчас удалить нельзя";

    public string Text => Refusal
        ?? (Recordings == 0 ? "Записей и клипов у канала нет."
            : $"Будет удалено: {Russian.Count(Recordings, "запись", "записи", "записей")}{(Clips == 0 ? "" : $" и {Russian.Clips(Clips)}")}"
                + $"{(Accepted == 0 ? "" : $", из них принятых и ещё не вышедших в TikTok: {Accepted}")}. Освободится около {Russian.Gb(Bytes)}. Файлы удалятся мимо корзины, вернуть их нельзя.")
        + " Пропадут и настройки канала: камера, баннеры, слова."
        + (IsGoing ? " Обработка записей этого канала прекратится." : "")
        + " Что уже вышло в TikTok, там и останется. Программа помнит вышедшие моменты и второй раз их не опубликует.";

    /// <summary>The user has agreed to these numbers; the size grows while something is being downloaded.</summary>
    internal bool IsSame(ChannelDeletionQuestion other) => other with { Name = Name, Bytes = Bytes, IsGoing = IsGoing, Refusal = Refusal } == this;
}
