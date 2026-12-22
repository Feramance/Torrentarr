namespace Torrentarr.Core.Services;

/// <summary>Small five-field cron evaluator shared by scheduled host services.</summary>
public static class CronSchedule
{
    public static bool IsValid(string? expression)
    {
        if (string.IsNullOrWhiteSpace(expression)) return false;
        var fields = expression.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        (int Min, int Max)[] bounds = [(0, 59), (0, 23), (1, 31), (1, 12), (0, 7)];
        return fields.Length == 5 && fields.Select((field, index) => field.Split(',').All(part =>
        {
            var match = System.Text.RegularExpressions.Regex.Match(part, @"^(\*|[0-9]+(?:-[0-9]+)?)(?:/([0-9]+))?$");
            if (!match.Success || match.Groups[2].Success && (!int.TryParse(match.Groups[2].Value, out var step) || step <= 0)) return false;
            if (match.Groups[1].Value == "*") return true;
            var range = match.Groups[1].Value.Split('-');
            return int.TryParse(range[0], out var start) && int.TryParse(range[^1], out var end)
                && start >= bounds[index].Min && end <= bounds[index].Max && start <= end;
        })).All(valid => valid);
    }

    public static bool Matches(string expression, DateTime utcNow)
    {
        var parts = expression.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 5
            && MatchField(parts[0], utcNow.Minute, 0, 59)
            && MatchField(parts[1], utcNow.Hour, 0, 23)
            && MatchField(parts[2], utcNow.Day, 1, 31)
            && MatchField(parts[3], utcNow.Month, 1, 12)
            && MatchDayOfWeek(parts[4], (int)utcNow.DayOfWeek);
    }

    public static DateTimeOffset? Next(string expression, DateTimeOffset fromUtc)
    {
        var parts = expression.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 5) return null;

        IEnumerable<int> Values(int field, int minimum, int maximum) =>
            Enumerable.Range(minimum, maximum - minimum + 1)
                .Where(value => MatchField(parts[field], value, minimum, maximum));

        var minutes = Values(0, 0, 59).ToArray();
        var times = (from hour in Values(1, 0, 23) from minute in minutes select hour * 60 + minute).ToArray();
        var days = Values(2, 1, 31).ToHashSet();
        var months = Values(3, 1, 12).ToHashSet();
        var weekdays = Enumerable.Range(0, 7).Where(value => MatchDayOfWeek(parts[4], value)).ToHashSet();
        if (times.Length == 0 || days.Count == 0 || months.Count == 0 || weekdays.Count == 0) return null;

        var start = fromUtc.UtcDateTime;
        var date = start.Date;
        var after = start.Hour * 60 + start.Minute;
        // Weekdays and leap years repeat every 400 Gregorian years.
        const int calendarCycleDays = 146_097;
        for (var i = 0; i <= calendarCycleDays; i++)
        {
            if (months.Contains(date.Month) && days.Contains(date.Day) && weekdays.Contains((int)date.DayOfWeek))
                foreach (var minute in times)
                    if (minute > after) return new DateTimeOffset(date.AddMinutes(minute));

            if (date == DateTime.MaxValue.Date) break;
            date = date.AddDays(1);
            after = -1;
        }
        return null;
    }

    private static bool MatchField(string field, int value, int minimum, int maximum)
        => field.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(part => MatchPart(part, value, minimum, maximum));

    private static bool MatchDayOfWeek(string field, int value)
        => MatchField(field, value, 0, 7) || (value == 0 && MatchField(field, 7, 0, 7));

    private static bool MatchPart(string part, int value, int minimum, int maximum)
    {
        var pieces = part.Split('/', 2);
        if (pieces.Length == 2 && (!int.TryParse(pieces[1], out var step) || step <= 0)) return false;
        var range = pieces[0];
        var stepValue = pieces.Length == 2 ? int.Parse(pieces[1]) : 1;
        int start;
        int end;
        if (range == "*") { start = minimum; end = maximum; }
        else if (range.Contains('-'))
        {
            var bounds = range.Split('-', 2);
            if (!int.TryParse(bounds[0], out start) || !int.TryParse(bounds[1], out end)) return false;
        }
        else
        {
            if (!int.TryParse(range, out start)) return false;
            end = start;
        }
        return value >= start && value <= end && (value - start) % stepValue == 0;
    }
}
