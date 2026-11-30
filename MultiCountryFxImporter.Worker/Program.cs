using MultiCountryFxImporter.MnbClient;
using MultiCountryFxImporter.Worker;
using MultiCountryFxImporter.Infrastructure;
using MultiCountryFxImporter.Core.Interfaces;
using Serilog;

var builder = Host.CreateApplicationBuilder(args);

var scheduleConfig = builder.Configuration.GetSection("WorkerScheduleConfig").Get<WorkerScheduleConfigOptions>()
    ?? new WorkerScheduleConfigOptions();
var schedulePath = Path.GetFullPath(Path.IsPathRooted(scheduleConfig.Path)
    ? scheduleConfig.Path
    : Path.Combine(builder.Environment.ContentRootPath, scheduleConfig.Path));
var scheduleDirectory = Path.GetDirectoryName(schedulePath) ?? builder.Environment.ContentRootPath;

builder.Services.AddSerilog((_, configuration) =>
{
    configuration
        .ReadFrom.Configuration(builder.Configuration)
        .WriteTo.File(
            "logs/worker-.log",
            rollingInterval: RollingInterval.Day,
            retainedFileTimeLimit: TimeSpan.FromDays(90))
        .WriteTo.Console();
});

builder.Services.Configure<WorkerOptions>(builder.Configuration.GetSection("Worker"));
builder.Services.Configure<CurrencyRatesApiOptions>(builder.Configuration.GetSection("CurrencyRatesApi"));
builder.Services.Configure<EcbApiOptions>(builder.Configuration.GetSection("EcbApi"));
builder.Services.Configure<BnrApiOptions>(builder.Configuration.GetSection("BnrApi"));

var apiOptions = builder.Configuration.GetSection("CurrencyRatesApi").Get<CurrencyRatesApiOptions>() ?? new CurrencyRatesApiOptions();
var ecbOptions = builder.Configuration.GetSection("EcbApi").Get<EcbApiOptions>() ?? new EcbApiOptions();
var bnrOptions = builder.Configuration.GetSection("BnrApi").Get<BnrApiOptions>() ?? new BnrApiOptions();
builder.Services.AddHttpClient<ICurrencyRatesApiClient, CurrencyRatesApiClient>(client =>
{
    if (!string.IsNullOrWhiteSpace(apiOptions.BaseUrl))
    {
        client.BaseAddress = new Uri(apiOptions.BaseUrl);
    }
});
builder.Services.AddHttpClient<EcbImporter>(client =>
{
    if (!string.IsNullOrWhiteSpace(ecbOptions.BaseUrl))
    {
        client.BaseAddress = new Uri(ecbOptions.BaseUrl);
    }
});
builder.Services.AddHttpClient<BnrImporter>(client =>
{
    if (!string.IsNullOrWhiteSpace(bnrOptions.BaseUrl))
    {
        client.BaseAddress = new Uri(bnrOptions.BaseUrl);
    }
});

// Configuration and run state live in importer.db (SQLite, shared with the API). The API imports the legacy
// worker-schedule.json on its first start; until then the worker reads that file read-only.
var importerDbPath = Path.Combine(scheduleDirectory, ImporterDatabase.FileName);
builder.Services.AddSingleton<IImportConfigStore>(_ => new SqliteImportConfigStore(importerDbPath, schedulePath, allowInitialize: false));
builder.Services.AddSingleton<IWorkerHeartbeatStore>(_ => new SqliteWorkerHeartbeatStore(importerDbPath));
builder.Services.AddSingleton<IWorkerRunStateStore>(_ => new SqliteWorkerRunStateStore(
    importerDbPath,
    Path.Combine(builder.Environment.ContentRootPath, "worker-run-state.json"),
    Path.Combine(scheduleDirectory, "worker-run-state.json")));
// Key ring for the IFS environment secrets, shared with the API (keep it when redeploying).
builder.Services.AddSingleton<ISecretProtector>(_ => new DataProtectionSecretProtector(Path.Combine(scheduleDirectory, "keys")));
builder.Services.AddSingleton<IfsAccessTokenCache>();
builder.Services.AddSingleton<IImportHistoryStore>(_ => new SqliteImportHistoryStore(Path.Combine(scheduleDirectory, "import-history.db")));
builder.Services.AddHostedService<Worker>();
builder.Services.AddScoped<MnbImporter>();
builder.Services.AddScoped<MNBArfolyamServiceSoapClient>();
builder.Services.AddScoped<IBankCurrencyImporter>(serviceProvider => serviceProvider.GetRequiredService<MnbImporter>());
builder.Services.AddScoped<IBankCurrencyImporter>(serviceProvider => serviceProvider.GetRequiredService<EcbImporter>());
builder.Services.AddScoped<IBankCurrencyImporter>(serviceProvider => serviceProvider.GetRequiredService<BnrImporter>());
builder.Services.AddScoped<ICurrencyImporterResolver, CurrencyImporterResolver>();
builder.Services.AddScoped<ICurrencyRatesImportService, CurrencyRatesImportService>();

var host = builder.Build();
host.Run();
