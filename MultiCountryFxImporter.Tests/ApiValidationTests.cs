using Microsoft.AspNetCore.Mvc;
using MultiCountryFxImporter.Api.Controllers;
using MultiCountryFxImporter.Core.Models;
using MultiCountryFxImporter.Infrastructure;
using MultiCountryFxImporter.Tests.Fakes;

namespace MultiCountryFxImporter.Tests;

public class ControllerValidationTests
{
    private readonly FakeConfigStore _config = new();

    public ControllerValidationTests()
    {
        _config.File.IfsEnvironments = FakeConfigStore.StandardEnvironments();
        _config.File.IfsEnvironments.Add(new IfsEnvironmentDefinition { Code = "OLDENV", Enabled = false });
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
        var controller = new CompanyProfilesController(_config, Resolver());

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
        var controller = new CompanyProfilesController(_config, Resolver());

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
        var controller = new WorkerScheduleController(_config);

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
        var controller = new WorkerScheduleController(_config);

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
    public async Task WorkerSchedule_RejectsDisabledEnvironment()
    {
        var controller = new WorkerScheduleController(_config);

        var result = await controller.Put(new WorkerScheduleFile
        {
            WorkerSchedule = new WorkerScheduleOptions
            {
                Environments = new() { new() { Environment = "oldenv", Company = "KFT", RunAtLocalTime = "12:00:00" } }
            }
        }, CancellationToken.None);

        Assert.Contains(Errors(result), error => error.Contains("'OLDENV' is disabled"));
    }

    [Fact]
    public async Task Environments_InvalidInput_ReportsEveryProblem()
    {
        var controller = new IfsEnvironmentsController(_config);

        var result = await controller.Put(new List<IfsEnvironmentDefinition>
        {
            // TEST (scheduled for KFT) is disabled, PROD/SZKOL removed (SRL allows... only TEST), bad and duplicate codes
            new() { Code = "TEST", Enabled = false, IsDefault = true },
            new() { Code = "bad code!" },
            new() { Code = "QA", IsDefault = true },
            new() { Code = "qa", IsDefault = true },
            new() { Code = "" }
        }, CancellationToken.None);

        var errors = Errors(result);
        Assert.Contains(errors, error => error.Contains("'TEST' cannot be disabled: it is used by the worker schedule"));
        Assert.Contains(errors, error => error.Contains("may contain only letters"));
        Assert.Contains(errors, error => error.Contains("'qa' is defined more than once"));
        Assert.Contains(errors, error => error.Contains("Only one environment can be the default"));
        Assert.Contains(errors, error => error.Contains("default environment must be enabled"));
        Assert.Contains(errors, error => error.Contains("Environment code is required"));
        Assert.Equal(4, _config.File.IfsEnvironments.Count);
    }

    [Fact]
    public async Task Environments_CannotRemoveEnvironmentUsedByScheduleOrCompany()
    {
        var controller = new IfsEnvironmentsController(_config);

        var result = await controller.Put(new List<IfsEnvironmentDefinition>
        {
            new() { Code = "PROD", IsDefault = true }
        }, CancellationToken.None);

        var errors = Errors(result);
        Assert.Contains(errors, error => error.Contains("'TEST' is used by the worker schedule"));
        Assert.Contains(errors, error => error.Contains("'TEST' is allowed for company 'SRL'"));
    }

    [Fact]
    public async Task Environments_RequireAtLeastOneEnabled()
    {
        _config.File.WorkerSchedule.Environments.Clear();
        _config.File.CompanyProfiles.Clear();
        var controller = new IfsEnvironmentsController(_config);

        var result = await controller.Put(new List<IfsEnvironmentDefinition> { new() { Code = "TEST", Enabled = false } }, CancellationToken.None);

        Assert.Contains(Errors(result), error => error.Contains("At least one environment must be enabled"));
    }

    [Fact]
    public async Task Environments_ValidInput_IsSaved()
    {
        var controller = new IfsEnvironmentsController(_config);

        var result = await controller.Put(new List<IfsEnvironmentDefinition>
        {
            new() { Code = "PROD", IsProduction = true },
            new() { Code = "TEST", IsDefault = true },
            new() { Code = "SZKOL", Enabled = false },
            new() { Code = "QA", Description = "new test system" }
        }, CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal(new[] { "PROD", "TEST", "SZKOL", "QA" }, _config.File.IfsEnvironments.Select(env => env.Code));
    }
}
