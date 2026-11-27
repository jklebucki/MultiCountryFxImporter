namespace MultiCountryFxImporter.Core.Models;

public sealed record BankModuleDefinition
{
    public string Code { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string DefaultRefCurrencyCode { get; init; } = string.Empty;

    /// <summary>
    /// Number of decimals the bank publishes its rates with; the default rounding of the IFS direct rate for
    /// companies using this bank (when IFS has no DecimalsInRate for the currency and the profile does not override it).
    /// </summary>
    public int RateDecimals { get; init; } = 4;

    /// <summary>Approximate local time (in <see cref="PublicationTimeZoneId"/>) after which the day's rates are available.</summary>
    public TimeOnly PublicationTime { get; init; } = new(12, 0);

    /// <summary>IANA time zone of the publishing bank.</summary>
    public string PublicationTimeZoneId { get; init; } = "Europe/Warsaw";
}
