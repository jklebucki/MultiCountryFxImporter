using System.Text.Json.Serialization;

namespace MultiCountryFxImporter.Core.Models;

/// <summary>
/// How the bank rate date maps to the IFS "valid from" date.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ValidFromPolicy
{
    /// <summary>Rate published on day D is valid in IFS from D.</summary>
    SameDay,

    /// <summary>Rate published on day D is valid in IFS from the next weekday after D.</summary>
    NextBankingDay
}

/// <summary>
/// Import configuration of one IFS company. Every company uses exactly one bank module;
/// manual imports and scheduled imports both read the bank and the IFS parameters from here.
/// </summary>
public sealed class CompanyImportProfile
{
    public string Company { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;

    public string BankModule { get; set; } = string.Empty;

    /// <summary>Overrides the bank's reference currency (MNB=HUF, ECB=EUR, BNR=RON) when set.</summary>
    public string? RefCurrencyCode { get; set; }

    public string CurrencyType { get; set; } = "1";

    /// <summary>Used when IFS does not return DecimalsInRate for a currency.</summary>
    public int DefaultDirectCurrencyRateRound { get; set; } = 2;

    /// <summary>Overrides the IFS currency table number (defaults to the bank module code) when set.</summary>
    public string? CTableNo { get; set; }

    public ValidFromPolicy ValidFromPolicy { get; set; } = ValidFromPolicy.SameDay;

    /// <summary>IFS environments the company may be imported into. Empty means all environments.</summary>
    public List<string> Environments { get; set; } = new();

    public bool Enabled { get; set; } = true;
}
