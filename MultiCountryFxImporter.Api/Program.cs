using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.EntityFrameworkCore;
using MultiCountryFxImporter.Api;
using MultiCountryFxImporter.Api.Data;
using MultiCountryFxImporter.Api.Models;
using MultiCountryFxImporter.Api.Services;
using MultiCountryFxImporter.Api.Services.Email;
using MultiCountryFxImporter.Core.Interfaces;
using MultiCountryFxImporter.Infrastructure;
using MultiCountryFxImporter.MnbClient;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
// Learn more about configuring Swagger/OpenAPI at https://aka.ms/aspnetcore/swashbuckle
builder.Services
    .AddControllersWithViews()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
    });
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.UseInlineDefinitionsForEnums();
});
builder.Services.AddScoped<MnbImporter>();
builder.Services.AddScoped<MNBArfolyamServiceSoapClient>();
builder.Services.Configure<CurrencyRatesApiOptions>(builder.Configuration.GetSection("CurrencyRatesApi"));
builder.Services.Configure<WorkerScheduleConfigOptions>(builder.Configuration.GetSection("WorkerScheduleConfig"));
builder.Services.Configure<LogViewerOptions>(builder.Configuration.GetSection("LogViewer"));
builder.Services.Configure<EcbApiOptions>(builder.Configuration.GetSection("EcbApi"));
builder.Services.Configure<BnrApiOptions>(builder.Configuration.GetSection("BnrApi"));
builder.Services.Configure<SmtpOptions>(builder.Configuration.GetSection("Smtp"));

var scheduleConfig = builder.Configuration.GetSection("WorkerScheduleConfig").Get<WorkerScheduleConfigOptions>()
    ?? new WorkerScheduleConfigOptions();
var schedulePath = scheduleConfig.Path ?? "worker-schedule.json";
var scheduleFullPath = Path.IsPathRooted(schedulePath)
    ? schedulePath
    : Path.Combine(builder.Environment.ContentRootPath, schedulePath);
scheduleFullPath = Path.GetFullPath(scheduleFullPath);
var scheduleDirectory = Path.GetDirectoryName(scheduleFullPath) ?? builder.Environment.ContentRootPath;
var authDbPath = Path.Combine(scheduleDirectory, "auth.db");
var importHistoryDbPath = Path.Combine(scheduleDirectory, "import-history.db");

// Key ring for the sign-in cookies and Identity tokens, next to auth.db. Without it the keys live in memory only
// (the service account has no home directory), so every restart signs everybody out. Keep it when redeploying.
var authKeysDirectory = Path.Combine(scheduleDirectory, "auth-keys");
if (OperatingSystem.IsWindows())
{
    Directory.CreateDirectory(authKeysDirectory);
}
else
{
    Directory.CreateDirectory(authKeysDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
}
var dataProtection = builder.Services.AddDataProtection()
    .SetApplicationName("MultiCountryFxImporter.Api")
    .PersistKeysToFileSystem(new DirectoryInfo(authKeysDirectory));
if (OperatingSystem.IsWindows())
{
    dataProtection.ProtectKeysWithDpapi();
}

builder.Services.AddMemoryCache();
var legacyApiOptions = builder.Configuration.GetSection("CurrencyRatesApi").Get<CurrencyRatesApiOptions>() ?? new CurrencyRatesApiOptions();
var environmentSeed = ImportConfigStore.SeedFromSettings(legacyApiOptions.AvailableEnvironments, legacyApiOptions.DefaultIfsEnvironment);
// Import configuration lives in importer.db (SQLite, shared with the Worker); on first start the legacy
// worker-schedule.json and the appsettings environments are imported into it.
var importerDbPath = Path.Combine(scheduleDirectory, ImporterDatabase.FileName);
builder.Services.AddSingleton<IImportConfigStore>(_ => new SqliteImportConfigStore(
    importerDbPath, scheduleFullPath, environmentSeed, legacyApiOptions.BaseUrl, allowInitialize: true));
// Key ring for the IFS environment secrets, shared with the Worker (keep it when redeploying).
builder.Services.AddSingleton<ISecretProtector>(_ => new DataProtectionSecretProtector(Path.Combine(scheduleDirectory, "keys")));
builder.Services.AddSingleton<IfsAccessTokenCache>();
builder.Services.AddSingleton<IImportHistoryStore>(_ => new SqliteImportHistoryStore(importHistoryDbPath));
builder.Services.AddSingleton<BankStatusService>();

// E-mail: SMTP settings and the daily report (Admin → E-mail), stored in importer.db; the SMTP password is encrypted
// with the same key ring as the IFS secrets. The Worker writes a heartbeat there that the report checks.
builder.Services.AddSingleton<IEmailNotificationSettingsStore>(_ => new SqliteEmailNotificationSettingsStore(importerDbPath));
builder.Services.AddSingleton<IWorkerHeartbeatStore>(_ => new SqliteWorkerHeartbeatStore(importerDbPath));
builder.Services.AddSingleton<SmtpMailer>();
builder.Services.AddSingleton<DailyReportBuilder>();
builder.Services.AddSingleton<DailyReportService>();
builder.Services.AddHostedService<DailyReportScheduler>();

builder.Services.AddDbContext<ApplicationDbContext>(options =>
{
    options.UseSqlite($"Data Source={authDbPath}");
});

builder.Services.AddIdentity<IdentityUser, IdentityRole>(options =>
    {
        options.User.RequireUniqueEmail = true;
        options.SignIn.RequireConfirmedAccount = false;
    })
    .AddEntityFrameworkStores<ApplicationDbContext>()
    .AddDefaultTokenProviders();

builder.Services.ConfigureApplicationCookie(options =>
{
    options.LoginPath = "/account/login";
    options.AccessDeniedPath = "/account/access-denied";
    options.SlidingExpiration = true;
    options.Events = new CookieAuthenticationEvents
    {
        OnRedirectToLogin = context =>
        {
            if (context.Request.Path.StartsWithSegments("/api"))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            }

            context.Response.Redirect(context.RedirectUri);
            return Task.CompletedTask;
        },
        OnRedirectToAccessDenied = context =>
        {
            if (context.Request.Path.StartsWithSegments("/api"))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            }

            context.Response.Redirect(context.RedirectUri);
            return Task.CompletedTask;
        }
    };
});

