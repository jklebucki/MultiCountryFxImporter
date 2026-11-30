using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using MultiCountryFxImporter.Api.Controllers;
using MultiCountryFxImporter.Core.Interfaces;
using MultiCountryFxImporter.Core.Models;
using MultiCountryFxImporter.Infrastructure;
using MultiCountryFxImporter.Tests.Fakes;

namespace MultiCountryFxImporter.Tests;

/// <summary>Reversible fake protector so tests can see what was stored without a key ring.</summary>
public sealed class FakeSecretProtector : ISecretProtector
{
    public string Protect(string plaintext) => "enc:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(plaintext));

    public string Unprotect(string protectedValue)
        => protectedValue.StartsWith("enc:", StringComparison.Ordinal)
            ? Encoding.UTF8.GetString(Convert.FromBase64String(protectedValue[4..]))
            : throw new CryptographicException("bad payload");
}

/// <summary>Records every request (URL, headers, body) and answers through a callback.</summary>
public sealed class RecordingHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, string, HttpResponseMessage> _respond;

    public RecordingHandler(Func<HttpRequestMessage, string, HttpResponseMessage> respond) => _respond = respond;

    public List<(string Url, string? Authorization, Dictionary<string, string> Headers, string Body)> Requests { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add((
            request.RequestUri!.ToString(),
            request.Headers.Authorization?.ToString(),
            request.Headers.ToDictionary(header => header.Key, header => string.Join(",", header.Value), StringComparer.OrdinalIgnoreCase),
            body));
        return _respond(request, body);
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

public class SecretProtectorTests
{
    [Fact]
    public void DataProtection_RoundTripsAndDoesNotStorePlaintext()
    {
        using var dir = new TempDirectory();
        var protector = new DataProtectionSecretProtector(dir.Combine("keys"));

        var protectedValue = protector.Protect("s3cret-value");

        Assert.DoesNotContain("s3cret-value", protectedValue);
        Assert.Equal("s3cret-value", protector.Unprotect(protectedValue));
        Assert.NotEmpty(Directory.GetFiles(dir.Combine("keys"), "*.xml"));
        // A second instance on the same key ring (the Worker) can decrypt it.
        Assert.Equal("s3cret-value", new DataProtectionSecretProtector(dir.Combine("keys")).Unprotect(protectedValue));
    }

    [Fact]
    public void DataProtection_OtherKeyRingCannotDecrypt()
    {
        using var dir = new TempDirectory();
        var protectedValue = new DataProtectionSecretProtector(dir.Combine("keys-a")).Protect("s3cret-value");

        Assert.ThrowsAny<CryptographicException>(() => new DataProtectionSecretProtector(dir.Combine("keys-b")).Unprotect(protectedValue));
    }
}

public class CurrencyRatesApiClientTests
{
    private readonly FakeConfigStore _config = new();
    private readonly FakeSecretProtector _protector = new();
    private readonly IfsAccessTokenCache _tokens = new();

    private IfsEnvironmentDefinition AddEnvironment(string code, IfsAuthType auth, string? secret = null, Action<IfsConnectionSettings>? configure = null)
    {
        var env = new IfsEnvironmentDefinition
        {
            Code = code,
            Connection = new IfsConnectionSettings
            {
                BaseUrl = $"http://{code.ToLowerInvariant()}-bridge:5144",
                AuthType = auth,
                ProtectedSecret = secret is null ? null : _protector.Protect(secret)
            }
        };
        configure?.Invoke(env.Connection);
        _config.File.IfsEnvironments.Add(env);
        return env;
    }

    private CurrencyRatesApiClient CreateClient(RecordingHandler handler, string? fallbackBaseUrl = null)
        => new(new HttpClient(handler) { BaseAddress = fallbackBaseUrl is null ? null : new Uri(fallbackBaseUrl) }, _config, _protector, _tokens);

    private static RecordingHandler OkCurrencies() => new((_, _) => RecordingHandler.Json("[{\"currencyCode\":\"EUR\",\"convFactor\":1}]"));

    [Fact]
    public async Task UsesEnvironmentBaseUrlAndRemoteEnvironmentName()
    {
        AddEnvironment("TEST", IfsAuthType.None, configure: connection => connection.RemoteEnvironment = "TEST01");
        var handler = OkCurrencies();

        var currencies = await CreateClient(handler).GetCompanyCurrenciesAsync("test", "SRL", CancellationToken.None);

        Assert.Single(currencies);
        Assert.Equal("http://test-bridge:5144/api/CurrencyRates/currency-codes/TEST01?company=SRL", handler.Requests.Single().Url);
        Assert.Null(handler.Requests.Single().Authorization);
    }

    [Fact]
    public async Task FailedCurrencyCodes_CarryTheReasonTheBridgeGave()
    {
        AddEnvironment("SZKOL", IfsAuthType.None);
        var handler = new RecordingHandler((_, _) => new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StringContent("IFS returned 401 (Unauthorized).")
        });

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            CreateClient(handler).GetCompanyCurrenciesAsync("SZKOL", "BEL", CancellationToken.None));

        Assert.Equal("CurrencyRates API returned 502: IFS returned 401 (Unauthorized).", ex.Message);
        Assert.Equal(HttpStatusCode.BadGateway, ex.StatusCode);
    }

    [Fact]
    public async Task FailedCurrencyCodes_WithoutBody_UseTheReasonPhrase()
    {
        AddEnvironment("SZKOL", IfsAuthType.None);
        var handler = new RecordingHandler((_, _) => new HttpResponseMessage(HttpStatusCode.InternalServerError));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            CreateClient(handler).GetCompanyCurrenciesAsync("SZKOL", "BEL", CancellationToken.None));

        Assert.Equal("CurrencyRates API returned 500: Internal Server Error", ex.Message);
    }

    [Fact]
    public async Task UnknownEnvironment_FallsBackToHttpClientBaseAddress()
    {
        var handler = OkCurrencies();

        await CreateClient(handler, "http://legacy:5144/").GetCompanyCurrenciesAsync("QA", "KFT", CancellationToken.None);

        Assert.Equal("http://legacy:5144/api/CurrencyRates/currency-codes/QA?company=KFT", handler.Requests.Single().Url);
    }

    [Fact]
    public async Task ApiKey_IsSentInConfiguredHeader()
    {
        AddEnvironment("PROD", IfsAuthType.ApiKey, "key-123", connection => connection.ApiKeyHeader = "X-Bridge-Key");
        var handler = OkCurrencies();

        await CreateClient(handler).GetCompanyCurrenciesAsync("PROD", "SRL", CancellationToken.None);

        Assert.Equal("key-123", handler.Requests.Single().Headers["X-Bridge-Key"]);
    }

    [Fact]
    public async Task ApiKey_DefaultHeaderName()
    {
        AddEnvironment("PROD", IfsAuthType.ApiKey, "key-123");
        var handler = OkCurrencies();

        await CreateClient(handler).GetCompanyCurrenciesAsync("PROD", "SRL", CancellationToken.None);

        Assert.Equal("key-123", handler.Requests.Single().Headers[IfsConnectionSettings.DefaultApiKeyHeader]);
    }

    [Fact]
    public async Task Basic_SendsUsernameAndPassword()
    {
        AddEnvironment("PROD", IfsAuthType.Basic, "p@ss", connection => connection.Username = "ifsapp");
        var handler = OkCurrencies();

        await CreateClient(handler).GetCompanyCurrenciesAsync("PROD", "SRL", CancellationToken.None);

        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("ifsapp:p@ss")), handler.Requests.Single().Authorization);
    }

    [Fact]
    public async Task Bearer_SendsToken()
    {
        AddEnvironment("PROD", IfsAuthType.Bearer, "tok-1");
        var handler = new RecordingHandler((_, _) => RecordingHandler.Json("{\"totalRates\":1,\"successfulRates\":1}"));

        await CreateClient(handler).ImportRatesAsync("PROD", new CurrencyRatesImportRequest { Company = "SRL" }, CancellationToken.None);

        var request = handler.Requests.Single();
        Assert.Equal("Bearer tok-1", request.Authorization);
        Assert.EndsWith("/api/CurrencyRates/import-single/PROD", request.Url);
        Assert.Contains("\"company\":\"SRL\"", request.Body);
    }

    [Fact]
    public async Task OAuth2_GetsTokenOnceAndReusesIt()
    {
        AddEnvironment("PROD", IfsAuthType.OAuth2ClientCredentials, "client-secret", connection =>
        {
            connection.TokenUrl = "https://login.example.com/token";
            connection.ClientId = "fx-importer";
            connection.Scope = "ifs.rates";
        });
        var handler = new RecordingHandler((request, _) => request.RequestUri!.Host == "login.example.com"
            ? RecordingHandler.Json("{\"access_token\":\"AT-1\",\"expires_in\":3600}")
            : RecordingHandler.Json("[]"));
        var client = CreateClient(handler);

        await client.GetCompanyCurrenciesAsync("PROD", "SRL", CancellationToken.None);
        await client.GetCompanyCurrenciesAsync("PROD", "KFT", CancellationToken.None);

        Assert.Equal(3, handler.Requests.Count);
        var tokenRequest = handler.Requests[0];
        Assert.Equal("https://login.example.com/token", tokenRequest.Url);
        Assert.Contains("grant_type=client_credentials", tokenRequest.Body);
        Assert.Contains("client_id=fx-importer", tokenRequest.Body);
        Assert.Contains("client_secret=client-secret", tokenRequest.Body);
        Assert.Contains("scope=ifs.rates", tokenRequest.Body);
        Assert.All(handler.Requests.Skip(1), request => Assert.Equal("Bearer AT-1", request.Authorization));
    }

    [Fact]
    public async Task OAuth2_Unauthorized_RefreshesTokenAndRetriesOnce()
    {
        AddEnvironment("PROD", IfsAuthType.OAuth2ClientCredentials, "client-secret", connection =>
        {
            connection.TokenUrl = "https://login.example.com/token";
            connection.ClientId = "fx-importer";
        });
        var tokenNumber = 0;
        var handler = new RecordingHandler((request, _) =>
        {
            if (request.RequestUri!.Host == "login.example.com")
            {
                tokenNumber++;
                return RecordingHandler.Json($"{{\"access_token\":\"AT-{tokenNumber}\",\"expires_in\":3600}}");
            }

            return request.Headers.Authorization!.Parameter == "AT-1"
                ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
                : RecordingHandler.Json("[]");
        });

        await CreateClient(handler).GetCompanyCurrenciesAsync("PROD", "SRL", CancellationToken.None);

        Assert.Equal(new[] { null, "Bearer AT-1", null, "Bearer AT-2" }, handler.Requests.Select(request => request.Authorization));
    }

    [Fact]
    public async Task UndecryptableSecret_GivesActionableError()
    {
        var env = AddEnvironment("PROD", IfsAuthType.Bearer);
        env.Connection.ProtectedSecret = "from-another-key-ring";

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateClient(OkCurrencies()).GetCompanyCurrenciesAsync("PROD", "SRL", CancellationToken.None));

        Assert.Contains("cannot be decrypted", ex.Message);
    }

    [Fact]
    public async Task MissingSecret_GivesActionableError()
    {
        AddEnvironment("PROD", IfsAuthType.Bearer);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateClient(OkCurrencies()).GetCompanyCurrenciesAsync("PROD", "SRL", CancellationToken.None));

        Assert.Contains("no secret is configured", ex.Message);
    }
}

