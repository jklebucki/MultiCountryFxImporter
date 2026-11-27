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

    /// <summary>
    /// Rate published on day D is valid in IFS from the next calendar day D+1 (and stays valid until the next
    /// publication takes over), so Friday's rate covers Saturday–Monday. Romanian rule: Codul fiscal art. 290 (2)
    /// with Norme metodologice pct. 35 (1) – the rate communicated by BNR on the previous day applies to the
    /// operations of the following day.
    /// </summary>
    NextDay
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

    /// <summary>
    /// Decimals used when IFS does not return DecimalsInRate for a currency. Empty = the bank default
    /// (<see cref="BankModuleDefinition.RateDecimals"/>: MNB 2, ECB 5, BNR 4).
    /// </summary>
    public int? DefaultDirectCurrencyRateRound { get; set; }

    /// <summary>Overrides the IFS currency table number (defaults to the bank module code) when set.</summary>
    public string? CTableNo { get; set; }

    public ValidFromPolicy ValidFromPolicy { get; set; } = ValidFromPolicy.SameDay;

    /// <summary>IFS environments the company may be imported into. Empty means all environments.</summary>
    public List<string> Environments { get; set; } = new();

    public bool Enabled { get; set; } = true;
}
