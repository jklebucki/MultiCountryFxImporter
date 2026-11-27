namespace MultiCountryFxImporter.Core.Models;

public sealed record BankModuleDefinition
{
    public string Code { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string DefaultRefCurrencyCode { get; init; } = string.Empty;

    /// <summary>Approximate local time (in <see cref="PublicationTimeZoneId"/>) after which the day's rates are available.</summary>
    public TimeOnly PublicationTime { get; init; } = new(12, 0);

    /// <summary>IANA time zone of the publishing bank.</summary>
    public string PublicationTimeZoneId { get; init; } = "Europe/Warsaw";
}
