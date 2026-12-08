namespace InvoiceOS.Domain.Common;

/// <summary>
/// Versioned Polish business-day calendar used to compute KSeF offline submission deadlines.
/// Source: Ustawa z dnia 18 stycznia 1951 r. o dniach wolnych od pracy (consolidated text), including the amendment making
/// 24 December a public holiday from 2025. Business day = Monday–Friday that is not a statutory public holiday.
/// Status: REQUIRES LEGAL VERIFICATION before enabling any LIVE deadline enforcement (see docs/TAX_RULES.md, rule CAL-PL-2026.1).
/// </summary>
public sealed class PolishBusinessCalendar
{
    public const string VersionId = "CAL-PL-2026.1";

    public static PolishBusinessCalendar Instance { get; } = new();

    private readonly Dictionary<int, HashSet<DateOnly>> _cache = new();
    private readonly Lock _lock = new();

    public bool IsPublicHoliday(DateOnly date) => HolidaysFor(date.Year).Contains(date);

    public bool IsBusinessDay(DateOnly date) =>
        date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && !IsPublicHoliday(date);

    public DateOnly NextBusinessDayAfter(DateOnly date)
    {
        var d = date.AddDays(1);
        while (!IsBusinessDay(d)) d = d.AddDays(1);
        return d;
    }

    /// <summary>Returns the date of the n-th business day strictly after <paramref name="date"/>.</summary>
    public DateOnly AddBusinessDays(DateOnly date, int n)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(n, 1);
        var d = date;
        for (var i = 0; i < n; i++) d = NextBusinessDayAfter(d);
        return d;
    }

    public IReadOnlyCollection<DateOnly> HolidaysFor(int year)
    {
        lock (_lock)
        {
            if (_cache.TryGetValue(year, out var set)) return set;
            var easter = EasterSunday(year);
            set =
            [
                new DateOnly(year, 1, 1),
                new DateOnly(year, 1, 6),
                easter,
                easter.AddDays(1),
                new DateOnly(year, 5, 1),
                new DateOnly(year, 5, 3),
                easter.AddDays(49), // Zielone Świątki (Pentecost Sunday)
                easter.AddDays(60), // Boże Ciało
                new DateOnly(year, 8, 15),
                new DateOnly(year, 11, 1),
                new DateOnly(year, 11, 11),
                new DateOnly(year, 12, 25),
                new DateOnly(year, 12, 26),
            ];
            if (year >= 2025) set.Add(new DateOnly(year, 12, 24));
            _cache[year] = set;
            return set;
        }
    }

    /// <summary>Anonymous Gregorian algorithm (Meeus/Jones/Butcher).</summary>
    public static DateOnly EasterSunday(int year)
    {
        var a = year % 19;
        var b = year / 100;
        var c = year % 100;
        var d = b / 4;
        var e = b % 4;
        var f = (b + 8) / 25;
        var g = (b - f + 1) / 3;
        var h = (19 * a + b - d - g + 15) % 30;
        var i = c / 4;
        var k = c % 4;
        var l = (32 + 2 * e + 2 * i - h - k) % 7;
        var m = (a + 11 * h + 22 * l) / 451;
        var month = (h + l - 7 * m + 114) / 31;
        var day = ((h + l - 7 * m + 114) % 31) + 1;
        return new DateOnly(year, month, day);
    }
}

public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

public sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}

public static class WarsawTime
{
    private static readonly TimeZoneInfo Zone = ResolveZone();

    private static TimeZoneInfo ResolveZone()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("Europe/Warsaw"); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.FindSystemTimeZoneById("Central European Standard Time"); }
    }

    /// <summary>Local calendar date in Europe/Warsaw for a UTC instant. Used for tax/accounting periods, never for ordering.</summary>
    public static DateOnly LocalDate(DateTimeOffset instant) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, Zone).DateTime);

    public static DateTimeOffset ToLocal(DateTimeOffset instant) => TimeZoneInfo.ConvertTime(instant, Zone);
}
