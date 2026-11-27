using System.Globalization;
using System.Text;

namespace MultiCountryFxImporter.Tests.Fakes;

/// <summary>BNR XML in the format served by curs.bnr.ro (shape copied from the live feed, 2026-11-27).</summary>
public static class BnrSamples
{
    public const string Current = """
        <?xml version="1.0" encoding="utf-8"?>
        <DataSet xmlns="https://www.bnr.ro/xsd" xmlns:xsi="https://www.w3.org/2001/XMLSchema-instance" xsi:schemaLocation="https://curs.bnr.ro/xsd/nbrfxrates.xsd"><Header><Publisher>National Bank of Romania</Publisher><PublishingDate>2026-11-27</PublishingDate><MessageType>DR</MessageType></Header><Body><Subject>Reference rates</Subject><OrigCurrency>RON</OrigCurrency><Cube date="2026-11-27"><Rate currency="EUR">5.3434</Rate><Rate currency="HUF" multiplier="100">1.4442</Rate><Rate currency="JPY" multiplier="100">3.0555</Rate><Rate currency="USD">4.8743</Rate><Rate currency="XAU">576.5133</Rate></Cube></Body></DataSet>
        """;

    /// <summary>Multi-day feed (10-day / yearly file shape) with one EUR + USD rate per given date.</summary>
    public static string Days(params DateOnly[] dates)
    {
        var builder = new StringBuilder();
        builder.Append("""<?xml version="1.0" encoding="utf-8"?><DataSet xmlns="https://www.bnr.ro/xsd"><Header><Publisher>National Bank of Romania</Publisher></Header><Body><OrigCurrency>RON</OrigCurrency>""");
        foreach (var date in dates.OrderByDescending(date => date))
        {
            var day = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var eur = (5m + date.Day / 1000m).ToString(CultureInfo.InvariantCulture);
            builder.Append($"""<Cube date="{day}"><Rate currency="EUR">{eur}</Rate><Rate currency="USD">4.8000</Rate></Cube>""");
        }

        builder.Append("</Body></DataSet>");
        return builder.ToString();
    }

    /// <summary>Weekdays between two dates (inclusive), as BNR publishes them (no holiday calendar).</summary>
    public static DateOnly[] Weekdays(DateOnly from, DateOnly to)
    {
        var result = new List<DateOnly>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            if (day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            {
                result.Add(day);
            }
        }

        return result.ToArray();
    }
}
