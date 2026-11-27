namespace MultiCountryFxImporter.Infrastructure;

public sealed class BnrApiOptions
{
    // The legacy https://www.bnr.ro/nbrfxrates.xml URLs redirect to the BNR home page since the site rebuild;
    // the XML feeds are served from curs.bnr.ro.
    public string BaseUrl { get; set; } = "https://curs.bnr.ro/";
}
