using MultiCountryFxImporter.Core.Models;
using MultiCountryFxImporter.Infrastructure;
using MultiCountryFxImporter.Tests.Fakes;

namespace MultiCountryFxImporter.Tests;

public class ImportConfigStoreTests
{
    private const string LegacySchedule = """
        {
          "workerSchedule": {
            "environments": [
              { "environment": "TEST", "company": "KFT", "bankModule": "MNB", "runAtLocalTime": "12:05:00" },
              { "environment": "SZKOL", "company": "kft", "runAtLocalTime": "12:07:00" },
              { "environment": "TEST", "company": "SRL", "bankModule": "bnr", "runAtLocalTime": "12:30:00" },
              { "environment": "TEST", "company": "OLD", "runAtLocalTime": "13:00:00" }
            ]
          }
        }
        """;

    [Fact]
    public async Task MissingFile_ReturnsEmptyConfiguration()
    {
        using var dir = new TempDirectory();
        var store = new ImportConfigStore(dir.Combine("worker-schedule.json"));

        var file = await store.ReadAsync(CancellationToken.None);

        Assert.Empty(file.CompanyProfiles);
        Assert.Empty(file.WorkerSchedule.Environments);
        Assert.False(file.ProfilesMigratedFromLegacy);
    }

    [Fact]
    public async Task LegacySchedule_IsMigratedToProfiles()
    {
        using var dir = new TempDirectory();
        var path = dir.Combine("worker-schedule.json");
        await File.WriteAllTextAsync(path, LegacySchedule);

        var file = await new ImportConfigStore(path).ReadAsync(CancellationToken.None);

        Assert.True(file.ProfilesMigratedFromLegacy);
        Assert.Equal(new[] { "KFT", "OLD", "SRL" }, file.CompanyProfiles.Select(profile => profile.Company));
        Assert.Equal("MNB", file.CompanyProfiles.Single(profile => profile.Company == "KFT").BankModule);
        Assert.Equal("BNR", file.CompanyProfiles.Single(profile => profile.Company == "SRL").BankModule);
        // A missing bankModule meant MNB in the old format.
        Assert.Equal("MNB", file.CompanyProfiles.Single(profile => profile.Company == "OLD").BankModule);
        Assert.All(file.CompanyProfiles, profile => Assert.Empty(profile.Environments));
    }

    [Fact]
    public async Task SaveSchedule_PersistsMigratedProfiles_DropsLegacyBank_AndKeepsBackup()
    {
        using var dir = new TempDirectory();
        var path = dir.Combine("worker-schedule.json");
        await File.WriteAllTextAsync(path, LegacySchedule);
        var store = new ImportConfigStore(path);
        var current = await store.ReadAsync(CancellationToken.None);

        await store.SaveScheduleAsync(current.WorkerSchedule, CancellationToken.None);

        Assert.Equal(LegacySchedule, await File.ReadAllTextAsync(path + ".bak"));
        var json = await File.ReadAllTextAsync(path);
        Assert.Contains("\"companyProfiles\"", json);
        Assert.DoesNotContain("profilesMigratedFromLegacy", json);
        using (var document = System.Text.Json.JsonDocument.Parse(json))
        {
            foreach (var entry in document.RootElement.GetProperty("workerSchedule").GetProperty("environments").EnumerateArray())
            {
                Assert.False(entry.TryGetProperty("bankModule", out _), "schedule entries must not keep the legacy bankModule");
            }
        }

        var reloaded = await store.ReadAsync(CancellationToken.None);
        Assert.False(reloaded.ProfilesMigratedFromLegacy);
        Assert.Equal(3, reloaded.CompanyProfiles.Count);
        Assert.All(reloaded.WorkerSchedule.Environments, entry => Assert.Null(entry.BankModule));
        Assert.Equal("KFT", reloaded.WorkerSchedule.Environments[1].Company); // normalised to upper case
    }

