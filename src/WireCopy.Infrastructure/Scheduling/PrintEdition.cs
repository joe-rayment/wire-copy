// Licensed under the MIT License. See LICENSE in the repository root.

using System.Globalization;
using System.Text.RegularExpressions;

namespace WireCopy.Infrastructure.Scheduling;

/// <summary>
/// workspace-px75e — the New York Times' Today's Paper page names the print edition it lists in
/// a dropdown beside "The Times in Print For" (<c>&lt;input placeholder="Edition Date"
/// value="June 2, 2026"/&gt;</c>). Early in the morning the page can still list yesterday's
/// edition (the 18 Dec 2026 04:00 run read 19 stories dated 16 Dec); a routine reads the page
/// only once it lists today's.
/// </summary>
internal static partial class PrintEdition
{
    /// <summary>The words that stand in front of the edition date on the page.</summary>
    private const string Marker = "Times in Print For";

    /// <summary>How far past the marker the date may sit (the dropdown's own markup lies between).</summary>
    private const int SearchSpan = 600;

    /// <summary>The time zone the paper's date is kept in.</summary>
    internal static TimeZoneInfo NewYork { get; } = FindNewYork();

    /// <summary>
    /// The edition date the page names, or null when the page has no "The Times in Print For"
    /// with a date after it.
    /// </summary>
    /// <param name="html">The page's rendered HTML.</param>
    /// <returns>The edition date, or null.</returns>
    internal static DateOnly? Read(string? html)
    {
        if (string.IsNullOrEmpty(html))
        {
            return null;
        }

        var at = 0;
        while ((at = html.IndexOf(Marker, at, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var from = at + Marker.Length;
            var span = html.Substring(from, Math.Min(SearchSpan, html.Length - from));
            var match = DatePattern().Match(span);
            if (match.Success && TryParse(match, out var date))
            {
                return date;
            }

            at = from;
        }

        return null;
    }

    /// <summary>Today's date in New York.</summary>
    /// <param name="now">The moment to read the date at.</param>
    /// <returns>The date the paper calls today.</returns>
    internal static DateOnly Today(DateTimeOffset now) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, NewYork).DateTime);

    /// <summary>"Thursday 17 Dec" — how the run's log and screen name an edition.</summary>
    /// <param name="date">The edition date.</param>
    /// <returns>The date in words.</returns>
    internal static string Words(DateOnly date) =>
        date.ToString("dddd d MMM", CultureInfo.InvariantCulture);

    /// <summary>"45 s", "20 min", "6 h" — a wait in words.</summary>
    /// <param name="span">The wait.</param>
    /// <returns>The wait in words.</returns>
    internal static string Span(TimeSpan span)
    {
        if (span < TimeSpan.FromMinutes(1))
        {
            return string.Create(CultureInfo.InvariantCulture, $"{span.TotalSeconds:F0} s");
        }

        return span < TimeSpan.FromHours(1)
            ? string.Create(CultureInfo.InvariantCulture, $"{span.TotalMinutes:F0} min")
            : string.Create(CultureInfo.InvariantCulture, $"{span.TotalHours:0.#} h");
    }

    private static bool TryParse(Match match, out DateOnly date)
    {
        var month = match.Groups["month"].Value.TrimEnd('.');
        var text = $"{month[..3]} {match.Groups["day"].Value} {match.Groups["year"].Value}";
        return DateOnly.TryParseExact(text, "MMM d yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }

    private static TimeZoneInfo FindNewYork()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            // Without the zone database, Eastern Standard Time is the next best answer.
            return TimeZoneInfo.CreateCustomTimeZone("EST", TimeSpan.FromHours(-5), "EST", "EST");
        }
    }

    [GeneratedRegex(
        @"(?<month>Jan(?:uary|\.)?|Feb(?:ruary|\.)?|Mar(?:ch|\.)?|Apr(?:il|\.)?|May|June?|July?|Aug(?:ust|\.)?|Sept?(?:ember|\.)?|Oct(?:ober|\.)?|Nov(?:ember|\.)?|Dec(?:ember|\.)?)\s+(?<day>\d{1,2}),?\s+(?<year>\d{4})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex DatePattern();
}
