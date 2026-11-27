namespace MultiCountryFxImporter.Core.Models;

/// <summary>
/// Import configuration of one IFS company. Every company uses exactly one bank module;
/// manual imports and scheduled imports both read the bank and the IFS parameters from here.
/// Rates are always sent to IFS with the bank's rate date as ValidFrom (no date shifting):
/// IFS applies its own accounting rules for which rate is used on which date.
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

    /// <summary>IFS environments the company may be imported into. Empty means all environments.</summary>
    public List<string> Environments { get; set; } = new();

    public bool Enabled { get; set; } = true;
}