    [Fact]
    public async Task SaveProfiles_KeepsScheduleAndWritesEnumsAsText()
    {
        using var dir = new TempDirectory();
        var path = dir.Combine("worker-schedule.json");
        await File.WriteAllTextAsync(path, LegacySchedule);
        var store = new ImportConfigStore(path);

        await store.SaveProfilesAsync(new[]
        {
            new CompanyImportProfile
            {
                Company = " srl ",
                BankModule = "bnr",
                RefCurrencyCode = " ",
                Environments = new List<string> { "TEST", "test", " " }
            }
        }, CancellationToken.None);

        var json = await File.ReadAllTextAsync(path);
        Assert.Contains("\"bankModule\": \"BNR\"", json);

        var file = await store.ReadAsync(CancellationToken.None);
        var profile = Assert.Single(file.CompanyProfiles);
        Assert.Equal("SRL", profile.Company);
        Assert.Equal("BNR", profile.BankModule);
        Assert.Null(profile.RefCurrencyCode);
        Assert.Equal(new[] { "TEST" }, profile.Environments);
        Assert.Equal(4, file.WorkerSchedule.Environments.Count);
    }

    [Fact]
    public void SeedFromSettings_DeduplicatesAndMarksProductionAndDefault()
    {
        var seed = ImportConfigStore.SeedFromSettings(new[] { "PROD", "TEST", "SZKOL", "PROD", "test", " " }, "test");

        Assert.Equal(new[] { "PROD", "TEST", "SZKOL" }, seed.Select(env => env.Code));
        Assert.True(seed.Single(env => env.Code == "PROD").IsProduction);
        Assert.Equal("TEST", seed.Single(env => env.IsDefault).Code);
        Assert.All(seed, env => Assert.True(env.Enabled));
    }

    [Fact]
    public void SeedFromSettings_WithoutListUsesDefaultEnvironment()
    {
        var seed = ImportConfigStore.SeedFromSettings(Array.Empty<string>(), "TEST");
        Assert.Equal("TEST", Assert.Single(seed).Code);
    }

    [Fact]
    public async Task EnvironmentsFromSettings_AreImportedAndPersistedOnce()
    {
        using var dir = new TempDirectory();
        var path = dir.Combine("worker-schedule.json");
        await File.WriteAllTextAsync(path, LegacySchedule);
        var store = new ImportConfigStore(path, ImportConfigStore.SeedFromSettings(new[] { "PROD", "TEST", "SZKOL" }, "TEST"));

        var before = await store.ReadAsync(CancellationToken.None);
        Assert.True(before.EnvironmentsMigratedFromSettings);
        Assert.Equal(3, before.IfsEnvironments.Count);

        Assert.True(await store.PersistMigrationsAsync(CancellationToken.None));
        Assert.False(await store.PersistMigrationsAsync(CancellationToken.None));

        var json = await File.ReadAllTextAsync(path);
        Assert.Contains("\"ifsEnvironments\"", json);
        Assert.Contains("\"companyProfiles\"", json);

        // Once stored, the file wins over the settings seed.
        var other = new ImportConfigStore(path, ImportConfigStore.SeedFromSettings(new[] { "QA" }, "QA"));
        var after = await other.ReadAsync(CancellationToken.None);
        Assert.False(after.EnvironmentsMigratedFromSettings);
        Assert.Equal(new[] { "PROD", "TEST", "SZKOL" }, after.IfsEnvironments.Select(env => env.Code));
        Assert.Equal("TEST", after.GetDefaultEnvironment()!.Code);
    }

