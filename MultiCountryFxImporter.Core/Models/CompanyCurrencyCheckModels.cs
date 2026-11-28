namespace MultiCountryFxImporter.Core.Models;

/// <summary>Read-only snapshot of a company's currency setup in one IFS environment and of its newest stored rates.</summary>
public sealed class CompanyCurrencyCheckResult
{
    public string Company { get; set; } = string.Empty;
    public string? CompanyDisplayName { get; set; }
    public string Environment { get; set; } = string.Empty;
    public string? EnvironmentDisplayName { get; set; }
    public bool IsProduction { get; set; }

    /// <summary>False when the profile restricts environments and this one is not among them (imports would be rejected).</summary>
    public bool EnvironmentAllowed { get; set; }
    public bool ProfileEnabled { get; set; }

    public string BankModule { get; set; } = string.Empty;
    public string? BankDisplayName { get; set; }
    public string RefCurrencyCode { get; set; } = string.Empty;
    public string CurrencyType { get; set; } = string.Empty;
    public string CTableNo { get; set; } = string.Empty;

    public DateTime CheckedAtUtc { get; set; }

    /// <summary>Newest ValidFrom searched (today in the bank's time zone) and how many days back the search went.</summary>
    public DateOnly SearchedUntil { get; set; }
    public int LookbackDays { get; set; }

    /// <summary>Newest ValidFrom found for any currency.</summary>
    public DateOnly? LatestValidFrom { get; set; }

    /// <summary>Set when the currency list could not be read; the other fields still describe the profile.</summary>
    public string? Error { get; set; }

    public List<CompanyCurrencyCheckLine> Currencies { get; set; } = new();

    /// <summary>Latest import run of this company into this environment (from the import history), if any.</summary>
    public ImportHistoryEntry? LastRun { get; set; }
}

public sealed class CompanyCurrencyCheckLine
{
    public string CurrencyCode { get; set; } = string.Empty;
    public string? Description { get; set; }
    public decimal ConvFactor { get; set; }
    public int? DecimalsInRate { get; set; }
    public bool Inverted { get; set; }

    /// <summary>The company's reference currency; it never gets a rate.</summary>
    public bool IsReference { get; set; }

    public CompanyCurrencyCheckStatus Status { get; set; }
    public IfsCurrencyRate? LatestRate { get; set; }

    /// <summary>Stored rate divided by its conversion factor: the value of one unit in the reference currency.</summary>
    public decimal? RatePerUnit { get; set; }

    public List<string> Warnings { get; set; } = new();
    public string? Error { get; set; }
}

public enum CompanyCurrencyCheckStatus
{
    Ok,
    Warning,
    Missing,
    Reference,
    Error
}
