using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MultiCountryFxImporter.Core.Interfaces;
using MultiCountryFxImporter.Core.Models;

namespace MultiCountryFxImporter.Api.Controllers;

/// <summary>
/// IFS environments with their CurrencyRates API connection, managed in the application and stored in
/// the importer database (importer.db). Secrets are write-only: they are encrypted on save and never returned.
/// </summary>
[ApiController]
[Route("api/ifs-environments")]
[Authorize(Roles = "Admin,PowerAdmin")]
public partial class IfsEnvironmentsController : ControllerBase
{
    private readonly IImportConfigStore _configStore;
    private readonly ISecretProtector _secretProtector;
    private readonly ICurrencyRatesApiClient _apiClient;
    private readonly ILogger<IfsEnvironmentsController> _logger;

    public IfsEnvironmentsController(
        IImportConfigStore configStore,
        ISecretProtector secretProtector,
        ICurrencyRatesApiClient apiClient,
        ILogger<IfsEnvironmentsController> logger)
    {
        _configStore = configStore;
        _secretProtector = secretProtector;
        _apiClient = apiClient;
        _logger = logger;
    }

    [HttpGet]
    public async Task<ActionResult<IfsEnvironmentsResponse>> Get(CancellationToken cancellationToken)
        => Ok(ToResponse(await _configStore.ReadAsync(cancellationToken)));

    [HttpPut]
    public async Task<IActionResult> Put([FromBody] List<IfsEnvironmentUpdate> environments, CancellationToken cancellationToken)
    {
        var current = await _configStore.ReadAsync(cancellationToken);
        var errors = Validate(environments, current);
        if (errors.Count > 0)
        {
            return BadRequest(new { errors });
        }

        var definitions = environments.Select(update => ToDefinition(update, current)).ToList();
        var saved = await _configStore.SaveEnvironmentsAsync(definitions, cancellationToken);
        // Never log secret values; only which environments got a new or cleared secret.
        _logger.LogInformation(
            "IFS environments saved by {User}: {Environments}; secret changed for: {SecretChanges}.",
            User.Identity?.Name,
            string.Join(", ", definitions.Select(env => $"{env.Code} ({env.Connection.AuthType})")),
            string.Join(", ", environments
                .Where(env => !string.IsNullOrEmpty(env.Connection?.Secret) || env.Connection?.ClearSecret == true)
                .Select(env => env.Code.Trim().ToUpperInvariant())));
        return Ok(ToResponse(saved));
    }

    /// <summary>Checks the saved connection by reading the currency list of a company.</summary>
    [HttpPost("{code}/test")]
    public async Task<ActionResult<IfsConnectionTestResult>> Test(string code, [FromQuery] string? company, CancellationToken cancellationToken)
    {
        var config = await _configStore.ReadAsync(cancellationToken);
        var environment = config.FindEnvironment(code, includeDisabled: true);
        if (environment is null)
        {
            return NotFound(new { message = $"Environment '{code}' is not saved yet." });
        }

        var probeCompany = !string.IsNullOrWhiteSpace(company)
            ? company.Trim().ToUpperInvariant()
            : config.CompanyProfiles
                .Where(profile => profile.Enabled)
                .FirstOrDefault(profile => profile.Environments.Count == 0 ||
                                           profile.Environments.Any(env => string.Equals(env, environment.Code, StringComparison.OrdinalIgnoreCase)))
                ?.Company;
        if (probeCompany is null)
        {
            return BadRequest(new { message = "No company to test with: add a company profile for this environment or pass ?company=." });
        }

        var stopwatch = Stopwatch.StartNew();
        try
        {
            var currencies = await _apiClient.GetCompanyCurrenciesAsync(environment.Code, probeCompany, cancellationToken);
            return Ok(new IfsConnectionTestResult(true, stopwatch.ElapsedMilliseconds, probeCompany, currencies.Count,
                $"Connected: {currencies.Count} currencies for {probeCompany}."));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return Ok(new IfsConnectionTestResult(false, stopwatch.ElapsedMilliseconds, probeCompany, null, ex.Message));
        }
    }

