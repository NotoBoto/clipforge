using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Screens.State;

namespace ClipForge.Engine.Screens;

/// <summary>REC-4: what is asked before a video is deleted. The user agrees to these very words: other ones are another question.</summary>
/// <param name="Size">On the button too.</param>
public sealed record DeletionQuestion(string Recording, string Size, string Title, string Text)
{
    /// <summary>Null: there is no video to delete (WIN-4).</summary>
    public static DeletionQuestion? Of(RecordingsState state, RecordingItem item)
    {
        var row = item.Row;
        if (item.VideoBytes is not { } bytes || !(item.VideoLeft || (!row.VideoDeleted && row.Steps.Any(s => s is { Name: StepName.Video, State: StepState.Done }))))
            return null;
        var size = Russian.Gb(bytes);
        var name = $"видео «{RecordingPage.Title(state, item.Title, item.StartedAt, item.AddedAt)}», {size}?";
        if (item.VideoLeft) // REC-5: nothing tells a leftover from a file the user has put there
            return new(row.Id, size, $"Удалить оставшийся файл {name}", "Видео уже отмечено удалённым, но файл на его месте есть. Он удалится мимо корзины, вернуть его нельзя. "
                + "Если вы положили его сюда сами, он тоже пропадёт. Готовые клипы, расшифровка и чат останутся.");
        var end = !row.CanCancel // DEL-5; the checks go on (KEEP-7)
            ? row.NoClipsReason is null && row.Has(StepState.Cancelled) ? " Вернуть её в очередь будет нельзя." : ""
            : row.Steps.Any(s => s.State == StepState.Running && !s.Name.IsCheck()) ? " Идущий шаг остановится, обработка этой записи прекратится."
            : " Обработка этой записи прекратится.";
        return new(row.Id, size, $"Удалить {name}",
            "Файл удалится мимо корзины, вернуть его нельзя. Заново он не скачается, а клипы этой записи нельзя будет перемонтировать."
            + end + " Готовые клипы, расшифровка и чат останутся.");
    }
}
