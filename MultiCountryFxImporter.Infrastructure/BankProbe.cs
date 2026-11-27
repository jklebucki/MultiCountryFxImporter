using System.Diagnostics;
using System.Globalization;
using MultiCountryFxImporter.Core.Models;

namespace MultiCountryFxImporter.Infrastructure;

/// <summary>
/// Shared availability-check logic for bank modules: measures latency, compares the latest publication
/// with the expected one (today after the bank's publication time on weekdays, otherwise the previous weekday).
/// Bank holidays are not known, so on a holiday a bank shows as Stale rather than Up.
/// </summary>
public static class BankProbe
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    public static async Task<BankAvailability> RunAsync(
        BankModuleDefinition definition,
        Func<CancellationToken, Task<DateOnly?>> fetchLatestPublicationDate,
        CancellationToken cancellationToken)
    {
        var nowUtc = DateTime.UtcNow;
        var expected = ExpectedLatestPublication(definition, nowUtc);
        var result = new BankAvailability
        {
            Code = definition.Code,
            DisplayName = definition.DisplayName,
            ExpectedPublicationDate = expected,
            PublicationSchedule = string.Create(
                CultureInfo.InvariantCulture,
                $"Mon–Fri ~{definition.PublicationTime:HH\\:mm} {definition.PublicationTimeZoneId}"),
            CheckedAtUtc = nowUtc
        };

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(DefaultTimeout);
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var latest = await fetchLatestPublicationDate(timeout.Token);
            result.LatencyMs = stopwatch.ElapsedMilliseconds;
            result.LastPublicationDate = latest;

            if (latest is null)
            {
                result.Status = AvailabilityStatus.Down;
                result.Message = "Response did not contain any rates.";
            }
            else if (latest.Value < expected)
            {
                result.Status = AvailabilityStatus.Stale;
                result.Message = $"Latest publication {latest:yyyy-MM-dd}, expected {expected:yyyy-MM-dd} (late publication or bank holiday).";
            }
            else
            {
                result.Status = AvailabilityStatus.Up;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            result.LatencyMs = stopwatch.ElapsedMilliseconds;
            result.Status = AvailabilityStatus.Down;
            result.Message = $"No response within {DefaultTimeout.TotalSeconds:0} s.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result.LatencyMs = stopwatch.ElapsedMilliseconds;
            result.Status = AvailabilityStatus.Down;
            result.Message = ex.Message;
        }

        return result;
    }

    public static DateOnly ExpectedLatestPublication(BankModuleDefinition definition, DateTime nowUtc)
    {
        var localNow = ToBankLocalTime(definition, nowUtc);
        var day = DateOnly.FromDateTime(localNow);
        var publishedToday = TimeOnly.FromDateTime(localNow) >= definition.PublicationTime;

        if (!IsWeekday(day) || !publishedToday)
        {
            day = PreviousWeekday(day);
        }

        while (!IsWeekday(day))
        {
            day = day.AddDays(-1);
        }

        return day;
    }

    public static DateOnly NextWeekday(DateOnly date)
    {
        var next = date.AddDays(1);
        while (!IsWeekday(next))
        {
            next = next.AddDays(1);
        }

        return next;
    }

    private static DateOnly PreviousWeekday(DateOnly date)
    {
        var previous = date.AddDays(-1);
        while (!IsWeekday(previous))
        {
            previous = previous.AddDays(-1);
        }

        return previous;
    }

    private static bool IsWeekday(DateOnly date)
        => date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);

    private static DateTime ToBankLocalTime(BankModuleDefinition definition, DateTime nowUtc)
    {
        try
        {
            var zone = TimeZoneInfo.FindSystemTimeZoneById(definition.PublicationTimeZoneId);
            return TimeZoneInfo.ConvertTimeFromUtc(nowUtc, zone);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return nowUtc.ToLocalTime();
        }
    }
}
