using System.Globalization;
using System.Text.RegularExpressions;

namespace TaskDeck.Core.Queue;

/// <summary>When a job runs again: every so many minutes, or at a time of day on some days of the week. Saved as text such as "daily 02:30".</summary>
public sealed partial record RepeatRule
{
    public const string Examples = "every 30m, every 6h, daily 02:30, weekdays 09:00 or mon,thu 18:00";

    static readonly DayOfWeek[] Week = [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday];

    public double? Minutes { get; private init; }
    /// <summary>In week order, without repeats. Empty for an interval.</summary>
    public DayOfWeek[] Days { get; private init; } = [];
    public TimeOnly At { get; private init; }

    public static RepeatRule? Parse(string text)
    {
        text = text.Trim().ToLowerInvariant();
        if (Interval().Match(text) is { Success: true } m)
        {
            var minutes = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * m.Groups[2].Value switch { "m" => 1, "h" => 60, _ => 1440 };
            return minutes is >= 1 and <= 100_000 ? new RepeatRule { Minutes = minutes } : null;
        }
        if (text.LastIndexOf(' ') is not (> 0 and var space)) return null;
        if (!TimeOnly.TryParseExact(text[(space + 1)..], ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)) return null;
        var days = new HashSet<DayOfWeek>();
        foreach (var word in text[..space].Split([',', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            if (word == "daily") days.UnionWith(Week);
            else if (word == "weekdays") days.UnionWith(Week[..5]);
            else if (Week.Where(d => word == Short(d) || word == d.ToString().ToLowerInvariant()).Cast<DayOfWeek?>().FirstOrDefault() is { } day) days.Add(day);
            else return null;
        }
        return days.Count == 0 ? null : new RepeatRule { Days = [.. Week.Where(days.Contains)], At = at };
    }

    static string Short(DayOfWeek d) => d.ToString()[..3].ToLowerInvariant();
    bool IsWeekdays => Days.SequenceEqual(Week[..5]);

    public override string ToString() => Minutes is { } m
        ? "every " + (m % 1440 == 0 ? $"{m / 1440:0}d" : m % 60 == 0 ? $"{m / 60:0}h" : string.Create(CultureInfo.InvariantCulture, $"{m:0.##}m"))
        : $"{(Days.Length == 7 ? "daily" : IsWeekdays ? "weekdays" : string.Join(',', Days.Select(Short)))} {At.ToString("HH:mm", CultureInfo.InvariantCulture)}";

    /// <summary>For reading, such as "every day at 02:30".</summary>
    public string Describe()
    {
        static string Count(double n, string unit) => n == 1 ? $"every {unit}" : $"every {n:0.##} {unit}s";
        if (Minutes is { } m) return m % 1440 == 0 ? Count(m / 1440, "day") : m % 60 == 0 ? Count(m / 60, "hour") : Count(m, "minute");
        return $"{DayText()} at {At:t}";
    }

    public string DayText() => Days.Length == 7 ? "every day" : IsWeekdays ? "Monday to Friday"
        : "every " + (Days.Length == 1 ? Days[0].ToString() : string.Join(", ", Days[..^1]) + " and " + Days[^1]);

    /// <summary>When a new job first runs: right away for an interval, otherwise at the next time that matches.</summary>
    public DateTime? First(DateTime now) => Minutes is null ? NextTime(now) : null;

    /// <summary>When to run after a run that started at <paramref name="started"/> has ended. Missed times are not made up for.</summary>
    public DateTime Next(DateTime started, DateTime now) => Minutes is { } m ? started.AddMinutes(m) is var next && next > now ? next : now : NextTime(now);

    DateTime NextTime(DateTime now)
    {
        for (var day = 0; ; day++)
            if (now.Date.AddDays(day) + At.ToTimeSpan() is var at && at > now && Days.Contains(at.DayOfWeek)) return at;
    }

    [GeneratedRegex(@"^every (\d{1,6}(?:\.\d{1,2})?) ?([mhd])$")] private static partial Regex Interval();
}