    [Fact]
    public async Task SaveEnvironments_NormalisesCodesAndKeepsSingleDefault()
    {
        using var dir = new TempDirectory();
        var store = new ImportConfigStore(dir.Combine("worker-schedule.json"));

        var file = await store.SaveEnvironmentsAsync(new[]
        {
            new IfsEnvironmentDefinition { Code = " prod ", IsProduction = true, IsDefault = true, Enabled = false },
            new IfsEnvironmentDefinition { Code = "test", DisplayName = " Test env ", IsDefault = true },
            new IfsEnvironmentDefinition { Code = "dev", IsDefault = true }
        }, CancellationToken.None);

        Assert.Equal(new[] { "PROD", "TEST", "DEV" }, file.IfsEnvironments.Select(env => env.Code));
        Assert.Equal("Test env", file.IfsEnvironments[1].DisplayName);
        Assert.Equal("DEV", file.IfsEnvironments[2].DisplayName);
        Assert.Equal(new[] { "TEST" }, file.IfsEnvironments.Where(env => env.IsDefault).Select(env => env.Code));
        Assert.Null(file.FindEnvironment("PROD"));
        Assert.NotNull(file.FindEnvironment("prod", includeDisabled: true));
    }

    [Fact]
    public async Task InvalidJson_ThrowsInsteadOfReturningEmptyConfig()
    {
        // Returning an empty config here would let the next save wipe the schedule.
        using var dir = new TempDirectory();
        var path = dir.Combine("worker-schedule.json");
        await File.WriteAllTextAsync(path, "{ not json");

        await Assert.ThrowsAsync<InvalidOperationException>(() => new ImportConfigStore(path).ReadAsync(CancellationToken.None));
    }
}

public class SqliteImportHistoryStoreTests
{
    private static ImportRunResult Run(string company, string environment, ImportRunStatus status, DateOnly? validFrom = null)
        => new()
        {
            Company = company,
            Environment = environment,
            BankModule = company == "SRL" ? "BNR" : "MNB",
            Mode = ImportMode.Current,
            Trigger = ImportTrigger.Scheduler,
            User = "worker",
            StartedAtUtc = DateTime.UtcNow,
            Status = status,
            TotalRates = 3,
            SuccessfulRates = status == ImportRunStatus.Success ? 3 : 0,
            FailedRates = status == ImportRunStatus.Success ? 0 : 3,
            MissingCurrencies = new List<string> { "XYZ" },
            Dates = validFrom is null ? new() : new() { new ImportDateResult { ValidFrom = validFrom.Value, Total = 3 } },
            Message = "msg"
        };

    [Fact]
    public async Task AddAndQuery_RoundTripsAndFilters()
    {
        using var dir = new TempDirectory();
        var store = new SqliteImportHistoryStore(dir.Combine("import-history.db"));

        await store.AddAsync(Run("KFT", "TEST", ImportRunStatus.Failed), CancellationToken.None);
        await store.AddAsync(Run("KFT", "TEST", ImportRunStatus.Success, new DateOnly(2026, 11, 27)), CancellationToken.None);
        await store.AddAsync(Run("KFT", "PROD", ImportRunStatus.Success), CancellationToken.None);
        var srlId = await store.AddAsync(Run("SRL", "TEST", ImportRunStatus.Success, new DateOnly(2026, 11, 28)), CancellationToken.None);

        var recent = await store.GetRecentAsync(null, 2, CancellationToken.None);
        Assert.Equal(2, recent.Count);
        Assert.Equal(srlId, recent[0].Id);

        var srl = Assert.Single(await store.GetRecentAsync("srl", 10, CancellationToken.None));
        Assert.Equal("BNR", srl.BankModule);
        Assert.Equal(ImportTrigger.Scheduler, srl.Trigger);
        Assert.Equal(new[] { "2026-11-28" }, srl.ValidFromDates);
        Assert.Equal(new[] { "XYZ" }, srl.MissingCurrencies);

        var latest = await store.GetLatestPerCompanyAsync(CancellationToken.None);
        Assert.Equal(3, latest.Count);
        Assert.Equal(ImportRunStatus.Success, latest.Single(run => run.Company == "KFT" && run.Environment == "TEST").Status);
    }