    private IfsEnvironmentDefinition ToDefinition(IfsEnvironmentUpdate update, WorkerScheduleFile current)
    {
        var code = update.Code.Trim().ToUpperInvariant();
        var existingSecret = current.FindEnvironment(code, includeDisabled: true)?.Connection.ProtectedSecret;
        var connection = update.Connection ?? new IfsConnectionUpdate();

        string? protectedSecret;
        if (!string.IsNullOrEmpty(connection.Secret))
        {
            protectedSecret = _secretProtector.Protect(connection.Secret);
        }
        else if (connection.ClearSecret || connection.AuthType == IfsAuthType.None)
        {
            protectedSecret = null;
        }
        else
        {
            protectedSecret = existingSecret;
        }

        return new IfsEnvironmentDefinition
        {
            Code = code,
            DisplayName = update.DisplayName ?? string.Empty,
            Description = update.Description,
            IsProduction = update.IsProduction,
            IsDefault = update.IsDefault,
            Enabled = update.Enabled,
            Connection = new IfsConnectionSettings
            {
                BaseUrl = connection.BaseUrl,
                RemoteEnvironment = connection.RemoteEnvironment,
                TimeoutSeconds = connection.TimeoutSeconds,
                AuthType = connection.AuthType,
                ApiKeyHeader = connection.AuthType == IfsAuthType.ApiKey ? connection.ApiKeyHeader : null,
                Username = connection.AuthType == IfsAuthType.Basic ? connection.Username : null,
                TokenUrl = connection.AuthType == IfsAuthType.OAuth2ClientCredentials ? connection.TokenUrl : null,
                ClientId = connection.AuthType == IfsAuthType.OAuth2ClientCredentials ? connection.ClientId : null,
                Scope = connection.AuthType == IfsAuthType.OAuth2ClientCredentials ? connection.Scope : null,
                ProtectedSecret = protectedSecret
            }
        };
    }

    internal static IfsEnvironmentsResponse ToResponse(WorkerScheduleFile file)
        => new(
            file.IfsEnvironments.Select(env => new IfsEnvironmentView(
                env.Code,
                env.DisplayName,
                env.Description,
                env.IsProduction,
                env.IsDefault,
                env.Enabled,
                new IfsConnectionView(
                    env.Connection.BaseUrl,
                    env.Connection.RemoteEnvironment,
                    env.Connection.TimeoutSeconds,
                    env.Connection.AuthType,
                    env.Connection.ApiKeyHeader,
                    env.Connection.Username,
                    env.Connection.TokenUrl,
                    env.Connection.ClientId,
                    env.Connection.Scope,
                    !string.IsNullOrEmpty(env.Connection.ProtectedSecret)))).ToList(),
            file.EnvironmentsMigratedFromSettings,
            file.IfsEnvironments.ToDictionary(
                env => env.Code,
                env => new IfsEnvironmentUsage(
                    file.WorkerSchedule.Environments
                        .Where(entry => string.Equals(entry.Environment, env.Code, StringComparison.OrdinalIgnoreCase))
                        .Select(entry => $"{entry.Company} {entry.RunAtLocalTime}")
                        .ToList(),
                    file.CompanyProfiles
                        .Where(profile => profile.Environments.Any(code => string.Equals(code, env.Code, StringComparison.OrdinalIgnoreCase)))
                        .Select(profile => profile.Company)
                        .ToList()),
                StringComparer.OrdinalIgnoreCase));

    internal static List<string> Validate(IReadOnlyList<IfsEnvironmentUpdate> environments, WorkerScheduleFile current)
    {
        var errors = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var env in environments)
        {
            var code = env.Code?.Trim() ?? string.Empty;
            if (code.Length == 0)
            {
                errors.Add("Environment code is required.");
                continue;
            }

            if (!CodeRegex().IsMatch(code))
            {
                errors.Add($"Environment code '{code}' may contain only letters, digits, '-' and '_' (max 30 characters).");
            }

            if (!seen.Add(code))
            {
                errors.Add($"Environment '{code}' is defined more than once.");
            }

            ValidateConnection(code, env.Connection ?? new IfsConnectionUpdate(), current, errors);
        }

        if (!environments.Any(env => env.Enabled))
        {
            errors.Add("At least one environment must be enabled.");
        }

        if (environments.Count(env => env.Enabled && env.IsDefault) > 1)
        {
            errors.Add("Only one environment can be the default.");
        }

        if (environments.Any(env => env.IsDefault && !env.Enabled))
        {
            errors.Add("The default environment must be enabled.");
        }

        IfsEnvironmentUpdate? Find(string code)
            => environments.FirstOrDefault(env => string.Equals(env.Code?.Trim(), code, StringComparison.OrdinalIgnoreCase));

        foreach (var entry in current.WorkerSchedule.Environments)
        {
            var env = Find(entry.Environment);
            if (env is null)
            {
                errors.Add($"Environment '{entry.Environment}' is used by the worker schedule ({entry.Company} {entry.RunAtLocalTime}); remove the schedule entry first.");
            }
            else if (!env.Enabled)
            {
                errors.Add($"Environment '{entry.Environment}' cannot be disabled: it is used by the worker schedule ({entry.Company} {entry.RunAtLocalTime}).");
            }
        }

        foreach (var profile in current.CompanyProfiles)
        {
            foreach (var code in profile.Environments.Where(code => Find(code) is null))
            {
                errors.Add($"Environment '{code}' is allowed for company '{profile.Company}'; remove it from the company first.");
            }
        }

