using System.Globalization;

namespace Joist.AI.Budgets.Internal;

/// <summary>Works out the current period of a budget and the key of its counter.</summary>
internal static class BudgetPeriods
{
    public static (string Label, DateTimeOffset ResetsAt) Current(
        AIBudgetPeriod period, DateTimeOffset now, TimeZoneInfo zone, DayOfWeek firstDayOfWeek, int monthStartsOnDay)
    {
        if (period == AIBudgetPeriod.Lifetime)
        {
            return ("lifetime", AIBudgetCheck.Never);
        }

        var utc = zone.HasSameRules(TimeZoneInfo.Utc);
        var local = utc ? now.UtcDateTime : TimeZoneInfo.ConvertTime(now, zone).DateTime;
        DateTime start, end;
        string label;
        switch (period)
        {
            case AIBudgetPeriod.Hour:
                start = new DateTime(local.Year, local.Month, local.Day, local.Hour, 0, 0, DateTimeKind.Unspecified);
                end = start.AddHours(1);
                label = string.Create(CultureInfo.InvariantCulture, $"hour:{start:yyyy-MM-dd'T'HH}");
                break;
            case AIBudgetPeriod.Day:
                start = local.Date;
                end = start.AddDays(1);
                label = string.Create(CultureInfo.InvariantCulture, $"day:{start:yyyy-MM-dd}");
                break;
            case AIBudgetPeriod.Week:
                start = local.Date.AddDays(-(((int)local.DayOfWeek - (int)firstDayOfWeek + 7) % 7));
                end = start.AddDays(7);
                label = string.Create(CultureInfo.InvariantCulture, $"week:{start:yyyy-MM-dd}");
                break;
            default:
                start = new DateTime(local.Year, local.Month, monthStartsOnDay, 0, 0, 0, DateTimeKind.Unspecified);
                if (local.Day < monthStartsOnDay)
                {
                    start = start.AddMonths(-1);
                }

                end = start.AddMonths(1);
                label = monthStartsOnDay == 1
                    ? string.Create(CultureInfo.InvariantCulture, $"month:{start:yyyy-MM}")
                    : string.Create(CultureInfo.InvariantCulture, $"month:{start:yyyy-MM-dd}");
                break;
        }

        if (utc)
        {
            return (label, new DateTimeOffset(DateTime.SpecifyKind(end, DateTimeKind.Unspecified), TimeSpan.Zero));
        }

        // Keys of budgets in other time zones name the zone, so changing it starts fresh counters.
        return ($"{label}@{Uri.EscapeDataString(zone.Id)}", ToInstant(end, zone));
    }

    // The instant a local wall-clock time starts. A time skipped by a DST change moves to the first valid
    // time after it; a repeated one takes its first occurrence.
    private static DateTimeOffset ToInstant(DateTime local, TimeZoneInfo zone)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        var guard = 0;
        while (zone.IsInvalidTime(local) && guard++ < 8)
        {
            local = local.AddMinutes(15);
        }

        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset);
    }
}