    [Fact]
    public async Task TwoStoreInstancesOnSameFile_ShareHistory()
    {
        // API and Worker each open their own store on the same database file.
        using var dir = new TempDirectory();
        var path = dir.Combine("import-history.db");
        var api = new SqliteImportHistoryStore(path);
        var worker = new SqliteImportHistoryStore(path);

        await worker.AddAsync(Run("SRL", "TEST", ImportRunStatus.Success), CancellationToken.None);
        await api.AddAsync(Run("KFT", "TEST", ImportRunStatus.Success), CancellationToken.None);

        Assert.Equal(2, (await api.GetRecentAsync(null, 10, CancellationToken.None)).Count);
    }
}

public class SqliteWorkerRunStateStoreTests
{
    [Fact]
    public async Task LegacyFiles_AreImportedOnceAndCollapsedPerEnvironmentAndCompany()
    {
        using var dir = new TempDirectory();
        await File.WriteAllTextAsync(dir.Combine("worker-run-state.json"), """
            { "entries": [
              { "environment": "test", "company": "kft", "bankModule": "MNB", "lastRunDate": "2026-11-26" },
              { "environment": "TEST", "company": "KFT", "bankModule": "ECB", "lastRunDate": "2026-11-27" },
              { "environment": "SZKOL", "company": "KFT", "bankModule": "MNB", "lastRunDate": "2026-11-25" }
            ] }
            """);
        var store = new SqliteWorkerRunStateStore(dir.Combine("importer.db"), dir.Combine("missing.json"), dir.Combine("worker-run-state.json"));

        var state = await store.ReadAsync(CancellationToken.None);

        Assert.Equal(2, state.Count);
        Assert.Equal(new DateOnly(2026, 11, 27), state[SqliteWorkerRunStateStore.BuildKey("TEST", "KFT")]);
        Assert.Equal(new DateOnly(2026, 11, 25), state["szkol|kft"]);

        // The legacy file is not read again once the state lives in the database.
        await File.WriteAllTextAsync(dir.Combine("worker-run-state.json"), """{ "entries": [ { "environment": "PROD", "company": "X", "lastRunDate": "2026-01-01" } ] }""");
        Assert.Equal(2, (await store.ReadAsync(CancellationToken.None)).Count);
    }

    [Fact]
    public async Task Write_ReplacesState()
    {
        using var dir = new TempDirectory();
        var store = new SqliteWorkerRunStateStore(dir.Combine("importer.db"));
        await store.WriteAsync(new Dictionary<string, DateOnly> { ["TEST|KFT"] = new DateOnly(2026, 11, 26) }, CancellationToken.None);

        await store.WriteAsync(new Dictionary<string, DateOnly> { [SqliteWorkerRunStateStore.BuildKey("test", "srl")] = new DateOnly(2026, 11, 27) }, CancellationToken.None);

        var state = await new SqliteWorkerRunStateStore(dir.Combine("importer.db")).ReadAsync(CancellationToken.None);
        Assert.Equal(new DateOnly(2026, 11, 27), Assert.Single(state).Value);
        Assert.True(state.ContainsKey("TEST|SRL"));
    }
}

public class SqliteImportConfigStoreTests
{
    private const string LegacyJson = """
        {
          "ifsEnvironments": [
            { "code": "PROD", "isProduction": true, "connection": { "baseUrl": "http://bridge:5144/", "authType": "Bearer", "protectedSecret": "CfDJ8-encrypted" } },
            { "code": "TEST", "isDefault": true }
          ],
          "companyProfiles": [
            { "company": "KFT", "bankModule": "MNB", "defaultDirectCurrencyRateRound": 4, "environments": ["PROD", "TEST"] },
            { "company": "SRL", "bankModule": "BNR", "validFromPolicy": "NextDay", "refCurrencyCode": "RON", "environments": ["TEST"] }
          ],
          "workerSchedule": { "environments": [
            { "environment": "TEST", "company": "KFT", "runAtLocalTime": "12:05:00" },
            { "environment": "TEST", "company": "SRL", "runAtLocalTime": "12:10:00" }
          ] }
        }
        """;

