using System.Text.Json.Serialization;

namespace MultiCountryFxImporter.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AvailabilityStatus
{
    /// <summary>Source responds and has the expected latest publication.</summary>
    Up,

    /// <summary>Source responds, but the latest publication is older than expected (late publication or bank holiday).</summary>
    Stale,

    /// <summary>Source does not respond or returns an unusable response.</summary>
    Down,

    /// <summary>Not checked (e.g. no company configured for the environment).</summary>
    Unknown
}

public sealed class BankAvailability
{
    public string Code { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public AvailabilityStatus Status { get; set; }
    public long LatencyMs { get; set; }
    public DateOnly? LastPublicationDate { get; set; }
    public DateOnly? ExpectedPublicationDate { get; set; }
    public string PublicationSchedule { get; set; } = string.Empty;
    public string? Message { get; set; }
    public DateTime CheckedAtUtc { get; set; }
}

public sealed class IfsAvailability
{
    public string Environment { get; set; } = string.Empty;
    public AvailabilityStatus Status { get; set; }
    public long LatencyMs { get; set; }
    public string? ProbeCompany { get; set; }
    public int? CurrencyCount { get; set; }
    public string? Message { get; set; }
    public DateTime CheckedAtUtc { get; set; }
}