        return errors.Distinct().ToList();
    }

    private static void ValidateConnection(string code, IfsConnectionUpdate connection, WorkerScheduleFile current, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(connection.BaseUrl))
        {
            errors.Add($"Environment '{code}': CurrencyRates API base URL is required.");
        }
        else if (!IsHttpUrl(connection.BaseUrl))
        {
            errors.Add($"Environment '{code}': base URL '{connection.BaseUrl}' must be an absolute http(s) URL.");
        }

        if (!string.IsNullOrWhiteSpace(connection.RemoteEnvironment) && !CodeRegex().IsMatch(connection.RemoteEnvironment.Trim()))
        {
            errors.Add($"Environment '{code}': remote environment name may contain only letters, digits, '-' and '_'.");
        }

        if (connection.TimeoutSeconds is < 5 or > 600)
        {
            errors.Add($"Environment '{code}': timeout must be between 5 and 600 seconds.");
        }

        var hasSecret = !string.IsNullOrEmpty(connection.Secret) ||
                        (!connection.ClearSecret && !string.IsNullOrEmpty(current.FindEnvironment(code, includeDisabled: true)?.Connection.ProtectedSecret));

        switch (connection.AuthType)
        {
            case IfsAuthType.None:
                break;
            case IfsAuthType.ApiKey:
                if (!string.IsNullOrWhiteSpace(connection.ApiKeyHeader) && !HeaderRegex().IsMatch(connection.ApiKeyHeader.Trim()))
                {
                    errors.Add($"Environment '{code}': API key header name '{connection.ApiKeyHeader}' is not a valid header name.");
                }
                break;
            case IfsAuthType.Basic:
                if (string.IsNullOrWhiteSpace(connection.Username))
                {
                    errors.Add($"Environment '{code}': username is required for Basic authentication.");
                }
                break;
            case IfsAuthType.Bearer:
                break;
            case IfsAuthType.OAuth2ClientCredentials:
                if (string.IsNullOrWhiteSpace(connection.TokenUrl) || !IsHttpUrl(connection.TokenUrl))
                {
                    errors.Add($"Environment '{code}': OAuth2 token URL must be an absolute http(s) URL.");
                }
                if (string.IsNullOrWhiteSpace(connection.ClientId))
                {
                    errors.Add($"Environment '{code}': OAuth2 client ID is required.");
                }
                break;
            default:
                errors.Add($"Environment '{code}': unsupported authentication type.");
                break;
        }

        if (connection.AuthType != IfsAuthType.None && !hasSecret)
        {
            errors.Add($"Environment '{code}': a secret is required for {connection.AuthType} authentication.");
        }
    }

    private static bool IsHttpUrl(string value)
        => Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    [GeneratedRegex("^[A-Za-z0-9_-]{1,30}$")]
    private static partial Regex CodeRegex();

    [GeneratedRegex("^[A-Za-z0-9!#$%&'*+.^_`|~-]{1,100}$")]
    private static partial Regex HeaderRegex();
}

public sealed class IfsEnvironmentUpdate
{
    public string Code { get; set; } = string.Empty;
    public string? DisplayName { get; set; }
    public string? Description { get; set; }
    public bool IsProduction { get; set; }
    public bool IsDefault { get; set; }
    public bool Enabled { get; set; } = true;
    public IfsConnectionUpdate? Connection { get; set; }
}

public sealed class IfsConnectionUpdate
{
    public string? BaseUrl { get; set; }
    public string? RemoteEnvironment { get; set; }
    public int TimeoutSeconds { get; set; } = 60;
    public IfsAuthType AuthType { get; set; } = IfsAuthType.None;
    public string? ApiKeyHeader { get; set; }
    public string? Username { get; set; }
    public string? TokenUrl { get; set; }
    public string? ClientId { get; set; }
    public string? Scope { get; set; }

    /// <summary>New secret; empty keeps the stored one.</summary>
    public string? Secret { get; set; }

    /// <summary>Removes the stored secret.</summary>
    public bool ClearSecret { get; set; }
}

public sealed record IfsEnvironmentsResponse(
    IReadOnlyList<IfsEnvironmentView> Environments,
    bool MigratedFromSettings,
    IReadOnlyDictionary<string, IfsEnvironmentUsage> Usage);

public sealed record IfsEnvironmentView(
    string Code,
    string DisplayName,
    string? Description,
    bool IsProduction,
    bool IsDefault,
    bool Enabled,
    IfsConnectionView Connection);

public sealed record IfsConnectionView(
    string? BaseUrl,
    string? RemoteEnvironment,
    int TimeoutSeconds,
    IfsAuthType AuthType,
    string? ApiKeyHeader,
    string? Username,
    string? TokenUrl,
    string? ClientId,
    string? Scope,
    bool HasSecret);

public sealed record IfsEnvironmentUsage(IReadOnlyList<string> Schedule, IReadOnlyList<string> Companies);

public sealed record IfsConnectionTestResult(bool Success, long LatencyMs, string Company, int? CurrencyCount, string Message);
