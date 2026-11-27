using System.Globalization;
using System.Xml.Linq;
using MultiCountryFxImporter.Core.Interfaces;
using MultiCountryFxImporter.Core.Models;

namespace MultiCountryFxImporter.Infrastructure;

/// <summary>
/// Banca Națională a României reference rates (RON based, direct quotation).
/// Feeds: nbrfxrates.xml (latest), nbrfxrates10days.xml (last 10 sessions), files/xml/years/nbrfxrates{yyyy}.xml (full year).
/// </summary>
public sealed class BnrImporter : IBankCurrencyImporter
{
    private const string BaseCurrency = "RON";
    private const string CurrentPath = "nbrfxrates.xml";
    private const string TenDaysPath = "nbrfxrates10days.xml";
    private const string YearPathFormat = "files/xml/years/nbrfxrates{0}.xml";

    // The 10-day feed holds 10 banking sessions, i.e. roughly two calendar weeks.
    private static readonly TimeSpan TenDaysFeedWindow = TimeSpan.FromDays(12);

    private readonly HttpClient _httpClient;

    public BnrImporter(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public BankModuleDefinition ModuleDefinition { get; } = new()
    {
        Code = BankModuleCatalog.BnrCode,
        DisplayName = "Banca Națională a României",
        DefaultRefCurrencyCode = BaseCurrency,
        // BNR always publishes 4 decimals.
        RateDecimals = 4,
        PublicationTime = new TimeOnly(13, 0),
        PublicationTimeZoneId = "Europe/Bucharest"
    };

    public Task<BankAvailability> ProbeAsync(CancellationToken cancellationToken)
        => BankProbe.RunAsync(ModuleDefinition, async token =>
        {
            using var response = await _httpClient.GetAsync(CurrentPath, token);
            response.EnsureSuccessStatusCode();
            var content = await response.Content.ReadAsStringAsync(token);
            var rates = string.IsNullOrWhiteSpace(content) ? Array.Empty<FxRate>() : ParseRates(content);
            return rates.Count == 0 ? (DateOnly?)null : DateOnly.FromDateTime(rates.Max(rate => rate.Date));
        }, cancellationToken);

    public async Task<IEnumerable<FxRate>> ImportAsync(
        DateTime? startDate = null,
        DateTime? endDate = null,
        string? currencyNames = null)
    {
        var currencyFilter = ParseCurrencyFilter(currencyNames);

        if (!startDate.HasValue && !endDate.HasValue)
        {
            var current = await LoadRatesAsync(CurrentPath);
            return ApplyCurrencyFilter(current, currencyFilter);
        }

        var start = (startDate ?? endDate!.Value).Date;
        var end = (endDate ?? startDate!.Value).Date;
        if (end < start)
        {
            (start, end) = (end, start);
        }

        var rates = await LoadRangeAsync(start, end);
        var inRange = rates.Where(rate => rate.Date.Date >= start && rate.Date.Date <= end);
        return ApplyCurrencyFilter(inRange, currencyFilter);
    }

    private async Task<IReadOnlyList<FxRate>> LoadRangeAsync(DateTime start, DateTime end)
    {
        var today = DateTime.Today;
        if (start >= today - TenDaysFeedWindow)
        {
            var recent = await LoadRatesAsync(TenDaysPath);
            if (recent.Count > 0 && recent.Min(rate => rate.Date) <= start)
            {
                return recent;
            }
        }

        var lastYear = Math.Min(end.Year, today.Year);
        var result = new List<FxRate>();
        for (var year = start.Year; year <= lastYear; year++)
        {
            var path = string.Format(CultureInfo.InvariantCulture, YearPathFormat, year);
            result.AddRange(await LoadRatesAsync(path));
        }

        return result;
    }

    private async Task<IReadOnlyList<FxRate>> LoadRatesAsync(string path)
    {
        using var response = await _httpClient.GetAsync(path);
        var content = await response.Content.ReadAsStringAsync();
        response.EnsureSuccessStatusCode();

        WriteXmlSnapshot(path, content);
        if (string.IsNullOrWhiteSpace(content))
        {
            return Array.Empty<FxRate>();
        }

        return ParseRates(content);
    }

    internal static IReadOnlyList<FxRate> ParseRates(string xml)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Parse(xml);
        }
        catch (System.Xml.XmlException ex)
        {
            throw new FormatException("BNR response is not valid XML (the feed URL may have changed).", ex);
        }

        var root = doc.Root;
        if (root is null || root.Name.LocalName != "DataSet")
        {
            throw new FormatException($"BNR response has unexpected root element '{root?.Name.LocalName}'.");
        }

        var origCurrency = doc.Descendants()
            .FirstOrDefault(node => node.Name.LocalName == "OrigCurrency")?.Value.Trim();
        if (!string.IsNullOrEmpty(origCurrency) &&
            !string.Equals(origCurrency, BaseCurrency, StringComparison.OrdinalIgnoreCase))
        {
            throw new FormatException($"BNR response uses unexpected base currency '{origCurrency}'.");
        }

        var rates = new List<FxRate>();
        foreach (var cube in doc.Descendants().Where(node => node.Name.LocalName == "Cube"))
        {
            var dateRaw = cube.Attribute("date")?.Value;
            if (!DateTime.TryParseExact(dateRaw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                continue;
            }

            foreach (var rateNode in cube.Elements().Where(node => node.Name.LocalName == "Rate"))
            {
                var currency = rateNode.Attribute("currency")?.Value?.Trim();
                if (string.IsNullOrEmpty(currency))
                {
                    continue;
                }

                if (!decimal.TryParse(rateNode.Value.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var rate) ||
                    rate <= 0)
                {
                    continue;
                }

                var multiplierRaw = rateNode.Attribute("multiplier")?.Value?.Trim();
                var multiplier = 1m;
                if (!string.IsNullOrEmpty(multiplierRaw) &&
                    (!decimal.TryParse(multiplierRaw, NumberStyles.Number, CultureInfo.InvariantCulture, out multiplier) ||
                     multiplier <= 0))
                {
                    continue;
                }

                rates.Add(new FxRate
                {
                    Date = date,
                    Bank = BankModuleCatalog.BnrCode,
                    Currency = currency.ToUpperInvariant(),
                    RateUnit = multiplier,
                    Rate = rate
                });
            }
        }

        return rates;
    }

    private static HashSet<string>? ParseCurrencyFilter(string? currencyNames)
    {
        if (string.IsNullOrWhiteSpace(currencyNames))
        {
            return null;
        }

        var set = currencyNames
            .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return set.Count == 0 ? null : set;
    }

    private static IReadOnlyList<FxRate> ApplyCurrencyFilter(IEnumerable<FxRate> rates, HashSet<string>? filter)
        => filter is null
            ? rates.ToList()
            : rates.Where(rate => filter.Contains(rate.Currency)).ToList();

    private static void WriteXmlSnapshot(string path, string content)
    {
        var logsDirectory = Path.Combine(AppContext.BaseDirectory, "logs");
        Directory.CreateDirectory(logsDirectory);

        var feed = Path.GetFileNameWithoutExtension(path);
        var fileName = $"bnr-response-{feed}-{DateTime.UtcNow:yyyyMMdd-HHmmss}.xml";
        File.WriteAllText(Path.Combine(logsDirectory, fileName), content);
    }
}