    private static SqliteImportConfigStore ApiStore(TempDirectory dir, string? defaultBaseUrl = "http://legacy:5144/")
        => new(dir.Combine("importer.db"), dir.Combine("worker-schedule.json"),
            ImportConfigStore.SeedFromSettings(new[] { "PROD", "TEST", "SZKOL" }, "TEST"), defaultBaseUrl, allowInitialize: true);

    [Fact]
    public async Task FirstStart_ImportsLegacyJsonIntoDatabase()
    {
        using var dir = new TempDirectory();
        await File.WriteAllTextAsync(dir.Combine("worker-schedule.json"), LegacyJson);
        var store = ApiStore(dir);

        Assert.True(await store.PersistMigrationsAsync(CancellationToken.None));
        Assert.False(await store.PersistMigrationsAsync(CancellationToken.None));

        var file = await store.ReadAsync(CancellationToken.None);
        Assert.Equal(new[] { "PROD", "TEST" }, file.IfsEnvironments.Select(env => env.Code));
        Assert.Equal("CfDJ8-encrypted", file.IfsEnvironments[0].Connection.ProtectedSecret);
        Assert.Equal(IfsAuthType.Bearer, file.IfsEnvironments[0].Connection.AuthType);
        Assert.Equal("http://legacy:5144/", file.IfsEnvironments[1].Connection.BaseUrl); // filled from appsettings
        Assert.Equal("TEST", file.GetDefaultEnvironment()!.Code);
        var srl = file.CompanyProfiles.Single(profile => profile.Company == "SRL");
        Assert.Equal("RON", srl.RefCurrencyCode);
        Assert.Null(srl.DefaultDirectCurrencyRateRound);
        Assert.Equal(new[] { "TEST" }, srl.Environments);
        Assert.Equal(4, file.CompanyProfiles.Single(profile => profile.Company == "KFT").DefaultDirectCurrencyRateRound);
        Assert.Equal(new[] { "KFT", "SRL" }, file.WorkerSchedule.Environments.Select(entry => entry.Company));

        // The JSON file is no longer used after the import.
        await File.WriteAllTextAsync(dir.Combine("worker-schedule.json"), """{ "workerSchedule": { "environments": [] } }""");
        Assert.Equal(2, (await ApiStore(dir).ReadAsync(CancellationToken.None)).WorkerSchedule.Environments.Count);
    }

    [Fact]
    public async Task DatabaseFromEarlierVersion_DropsValidFromPolicyColumn()
    {
        using var dir = new TempDirectory();
        var path = dir.Combine("importer.db");
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}"))
        {
            await connection.OpenAsync();
            await using var create = connection.CreateCommand();
            create.CommandText = """
                CREATE TABLE config_meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO config_meta VALUES ('config_initialized', 'earlier version');
                CREATE TABLE company_profiles (company TEXT PRIMARY KEY COLLATE NOCASE, sort_order INTEGER NOT NULL, display_name TEXT NOT NULL,
                    bank_module TEXT NOT NULL, ref_currency_code TEXT NULL, currency_type TEXT NOT NULL, default_rate_round INTEGER NULL,
                    ctable_no TEXT NULL, valid_from_policy TEXT NOT NULL, enabled INTEGER NOT NULL);
                INSERT INTO company_profiles VALUES ('SRL', 0, 'SRL', 'BNR', NULL, '1', NULL, NULL, 'NextDay', 1);
                """;
            await create.ExecuteNonQueryAsync();
        }

        var store = new SqliteImportConfigStore(path, allowInitialize: true);
        Assert.Equal("SRL", Assert.Single((await store.ReadAsync(CancellationToken.None)).CompanyProfiles).Company);

