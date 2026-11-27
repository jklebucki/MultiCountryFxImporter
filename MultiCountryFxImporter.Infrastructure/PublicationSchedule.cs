using MultiCountryFxImporter.Core.Models;

namespace MultiCountryFxImporter.Infrastructure;

/// <summary>
/// Converts a bank's publication time (bank's own time zone) to the time zone the worker runs in and suggests
/// the daily run time: publication + <see cref="SuggestionOffset"/>.
/// </summary>
public static class PublicationSchedule
{
    public static readonly TimeSpan SuggestionOffset = TimeSpan.FromMinutes(10);

    /// <summary>Publication time of <paramref name="bank"/> on <paramref name="date"/> expressed in <paramref name="target"/>.</summary>
    public static TimeOnly PublicationTimeIn(BankModuleDefinition bank, DateOnly date, TimeZoneInfo target)
    {
        var bankZone = FindZone(bank.PublicationTimeZoneId);
        var bankLocal = date.ToDateTime(bank.PublicationTime, DateTimeKind.Unspecified);
        var utc = TimeZoneInfo.ConvertTimeToUtc(bankLocal, bankZone);
        return TimeOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utc, target));
    }

    /// <summary>Suggested worker run time (publication + 10 min) in <paramref name="target"/>.</summary>
    public static TimeOnly SuggestedRunTime(BankModuleDefinition bank, DateOnly date, TimeZoneInfo target)
        => PublicationTimeIn(bank, date, target).Add(SuggestionOffset);

    private static TimeZoneInfo FindZone(string id)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return TimeZoneInfo.Local;
        }
    }
}
