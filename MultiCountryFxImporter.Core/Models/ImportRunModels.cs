using System.Text.Json.Serialization;

namespace MultiCountryFxImporter.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ImportMode
{
    Current,
    Date,
    Range
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ImportTrigger
{
    Manual,
    Scheduler,
    Api
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ImportRunStatus
{
    Success,
    PartialSuccess,
    NoData,
    Failed,
    Preview
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ImportFailureKind
{
    None,
    Validation,
    CompanyCurrencies,
    BankSource,
    IfsImport
}

public sealed class ImportRunRequest
{
    public string Environment { get; set; } = string.Empty;
    public string Company { get; set; } = string.Empty;
    public ImportMode Mode { get; set; } = ImportMode.Current;
    public DateOnly? From { get; set; }
    public DateOnly? To { get; set; }
    public bool DryRun { get; set; }
    public ImportTrigger Trigger { get; set; } = ImportTrigger.Manual;
    public string? User { get; set; }

    /// <summary>Optional legacy bank code; the run is rejected when it differs from the company profile.</summary>
    public string? ExpectedBankModule { get; set; }
}

public sealed class ImportRunResult
{
    public long? HistoryId { get; set; }
    public string Environment { get; set; } = string.Empty;
    public string Company { get; set; } = string.Empty;
    public string CompanyDisplayName { get; set; } = string.Empty;
    public string BankModule { get; set; } = string.Empty;
    public string BankDisplayName { get; set; } = string.Empty;
    public string RefCurrencyCode { get; set; } = string.Empty;
    public ValidFromPolicy ValidFromPolicy { get; set; }
    public ImportMode Mode { get; set; }
    public DateOnly? From { get; set; }
    public DateOnly? To { get; set; }
    public bool DryRun { get; set; }
    public ImportTrigger Trigger { get; set; }
    public string? User { get; set; }
    public DateTime StartedAtUtc { get; set; }
    public long DurationMs { get; set; }
    public ImportRunStatus Status { get; set; }
    public ImportFailureKind FailureKind { get; set; }
    public string? Message { get; set; }
    public List<ImportRateLine> Rates { get; set; } = new();
    public List<string> MissingCurrencies { get; set; } = new();
    public List<ImportDateResult> Dates { get; set; } = new();
    public int TotalRates { get; set; }
    public int SuccessfulRates { get; set; }
    public int FailedRates { get; set; }

    /// <summary>Rates IFS already had for that date (409 / FND_RECORD_EXIST); not overwritten and not an error.</summary>
    public int AlreadyExistingRates { get; set; }
}

public sealed class ImportRateLine
{
    public string Currency { get; set; } = string.Empty;
    public DateOnly RateDate { get; set; }
    public DateOnly ValidFrom { get; set; }

    /// <summary>Rate as published by the bank, for <see cref="BankUnit"/> units of the currency.</summary>
    public decimal BankRate { get; set; }
    public decimal BankUnit { get; set; }

    /// <summary>Rate sent to IFS, for <see cref="ConvFactor"/> units of the currency.</summary>
    public decimal Rate { get; set; }
    public decimal ConvFactor { get; set; }
    public int Round { get; set; }
}

public sealed class ImportDateResult
{
    public DateOnly ValidFrom { get; set; }
    public int Total { get; set; }
    public int Successful { get; set; }
    public int Failed { get; set; }

    /// <summary>Currencies IFS already had for this date (not overwritten).</summary>
    public int AlreadyExisting { get; set; }
    public List<string> AlreadyExistingCurrencies { get; set; } = new();

    /// <summary>Real errors only (existing rates are reported in <see cref="AlreadyExistingCurrencies"/>).</summary>
    public List<CurrencyRatesImportError> Errors { get; set; } = new();
    public List<string> Messages { get; set; } = new();
    public string? Error { get; set; }
}

public sealed class ImportHistoryEntry
{
    public long Id { get; set; }
    public DateTime StartedAtUtc { get; set; }
    public long DurationMs { get; set; }
    public ImportTrigger Trigger { get; set; }
    public string? User { get; set; }
    public string Environment { get; set; } = string.Empty;
    public string Company { get; set; } = string.Empty;
    public string BankModule { get; set; } = string.Empty;
    public ImportMode Mode { get; set; }
    public DateOnly? From { get; set; }
    public DateOnly? To { get; set; }
    public ImportRunStatus Status { get; set; }
    public ImportFailureKind FailureKind { get; set; }
    public int TotalRates { get; set; }
    public int SuccessfulRates { get; set; }
    public int FailedRates { get; set; }
    public int AlreadyExistingRates { get; set; }
    public List<string> ValidFromDates { get; set; } = new();
    public List<string> MissingCurrencies { get; set; } = new();
    public string? Message { get; set; }
}