public class IfsEnvironmentsControllerTests
{
    private readonly FakeConfigStore _config = new();
    private readonly FakeSecretProtector _protector = new();

    public IfsEnvironmentsControllerTests()
    {
        _config.File.IfsEnvironments = FakeConfigStore.StandardEnvironments();
        foreach (var env in _config.File.IfsEnvironments)
        {
            env.Connection.BaseUrl = "http://bridge:5144/";
        }

        _config.File.IfsEnvironments[0].Connection.AuthType = IfsAuthType.Bearer;
        _config.File.IfsEnvironments[0].Connection.ProtectedSecret = _protector.Protect("prod-token");
        _config.File.CompanyProfiles.Add(new CompanyImportProfile { Company = "KFT", BankModule = "MNB" });
        _config.File.CompanyProfiles.Add(new CompanyImportProfile { Company = "SRL", BankModule = "BNR", Environments = new() { "TEST" } });
        _config.File.WorkerSchedule.Environments.Add(new WorkerScheduleEntry { Environment = "TEST", Company = "KFT", RunAtLocalTime = "12:05:00" });
    }

    private IfsEnvironmentsController CreateController(FakeApiClient? apiClient = null)
        => new(_config, _protector, apiClient ?? new FakeApiClient(), NullLogger<IfsEnvironmentsController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

    private static IfsEnvironmentUpdate Env(string code, IfsAuthType auth = IfsAuthType.None, string? secret = null, bool isDefault = false, bool enabled = true)
        => new()
        {
            Code = code,
            IsDefault = isDefault,
            Enabled = enabled,
            Connection = new IfsConnectionUpdate { BaseUrl = "http://bridge:5144/", AuthType = auth, Secret = secret }
        };

    private static List<IfsEnvironmentUpdate> Standard(IfsEnvironmentUpdate prod)
        => new() { prod, Env("TEST", isDefault: true), Env("SZKOL") };

    private static List<string> Errors(IActionResult result)
    {
        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        var errors = badRequest.Value!.GetType().GetProperty("errors")!.GetValue(badRequest.Value);
        return Assert.IsAssignableFrom<IEnumerable<string>>(errors).ToList();
    }

    [Fact]
    public async Task Get_NeverReturnsSecrets()
    {
        var result = await CreateController().Get(CancellationToken.None);

        var body = Assert.IsType<IfsEnvironmentsResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.True(body.Environments.Single(env => env.Code == "PROD").Connection.HasSecret);
        Assert.False(body.Environments.Single(env => env.Code == "TEST").Connection.HasSecret);
        var json = System.Text.Json.JsonSerializer.Serialize(body);
        Assert.DoesNotContain("prod-token", json);
        Assert.DoesNotContain("enc:", json);
    }

    [Fact]
    public async Task Put_WithoutSecret_KeepsStoredSecret()
    {
        var result = await CreateController().Put(Standard(Env("PROD", IfsAuthType.Bearer)), CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal("prod-token", _protector.Unprotect(_config.File.IfsEnvironments[0].Connection.ProtectedSecret!));
    }

    [Fact]
    public async Task Put_WithSecret_StoresItEncrypted()
    {
        await CreateController().Put(Standard(Env("PROD", IfsAuthType.Bearer, "new-token")), CancellationToken.None);

        var stored = _config.File.IfsEnvironments[0].Connection.ProtectedSecret!;
        Assert.NotEqual("new-token", stored);
        Assert.Equal("new-token", _protector.Unprotect(stored));
    }

    [Fact]
    public async Task Put_ClearSecret_RequiresNewOneForAuthenticatedTypes()
    {
        var prod = Env("PROD", IfsAuthType.Bearer);
        prod.Connection!.ClearSecret = true;

        var errors = Errors(await CreateController().Put(Standard(prod), CancellationToken.None));

        Assert.Contains(errors, error => error.Contains("a secret is required for Bearer"));
    }

    [Fact]
    public async Task Put_SwitchToNone_DropsSecret()
    {
        await CreateController().Put(Standard(Env("PROD")), CancellationToken.None);

        Assert.Null(_config.File.IfsEnvironments[0].Connection.ProtectedSecret);
    }

    [Fact]
    public async Task Put_ValidatesConnectionFields()
    {
        var basic = Env("PROD", IfsAuthType.Basic, "pw");
        var oauth = Env("QA", IfsAuthType.OAuth2ClientCredentials, "cs");
        oauth.Connection!.TokenUrl = "not a url";
        var apiKey = Env("DEV", IfsAuthType.ApiKey);
        apiKey.Connection!.ApiKeyHeader = "bad header";
        var noUrl = Env("UAT");
        noUrl.Connection!.BaseUrl = "ftp://bridge";
        noUrl.Connection.TimeoutSeconds = 1;

        var errors = Errors(await CreateController().Put(new List<IfsEnvironmentUpdate>
        {
            basic, oauth, apiKey, noUrl, Env("TEST", isDefault: true), Env("SZKOL")
        }, CancellationToken.None));

        Assert.Contains(errors, error => error.Contains("'PROD': username is required"));
        Assert.Contains(errors, error => error.Contains("'QA': OAuth2 token URL must be"));
        Assert.Contains(errors, error => error.Contains("'QA': OAuth2 client ID is required"));
        Assert.Contains(errors, error => error.Contains("'DEV': API key header name"));
        Assert.Contains(errors, error => error.Contains("'DEV': a secret is required for ApiKey"));
        Assert.Contains(errors, error => error.Contains("'UAT': base URL 'ftp://bridge' must be an absolute http(s) URL"));
        Assert.Contains(errors, error => error.Contains("'UAT': timeout must be between 5 and 600"));
    }

    [Fact]
    public async Task Put_ProtectsScheduleAndCompanyReferences()
    {
        var errors = Errors(await CreateController().Put(new List<IfsEnvironmentUpdate>
        {
            Env("PROD", isDefault: true), Env("SZKOL", enabled: false)
        }, CancellationToken.None));

        Assert.Contains(errors, error => error.Contains("'TEST' is used by the worker schedule"));
        Assert.Contains(errors, error => error.Contains("'TEST' is allowed for company 'SRL'"));
    }

    [Fact]
    public async Task Put_ValidatesCodesAndDefaults()
    {
        var errors = Errors(await CreateController().Put(new List<IfsEnvironmentUpdate>
        {
            Env("TEST", enabled: false, isDefault: true), Env("bad code!"), Env("QA", isDefault: true), Env("qa", isDefault: true), Env("")
        }, CancellationToken.None));

        Assert.Contains(errors, error => error.Contains("'TEST' cannot be disabled: it is used by the worker schedule"));
        Assert.Contains(errors, error => error.Contains("may contain only letters"));
        Assert.Contains(errors, error => error.Contains("'qa' is defined more than once"));
        Assert.Contains(errors, error => error.Contains("Only one environment can be the default"));
        Assert.Contains(errors, error => error.Contains("default environment must be enabled"));
        Assert.Contains(errors, error => error.Contains("Environment code is required"));
    }

    [Fact]
    public async Task Test_ReportsSuccessAndFailureWithoutThrowing()
    {
        var api = new FakeApiClient { Currencies = new() { new() { CurrencyCode = "EUR" } } };
        var ok = Assert.IsType<IfsConnectionTestResult>(Assert.IsType<OkObjectResult>(
            (await CreateController(api).Test("test", null, CancellationToken.None)).Result).Value);
        Assert.True(ok.Success);
        Assert.Equal("KFT", ok.Company);
        Assert.Equal(("TEST", "KFT"), api.CurrencyRequests.Single());

        api.CurrenciesError = new HttpRequestException("401 Unauthorized");
        var failed = Assert.IsType<IfsConnectionTestResult>(Assert.IsType<OkObjectResult>(
            (await CreateController(api).Test("TEST", "SRL", CancellationToken.None)).Result).Value);
        Assert.False(failed.Success);
        Assert.Contains("401", failed.Message);
    }

    [Fact]
    public void WorkerScheduleResponse_HasNoEncryptedSecrets()
    {
        var redacted = _config.File.WithoutSecrets();

        Assert.All(redacted.IfsEnvironments, env => Assert.Null(env.Connection.ProtectedSecret));
        Assert.NotNull(_config.File.IfsEnvironments[0].Connection.ProtectedSecret);
        Assert.Equal(IfsAuthType.Bearer, redacted.IfsEnvironments[0].Connection.AuthType);
    }
}

public class ImportConfigStoreConnectionTests
{
    [Fact]
    public async Task LegacyBaseUrl_IsImportedIntoEnvironmentsWithoutOne()
    {
        using var dir = new TempDirectory();
        var path = dir.Combine("worker-schedule.json");
        await File.WriteAllTextAsync(path, """
            { "ifsEnvironments": [
                { "code": "PROD", "connection": { "baseUrl": "http://prod-bridge:5144/" } },
                { "code": "TEST" }
            ] }
            """);
        var store = new ImportConfigStore(path, defaultBaseUrl: "http://legacy:5144");

        var file = await store.ReadAsync(CancellationToken.None);

        Assert.True(file.EnvironmentsMigratedFromSettings);
        Assert.Equal("http://prod-bridge:5144/", file.IfsEnvironments[0].Connection.BaseUrl);
        Assert.Equal("http://legacy:5144", file.IfsEnvironments[1].Connection.BaseUrl);
        Assert.True(await store.PersistMigrationsAsync(CancellationToken.None));
        Assert.False((await store.ReadAsync(CancellationToken.None)).EnvironmentsMigratedFromSettings);
    }

    [Fact]
    public async Task SecretIsStoredOnlyEncrypted()
    {
        using var dir = new TempDirectory();
        var path = dir.Combine("worker-schedule.json");
        var protector = new DataProtectionSecretProtector(dir.Combine("keys"));
        var store = new ImportConfigStore(path);

        await store.SaveEnvironmentsAsync(new[]
        {
            new IfsEnvironmentDefinition
            {
                Code = "PROD",
                Connection = new IfsConnectionSettings { BaseUrl = "http://bridge/", AuthType = IfsAuthType.Bearer, ProtectedSecret = protector.Protect("plain-token-value") }
            }
        }, CancellationToken.None);

        var json = await File.ReadAllTextAsync(path);
        Assert.DoesNotContain("plain-token-value", json);
        Assert.Contains("\"authType\": \"Bearer\"", json);
        var stored = (await store.ReadAsync(CancellationToken.None)).IfsEnvironments.Single().Connection.ProtectedSecret!;
        Assert.Equal("plain-token-value", protector.Unprotect(stored));
    }
}