builder.Services.Configure<DataProtectionTokenProviderOptions>(options =>
{
    options.TokenLifespan = TimeSpan.FromHours(2);
});

builder.Services.AddTransient<IEmailSender, SmtpEmailSender>();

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
builder.Services.AddScoped<IBankCurrencyImporter>(serviceProvider => serviceProvider.GetRequiredService<MnbImporter>());
builder.Services.AddScoped<IBankCurrencyImporter>(serviceProvider => serviceProvider.GetRequiredService<EcbImporter>());
builder.Services.AddScoped<IBankCurrencyImporter>(serviceProvider => serviceProvider.GetRequiredService<BnrImporter>());
builder.Services.AddScoped<ICurrencyImporterResolver, CurrencyImporterResolver>();
builder.Services.AddScoped<ICurrencyRatesImportService, CurrencyRatesImportService>();
builder.Services.AddScoped<ICompanyCurrencyCheckService, CompanyCurrencyCheckService>();
builder.Services.AddScoped<ICurrencyImporter>(serviceProvider => serviceProvider.GetRequiredService<ICurrencyImporterResolver>().Resolve(null));

var app = builder.Build();

// Configure the HTTP request pipeline.
app.UseSwagger();
app.UseSwaggerUI();

app.UseHttpsRedirection();

// favicon.svg / favicon.ico / apple-touch-icon.png from wwwroot; served before authentication on purpose.
app.UseStaticFiles();

app.UseRouting();
app.UseAuthentication();
app.Use(async (context, next) =>
{
    if (context.User?.Identity?.IsAuthenticated == true)
    {
        var mustReset = context.User.HasClaim(claim => claim.Type == "pwd_reset_required" && claim.Value == "true");
        if (mustReset)
        {
            var path = context.Request.Path;
            if (path.StartsWithSegments("/account/change-password") ||
                path.StartsWithSegments("/account/logout") ||
                path.StartsWithSegments("/account/access-denied"))
            {
                await next();
                return;
            }

            if (path.StartsWithSegments("/api"))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsync("Password reset required.");
                return;
            }

            context.Response.Redirect("/account/change-password");
            return;
        }
    }

    await next();
});
app.UseAuthorization();

app.MapControllers();
app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

using (var scope = app.Services.CreateScope())
{
    await IdentitySeed.EnsureMigratedAsync(scope.ServiceProvider);
    await IdentitySeed.EnsureRolesAndAdminAsync(scope.ServiceProvider);

    // One-time import of legacy settings (IFS environments from appsettings, company profiles from the old schedule).
    var startupLogger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Startup");
    try
    {
        if (await scope.ServiceProvider.GetRequiredService<IImportConfigStore>().PersistMigrationsAsync(CancellationToken.None))
        {
            startupLogger.LogInformation("Imported the import configuration from {Json} into {Database}; the JSON file is no longer used.", scheduleFullPath, importerDbPath);
        }
    }
    catch (Exception ex)
    {
        startupLogger.LogError(ex, "Could not import the configuration from {Json} into {Database}.", scheduleFullPath, importerDbPath);
    }
}

app.Run();
