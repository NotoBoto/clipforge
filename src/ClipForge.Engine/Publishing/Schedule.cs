namespace ClipForge.Engine.Publishing;

/// <summary>Rule 7, TIME-1…TIME-3: when the next clip may go.</summary>
internal static class Schedule
{
    /// <summary>TIME-3: a clip is seen a minute or two after it is sent, so the last one goes this long before the end of the hours.</summary>
    private static readonly TimeSpan BeforeEnd = TimeSpan.FromMinutes(15), Day = TimeSpan.FromDays(1);

    /// <summary>TIME-4: a look comes once a minute, so the cancelling starts this long before the end of the hours.</summary>
    private static readonly TimeSpan BeforeCancel = TimeSpan.FromMinutes(2), Patience = TimeSpan.FromHours(1);

    /// <summary>TIME-4: a clip that is not seen by now must not be seen later.</summary>
    public static bool IsLate(PublishSettings settings, DateTimeOffset sent, DateTimeOffset now, TimeZoneInfo zone) =>
        now - sent > Patience || TimeZoneInfo.ConvertTime(now + BeforeCancel, zone).Hour is var hour && (hour < settings.FromHour || hour >= settings.ToHour);

    /// <param name="gone">All that went or may have gone: when it was sent and when its outcome became known.</param>
    /// <returns><paramref name="now"/>: right now.</returns>
    public static DateTimeOffset Next(PublishSettings settings, IReadOnlyCollection<(DateTimeOffset Sent, DateTimeOffset Known)> gone, DateTimeOffset now, TimeZoneInfo zone)
    {
        var at = now;
        if (gone.Count > 0 && gone.Max(g => g.Sent).AddMinutes(settings.GapMinutes) is var after && after > at)
            at = after;
        while (true)
        {
            var local = TimeZoneInfo.ConvertTime(at, zone).DateTime;
            var today = local.Date;
            if (local < today.AddHours(settings.FromHour))
                at = Opens(today);
            // One sent just before midnight is seen on the next day: it takes a place in both.
            else if (local >= today.AddHours(settings.ToHour) - BeforeEnd || gone.Count(g => On(g.Sent, today) || On(g.Known, today)) >= settings.PerDay)
                at = Opens(today.AddDays(1));
            else if (gone.Select(g => g.Sent).Where(sent => sent > at - Day).Order().ToList() is { Count: >= PublishSettings.MostPerDay } recent)
                at = recent[^PublishSettings.MostPerDay] + Day;
            else
                return at;
        }

        bool On(DateTimeOffset time, DateTime day) => TimeZoneInfo.ConvertTime(time, zone).Date == day;

        DateTimeOffset Opens(DateTime day)
        {
            var time = day.AddHours(settings.FromHour);
            return new(TimeZoneInfo.ConvertTimeToUtc(zone.IsInvalidTime(time) ? time.AddHours(1) : time, zone), TimeSpan.Zero);
        }
    }
}
