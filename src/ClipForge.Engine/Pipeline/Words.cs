using ClipForge.Engine.Data;

namespace ClipForge.Engine.Pipeline;

/// <summary>How steps and states are called for the user.</summary>
internal static class Words
{
    /// <summary>What to do about a recording that is not ready (STEP-11).</summary>
    public const string PressCheckAgain = "откройте ClipForge и нажмите «Проверить ещё раз»";

    public static string Of(StepRow row) => $"{row.Recording}, {Of(row.Name)}" + (row.Clip is { } clip ? $" клипа {clip}" : "");

    public static string Of(StepName name) => name switch
    {
        StepName.Video => "видео",
        StepName.Chat => "чат",
        StepName.Speech => "речь",
        StepName.AlertWindows => "окна донатов",
        StepName.AlertTexts => "текст донатов",
        StepName.Selection => "отбор",
        StepName.Layout => "раскладка",
        StepName.Render => "монтаж",
        StepName.CheckFile => "проверка файла",
        StepName.CheckTranscript => "вторая расшифровка",
        StepName.CheckFrames => "проверка кадров",
        StepName.CheckWords => "проверка слов",
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    public static string Of(StepState state) => state switch
    {
        StepState.Queued => "ждёт очереди",
        StepState.Running => "идёт",
        StepState.WaitsForGpu => "ждёт видеопамяти",
        StepState.WaitsForSpace => "ждёт места",
        StepState.WaitsForLimit => "ждёт места из-за предела записей",
        StepState.WaitsForCamera => "ждёт отметки камеры",
        StepState.WaitsForSwearWords => "ждёт словаря брани",
        StepState.WaitsAfterRestore => "ждёт вас после возврата",
        StepState.Done => "сделан",
        StepState.Failed => "ошибка",
        StepState.Unavailable => "запись недоступна",
        StepState.Cancelled => "отменён",
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };

    public static string Of(RecordingState state) => state switch
    {
        RecordingState.NoClips => "закончена без клипов",
        RecordingState.Failed => "ошибка",
        RecordingState.Unavailable => "недоступна",
        RecordingState.WaitsForUser => "ждёт вас",
        RecordingState.InQueue => "в очереди",
        RecordingState.Cancelled => "отменена",
        RecordingState.Finished => "закончена",
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };

    /// <summary>What the user can do about it; null: nothing is needed.</summary>
    public static string? WhatToDo(RecordingRow recording) => recording.State switch
    {
        RecordingState.Failed or RecordingState.Unavailable => $"retry {recording.Id}",
        RecordingState.WaitsForUser => recording.Steps.First(s => s.State.WaitsForUser()).State switch
        {
            StepState.WaitsForCamera => "отметить камеру: channel set, потом run",
            StepState.WaitsForSwearWords => "положить словарь брани, потом run",
            _ => $"retry {recording.Id} или cancel {recording.Id}",
        },
        _ => null,
    };
}