        await store.SaveProfilesAsync(new[] { new CompanyImportProfile { Company = "SRL", BankModule = "BNR" }, new CompanyImportProfile { Company = "KFT", BankModule = "MNB" } }, CancellationToken.None);
        Assert.Equal(2, (await store.ReadAsync(CancellationToken.None)).CompanyProfiles.Count);
    }

    [Fact]
    public async Task WithoutLegacyFile_SeedsEnvironmentsFromSettings()
    {
        using var dir = new TempDirectory();
        var file = await ApiStore(dir).ReadAsync(CancellationToken.None);

        Assert.Equal(new[] { "PROD", "TEST", "SZKOL" }, file.IfsEnvironments.Select(env => env.Code));
        Assert.All(file.IfsEnvironments, env => Assert.Equal("http://legacy:5144/", env.Connection.BaseUrl));
        Assert.Empty(file.CompanyProfiles);
    }

    [Fact]
    public async Task Worker_ReadsLegacyJsonWithoutInitialisingTheDatabase()
    {
        using var dir = new TempDirectory();
        await File.WriteAllTextAsync(dir.Combine("worker-schedule.json"), LegacyJson);
        var worker = new SqliteImportConfigStore(dir.Combine("importer.db"), dir.Combine("worker-schedule.json"), allowInitialize: false);

        var beforeApi = await worker.ReadAsync(CancellationToken.None);
        Assert.Equal(2, beforeApi.WorkerSchedule.Environments.Count);
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.SaveScheduleAsync(new WorkerScheduleOptions(), CancellationToken.None));

        // The API initialises; the worker then sees the database, including later changes.
        var api = ApiStore(dir);
        await api.PersistMigrationsAsync(CancellationToken.None);
        await api.SaveScheduleAsync(new WorkerScheduleOptions
        {
            Environments = new() { new() { Environment = "PROD", Company = "KFT", RunAtLocalTime = "12:10:00" } }
        }, CancellationToken.None);

        var entry = Assert.Single((await worker.ReadAsync(CancellationToken.None)).WorkerSchedule.Environments);
        Assert.Equal(("PROD", "KFT", "12:10:00"), (entry.Environment, entry.Company, entry.RunAtLocalTime));
    }

    [Fact]
    public async Task Saves_ReplaceOnlyTheirSection()
    {
        using var dir = new TempDirectory();
        await File.WriteAllTextAsync(dir.Combine("worker-schedule.json"), LegacyJson);
        var store = ApiStore(dir);

        await store.SaveProfilesAsync(new[]
        {
            new CompanyImportProfile { Company = "bel", BankModule = "ecb", Environments = new() { "prod" }, DefaultDirectCurrencyRateRound = null },
            new CompanyImportProfile { Company = "KFT", BankModule = "MNB" },
            new CompanyImportProfile { Company = "SRL", BankModule = "BNR" }
        }, CancellationToken.None);
        var environments = (await store.ReadAsync(CancellationToken.None)).IfsEnvironments;
        environments.Add(new IfsEnvironmentDefinition { Code = "qa", Connection = new IfsConnectionSettings { BaseUrl = "http://qa/", TimeoutSeconds = 30 } });
        await store.SaveEnvironmentsAsync(environments, CancellationToken.None);

        var file = await new SqliteImportConfigStore(dir.Combine("importer.db"), allowInitialize: false).ReadAsync(CancellationToken.None);
        Assert.Equal(new[] { "BEL", "KFT", "SRL" }, file.CompanyProfiles.Select(profile => profile.Company));
        Assert.Equal("ECB", file.CompanyProfiles[0].BankModule);
        Assert.Equal(new[] { "PROD" }, file.CompanyProfiles[0].Environments);
        Assert.Equal(new[] { "PROD", "TEST", "QA" }, file.IfsEnvironments.Select(env => env.Code));
        Assert.Equal(30, file.IfsEnvironments[2].Connection.TimeoutSeconds);
        Assert.Equal("CfDJ8-encrypted", file.IfsEnvironments[0].Connection.ProtectedSecret);
        Assert.Equal(2, file.WorkerSchedule.Environments.Count);
    }
}
