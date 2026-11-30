using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MultiCountryFxImporter.Core.Interfaces;
using MultiCountryFxImporter.Core.Models;

namespace MultiCountryFxImporter.Infrastructure;

/// <summary>
/// Client of the CurrencyRates API (AJKCloudBridge). The base URL, the remote environment name, the timeout and the
/// authentication come from the IFS environment configuration (IFS Environments page); environments without a base URL
/// fall back to the HttpClient base address (legacy CurrencyRatesApi:BaseUrl).
/// </summary>
public class CurrencyRatesApiClient : ICurrencyRatesApiClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly IImportConfigStore _configStore;
    private readonly ISecretProtector _secretProtector;
    private readonly IfsAccessTokenCache _tokenCache;

    public CurrencyRatesApiClient(
        HttpClient httpClient,
        IImportConfigStore configStore,
        ISecretProtector secretProtector,
        IfsAccessTokenCache tokenCache)
    {
        _httpClient = httpClient;
        _configStore = configStore;
        _secretProtector = secretProtector;
        _tokenCache = tokenCache;
    }

    public async Task<IReadOnlyList<CompanyCurrencyDefinition>> GetCompanyCurrenciesAsync(
        string environment,
        string company,
        CancellationToken cancellationToken)
    {
        var target = await ResolveAsync(environment, cancellationToken);
        using var timeout = CreateTimeout(target, cancellationToken);
        using var response = await SendAsync(target, () =>
        {
            var request = new HttpRequestMessage(
                HttpMethod.Get,
                target.Uri($"api/CurrencyRates/currency-codes/{Uri.EscapeDataString(target.RemoteEnvironment)}?company={Uri.EscapeDataString(company)}"));
            request.Headers.TryAddWithoutValidation("accept", "text/plain");
            return request;
        }, timeout.Token);
        var content = await response.Content.ReadAsStringAsync(timeout.Token);
        if (!response.IsSuccessStatusCode)
        {
            throw Failure(response, content);
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            return Array.Empty<CompanyCurrencyDefinition>();
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<List<CompanyCurrencyDefinition>>(content, JsonOptions);
            return parsed ?? new List<CompanyCurrencyDefinition>();
        }
        catch (JsonException)
        {
            var codes = content
                .Split(new[] { ',', ';', '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(code => new CompanyCurrencyDefinition { CurrencyCode = code })
                .ToList();

            return codes;
        }
    }

    public async Task<IfsCurrencyRate?> GetRateAsync(
        string environment,
        string company,
        string currencyType,
        string currencyCode,
        DateOnly validFrom,
        CancellationToken cancellationToken)
    {
        var target = await ResolveAsync(environment, cancellationToken);
        using var timeout = CreateTimeout(target, cancellationToken);
        var path = string.Join('/',
            "api/CurrencyRates/get",
            Uri.EscapeDataString(company),
            Uri.EscapeDataString(currencyType),
            Uri.EscapeDataString(currencyCode),
            validFrom.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            Uri.EscapeDataString(target.RemoteEnvironment));
        using var response = await SendAsync(target, () => new HttpRequestMessage(HttpMethod.Get, target.Uri(path)), timeout.Token);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        var content = await response.Content.ReadAsStringAsync(timeout.Token);
        if (!response.IsSuccessStatusCode)
        {
            throw Failure(response, content);
        }

        return string.IsNullOrWhiteSpace(content)
            ? null
            : JsonSerializer.Deserialize<IfsCurrencyRate>(content, JsonOptions);
    }

    public async Task<CurrencyRatesImportResponse> ImportRatesAsync(
        string environment,
        CurrencyRatesImportRequest request,
        CancellationToken cancellationToken)
    {
        var target = await ResolveAsync(environment, cancellationToken);
        using var timeout = CreateTimeout(target, cancellationToken);
        using var response = await SendAsync(target, () => new HttpRequestMessage(
            HttpMethod.Post,
            target.Uri($"api/CurrencyRates/import-single/{Uri.EscapeDataString(target.RemoteEnvironment)}"))
        {
            Content = JsonContent.Create(request, options: JsonOptions)
        }, timeout.Token);
        var content = await response.Content.ReadAsStringAsync(timeout.Token);

        if (string.IsNullOrWhiteSpace(content))
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"CurrencyRates API returned {(int)response.StatusCode} with empty body.");
            }
            return new CurrencyRatesImportResponse();
        }

        CurrencyRatesImportResponse? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<CurrencyRatesImportResponse>(content, JsonOptions);
        }
        catch (JsonException) when (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"CurrencyRates API returned {(int)response.StatusCode}: {content}");
        }

        if (parsed is null)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"CurrencyRates API returned {(int)response.StatusCode}: {content}");
            }
            return new CurrencyRatesImportResponse();
        }

        return parsed;
    }

    private async Task<HttpResponseMessage> SendAsync(Target target, Func<HttpRequestMessage> createRequest, CancellationToken cancellationToken)
    {
        using var request = createRequest();
        await ApplyAuthenticationAsync(target, request, cancellationToken);
        var response = await _httpClient.SendAsync(request, cancellationToken);

        // An expired or revoked OAuth token: get a new one and retry once.
        if (response.StatusCode == HttpStatusCode.Unauthorized && target.Connection.AuthType == IfsAuthType.OAuth2ClientCredentials)
        {
            response.Dispose();
            _tokenCache.Invalidate(target.TokenCacheKey);
            using var retry = createRequest();
            await ApplyAuthenticationAsync(target, retry, cancellationToken);
            response = await _httpClient.SendAsync(retry, cancellationToken);
        }

        return response;
    }

    private async Task ApplyAuthenticationAsync(Target target, HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var connection = target.Connection;
        switch (connection.AuthType)
        {
            case IfsAuthType.None:
                return;
            case IfsAuthType.ApiKey:
                request.Headers.TryAddWithoutValidation(
                    connection.ApiKeyHeader ?? IfsConnectionSettings.DefaultApiKeyHeader,
                    target.Secret());
                return;
            case IfsAuthType.Basic:
                var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{connection.Username}:{target.Secret()}"));
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
                return;
            case IfsAuthType.Bearer:
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", target.Secret());
                return;
            case IfsAuthType.OAuth2ClientCredentials:
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await GetAccessTokenAsync(target, cancellationToken));
                return;
            default:
                throw new InvalidOperationException($"Unsupported authentication type {connection.AuthType}.");
        }
    }

    private async Task<string> GetAccessTokenAsync(Target target, CancellationToken cancellationToken)
    {
        if (_tokenCache.TryGet(target.TokenCacheKey, out var cached))
        {
            return cached;
        }

        var connection = target.Connection;
        if (string.IsNullOrWhiteSpace(connection.TokenUrl) || !Uri.TryCreate(connection.TokenUrl, UriKind.Absolute, out var tokenUri))
        {
            throw new InvalidOperationException($"IFS environment '{target.Code}': OAuth2 token URL is not configured.");
        }

        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = connection.ClientId ?? string.Empty,
            ["client_secret"] = target.Secret()
        };
        if (!string.IsNullOrWhiteSpace(connection.Scope))
        {
            form["scope"] = connection.Scope;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, tokenUri) { Content = new FormUrlEncodedContent(form) };
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            // The body of a failed token request never contains the secret; keep it short anyway.
            throw new HttpRequestException(
                $"IFS environment '{target.Code}': token request failed with {(int)response.StatusCode} {Truncate(content, 200)}");
        }

        using var document = JsonDocument.Parse(content);
        if (!document.RootElement.TryGetProperty("access_token", out var tokenElement) || tokenElement.GetString() is not { Length: > 0 } token)
        {
            throw new HttpRequestException($"IFS environment '{target.Code}': token response has no access_token.");
        }

        var lifetime = document.RootElement.TryGetProperty("expires_in", out var expires) && expires.TryGetInt32(out var seconds)
            ? TimeSpan.FromSeconds(seconds)
            : TimeSpan.FromMinutes(5);
        _tokenCache.Set(target.TokenCacheKey, token, lifetime);
        return token;
    }

    private async Task<Target> ResolveAsync(string environment, CancellationToken cancellationToken)
    {
        var config = await _configStore.ReadAsync(cancellationToken);
        var definition = config.FindEnvironment(environment, includeDisabled: true);
        var connection = definition?.Connection ?? new IfsConnectionSettings();

        Uri baseUri;
        if (!string.IsNullOrWhiteSpace(connection.BaseUrl))
        {
            if (!Uri.TryCreate(EnsureTrailingSlash(connection.BaseUrl), UriKind.Absolute, out var parsed))
            {
                throw new InvalidOperationException($"IFS environment '{environment}': base URL '{connection.BaseUrl}' is not a valid URL.");
            }

            baseUri = parsed;
        }
        else
        {
            baseUri = _httpClient.BaseAddress
                ?? throw new InvalidOperationException($"IFS environment '{environment}': CurrencyRates API base URL is not configured.");
        }

        var code = definition?.Code ?? environment;
        return new Target(
            code,
            connection.RemoteEnvironment ?? code,
            baseUri,
            connection,
            () => DecryptSecret(code, connection));
    }

    private string DecryptSecret(string code, IfsConnectionSettings connection)
    {
        if (string.IsNullOrEmpty(connection.ProtectedSecret))
        {
            throw new InvalidOperationException($"IFS environment '{code}': no secret is configured for {connection.AuthType} authentication.");
        }

        try
        {
            return _secretProtector.Unprotect(connection.ProtectedSecret);
        }
        catch (CryptographicException ex)
        {
            throw new InvalidOperationException(
                $"IFS environment '{code}': the stored secret cannot be decrypted (the key ring was changed or lost). Enter the secret again on the IFS Environments page.",
                ex);
        }
    }

    private static CancellationTokenSource CreateTimeout(Target target, CancellationToken cancellationToken)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(target.Connection.TimeoutSeconds > 0 ? target.Connection.TimeoutSeconds : 60));
        return timeout;
    }

    private static string EnsureTrailingSlash(string url) => url.EndsWith('/') ? url : url + "/";

    /// <summary>
    /// The error for a failed CurrencyRates API call, carrying the status and the reason the bridge gave
    /// (for example "IFS returned 401 (Unauthorized)."), which <see cref="HttpResponseMessage.EnsureSuccessStatusCode"/> would drop.
    /// </summary>
    private static HttpRequestException Failure(HttpResponseMessage response, string content)
    {
        var reason = string.IsNullOrWhiteSpace(content) ? response.ReasonPhrase : Truncate(content.Trim(), 200);
        var message = string.IsNullOrWhiteSpace(reason)
            ? $"CurrencyRates API returned {(int)response.StatusCode}."
            : $"CurrencyRates API returned {(int)response.StatusCode}: {reason}";
        return new HttpRequestException(message, null, response.StatusCode);
    }

    private static string Truncate(string value, int length) => value.Length <= length ? value : value[..length] + "…";

    private sealed record Target(string Code, string RemoteEnvironment, Uri BaseUri, IfsConnectionSettings Connection, Func<string> Secret)
    {
        public string TokenCacheKey => $"{Code}|{Connection.TokenUrl}|{Connection.ClientId}|{Connection.ProtectedSecret?.GetHashCode()}";

        public Uri Uri(string relative) => new(BaseUri, relative);
    }
}
