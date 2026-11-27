using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using MultiCountryFxImporter.Api;
using MultiCountryFxImporter.Api.Controllers;
using MultiCountryFxImporter.Core.Models;
using MultiCountryFxImporter.Infrastructure;
using MultiCountryFxImporter.Tests.Fakes;

namespace MultiCountryFxImporter.Tests;

public class CurrencyRatesApiOptionsTests
{
    [Fact]
    public void Environments_AreDeduplicatedAndMatchedCaseInsensitively()
    {
        // The configuration binder used to produce PROD,TEST,SZKOL,PROD,TEST,SZKOL.
        var options = new CurrencyRatesApiOptions { AvailableEnvironments = new[] { "PROD", "TEST", "SZKOL", "PROD", "test", " " } };

        Assert.Equal(new[] { "PROD", "TEST", "SZKOL" }, options.GetEnvironments());
        Assert.Equal("TEST", options.FindEnvironment(" test "));
        Assert.Null(options.FindEnvironment("QA"));
        Assert.Null(options.FindEnvironment(null));
    }

    [Fact]
    public void NoConfiguredEnvironments_FallsBackToDefault()
    {
        var options = new CurrencyRatesApiOptions { DefaultIfsEnvironment = "TEST" };
        Assert.Equal(new[] { "TEST" }, options.GetEnvironments());
    }
}

public class ControllerValidationTests
{
    private readonly FakeConfigStore _config = new();
    private readonly IOptions<CurrencyRatesApiOptions> _apiOptions =
        Options.Create(new CurrencyRatesApiOptions { AvailableEnvironments = new[] { "PROD", "TEST", "SZKOL" } });

    public ControllerValidationTests()
    {
        _config.File.CompanyProfiles.Add(new CompanyImportProfile { Company = "KFT", BankModule = "MNB" });
        _config.File.CompanyProfiles.Add(new CompanyImportProfile { Company = "SRL", BankModule = "BNR", Environments = new() { "TEST" } });
        _config.File.CompanyProfiles.Add(new CompanyImportProfile { Company = "OFF", BankModule = "ECB", Enabled = false });
        _config.File.WorkerSchedule.Environments.Add(new WorkerScheduleEntry { Environment = "TEST", Company = "KFT", RunAtLocalTime = "12:05:00" });
    }

    private static CurrencyImporterResolver Resolver()
        => new(new[] { new FakeImporter("MNB"), new FakeImporter("ECB"), new FakeImporter("BNR") });

    private static List<string> Errors(IActionResult result)
    {
        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        var errors = badRequest.Value!.GetType().GetProperty("errors")!.GetValue(badRequest.Value);
        return Assert.IsAssignableFrom<IEnumerable<string>>(errors).ToList();
    }

    [Fact]
    public async Task CompanyProfiles_InvalidInput_ReportsEveryProblem()
    {
        var controller = new CompanyProfilesController(_config, Resolver(), _apiOptions);

        var result = await controller.Put(new List<CompanyImportProfile>
        {
            new() { Company = "SRL", BankModule = "XXX", CurrencyType = "1", RefCurrencyCode = "LEU1", Environments = new() { "QA" } },
            new() { Company = "srl", BankModule = "BNR", CurrencyType = "", DefaultDirectCurrencyRateRound = 11 },
            new() { Company = "", BankModule = "BNR" }
        }, CancellationToken.None);

        var errors = Errors(result);
        Assert.Contains(errors, error => error.Contains("bank 'XXX' is not supported"));
        Assert.Contains(errors, error => error.Contains("3-letter ISO code"));
        Assert.Contains(errors, error => error.Contains("environment 'QA' is not configured"));
        Assert.Contains(errors, error => error.Contains("defined more than once"));
        Assert.Contains(errors, error => error.Contains("currency type is required"));
        Assert.Contains(errors, error => error.Contains("rounding must be between 0 and 10"));
        Assert.Contains(errors, error => error.Contains("Company code is required"));
        // KFT is scheduled, so it cannot be removed.
        Assert.Contains(errors, error => error.Contains("'KFT' is used in the worker schedule"));
        Assert.Equal(3, _config.File.CompanyProfiles.Count);
    }

    [Fact]
    public async Task CompanyProfiles_ValidInput_IsSaved()
    {
        var controller = new CompanyProfilesController(_config, Resolver(), _apiOptions);

        var result = await controller.Put(new List<CompanyImportProfile>
        {
            new() { Company = "KFT", BankModule = "MNB" },
            new() { Company = "SRL", BankModule = "BNR", RefCurrencyCode = "RON", ValidFromPolicy = ValidFromPolicy.NextDay, Environments = new() { "test" } }
        }, CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal(ValidFromPolicy.NextDay, _config.File.CompanyProfiles.Single(profile => profile.Company == "SRL").ValidFromPolicy);
    }

    [Fact]
    public async Task WorkerSchedule_RejectsUnknownDisabledAndDisallowedCompanies()
    {
        var controller = new WorkerScheduleController(_config, _apiOptions);

        var result = await controller.Put(new WorkerScheduleFile
        {
            WorkerSchedule = new WorkerScheduleOptions
            {
                Environments = new()
                {
                    new() { Environment = "PROD", Company = "SRL", RunAtLocalTime = "12:30:00" },
                    new() { Environment = "TEST", Company = "NEW", RunAtLocalTime = "12:30:00" },
                    new() { Environment = "TEST", Company = "OFF", RunAtLocalTime = "12:30:00" },
                    new() { Environment = "QA", Company = "KFT", RunAtLocalTime = "12:30:00" },
                    new() { Environment = "TEST", Company = "KFT", RunAtLocalTime = "25:99" },
                    new() { Environment = "test", Company = "kft", RunAtLocalTime = "12:00:00" }
                }
            }
        }, CancellationToken.None);

        var errors = Errors(result);
        Assert.Contains(errors, error => error.Contains("'SRL' is not enabled for environment 'PROD'"));
        Assert.Contains(errors, error => error.Contains("'NEW' has no import profile"));
        Assert.Contains(errors, error => error.Contains("'OFF' is disabled"));
        Assert.Contains(errors, error => error.Contains("Environment 'QA' is not configured"));
        Assert.Contains(errors, error => error.Contains("RunAtLocalTime '25:99' is invalid"));
        Assert.Contains(errors, error => error.Contains("scheduled more than once"));
    }

    [Fact]
    public async Task WorkerSchedule_ValidEntries_AreSavedWithCanonicalNames()
    {
        var controller = new WorkerScheduleController(_config, _apiOptions);

        var result = await controller.Put(new WorkerScheduleFile
        {
            WorkerSchedule = new WorkerScheduleOptions
            {
                Environments = new() { new() { Environment = "test", Company = "srl", RunAtLocalTime = "12:30:00" } }
            }
        }, CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        var entry = Assert.Single(_config.File.WorkerSchedule.Environments);
        Assert.Equal("TEST", entry.Environment);
        Assert.Equal("SRL", entry.Company);
    }

    [Fact]
    public async Task Imports_UnknownEnvironment_IsRejectedBeforeImport()
    {
        var history = new FakeHistoryStore();
        var service = new ThrowingImportService();
        var controller = new ImportsController(service, history, _apiOptions)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var result = await controller.Run(new ManualImportRequest { Environment = "QA", Company = "KFT" }, CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    private sealed class ThrowingImportService : Core.Interfaces.ICurrencyRatesImportService
    {
        public Task<ImportRunResult> RunAsync(ImportRunRequest request, CancellationToken cancellationToken)
            => throw new InvalidOperationException("must not be called");
    }
}
