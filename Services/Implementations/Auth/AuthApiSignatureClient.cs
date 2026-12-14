using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Caching.Memory;

namespace TruLoad.Backend.Services.Implementations.Auth;

/// <summary>
/// Where auth-api lives and the internal key services use to call it. Shared by every
/// service-to-service caller (role sync, saved signatures) so the rule is in one place.
/// </summary>
public static class AuthApiEndpoint
{
    public static bool TryGet(IConfiguration configuration, out string baseUrl, out string apiKey)
    {
        baseUrl = configuration["Auth:BaseUrl"] ?? string.Empty;
        if (string.IsNullOrWhiteSpace(baseUrl))
            baseUrl = configuration["Auth:SsoIssuer"] ?? string.Empty;
        baseUrl = baseUrl.Trim().TrimEnd('/');
        apiKey = (configuration["INTERNAL_SERVICE_KEY"] ?? string.Empty).Trim();
        return baseUrl.Length > 0 && apiKey.Length > 0;
    }
}

/// <summary>Links a TruLoad account to its Codevertex SSO account (AspNetUserLogins provider).</summary>
public static class SsoAccountLink
{
    public const string Provider = "codevertex-sso";
}

/// <summary>
/// An SSO user's saved signature, owned by auth-api and shared with every Codevertex service.
/// Nothing is written to TruLoad storage: the metadata is cached for five minutes and the image in
/// memory by version, so a replaced signature shows within that window and an unchanged one is not
/// downloaded again. Remote calls retry up to three times with jittered backoff; a failure never
/// blocks a document (the caller prints a blank line).
/// </summary>
public class AuthApiSignatureClient
{
    public const int MaxImageBytes = 2 * 1024 * 1024;
    private const int MaxAttempts = 3;
    private static readonly TimeSpan MetaTtl = TimeSpan.FromMinutes(5);
    private static readonly byte[] PngMagic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _configuration;
    private readonly IMemoryCache _cache;
    private readonly ILogger<AuthApiSignatureClient> _logger;

    public AuthApiSignatureClient(IHttpClientFactory httpClientFactory, IConfiguration configuration,
        IMemoryCache cache, ILogger<AuthApiSignatureClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
        _cache = cache;
        _logger = logger;
    }

    public bool Enabled => AuthApiEndpoint.TryGet(_configuration, out _, out _);

    public sealed record SignatureMeta(
        [property: JsonPropertyName("exists")] bool Exists,
        [property: JsonPropertyName("version")] string? Version,
        [property: JsonPropertyName("updated_at")] DateTime? UpdatedAt,
        [property: JsonPropertyName("url")] string? Url);

    /// <summary>The user's signature metadata, or null when auth-api could not be reached.</summary>
    public async Task<SignatureMeta?> GetMetaAsync(Guid ssoUserId, CancellationToken ct = default)
    {
        if (_cache.TryGetValue(MetaKey(ssoUserId), out SignatureMeta? cached)) return cached;
        if (!AuthApiEndpoint.TryGet(_configuration, out var baseUrl, out var apiKey)) return null;

        var meta = await SendAsync(() => Request(HttpMethod.Get, $"{baseUrl}/api/v1/s2s/users/{ssoUserId}/signature", apiKey),
            async res =>
            {
                if (res.StatusCode == HttpStatusCode.NotFound) return new SignatureMeta(false, null, null, null);
                res.EnsureSuccessStatusCode();
                return await res.Content.ReadFromJsonAsync<SignatureMeta>(cancellationToken: ct);
            }, ct);
        if (meta != null)
            _cache.Set(MetaKey(ssoUserId), meta, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = MetaTtl, Size = 1 });
        return meta;
    }

    /// <summary>The user's signature PNG and its version, or (null, null) when there is none or it cannot be read.</summary>
    public async Task<(byte[]? Image, SignatureMeta? Meta)> GetAsync(Guid ssoUserId, CancellationToken ct = default)
    {
        var meta = await GetMetaAsync(ssoUserId, ct);
        if (meta is not { Exists: true } || string.IsNullOrWhiteSpace(meta.Version) || string.IsNullOrWhiteSpace(meta.Url))
            return (null, meta);

        var imageKey = $"auth-signature-image:{ssoUserId}:{meta.Version}";
        if (_cache.TryGetValue(imageKey, out byte[]? image)) return (image, meta);

        image = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, meta.Url), async res =>
        {
            if (res.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
            {
                // The signed link expired or the image was replaced meanwhile: look again next time.
                Invalidate(ssoUserId);
                return null;
            }
            res.EnsureSuccessStatusCode();
            var bytes = await res.Content.ReadAsByteArrayAsync(ct);
            return bytes.Length <= MaxImageBytes && bytes.AsSpan().StartsWith(PngMagic) ? bytes : null;
        }, ct);
        if (image != null)
            _cache.Set(imageKey, image, new MemoryCacheEntryOptions { SlidingExpiration = TimeSpan.FromHours(6), Size = 1 });
        return (image, meta);
    }

    /// <summary>Saves the signature in auth-api on the user's behalf. Throws when auth-api refuses or cannot be reached.</summary>
    public async Task SaveAsync(Guid ssoUserId, string signatureDataUrl, CancellationToken ct = default)
    {
        if (!AuthApiEndpoint.TryGet(_configuration, out var baseUrl, out var apiKey))
            throw new InvalidOperationException("Signature storage is not available right now.");
        await SendAsync(() =>
        {
            var req = Request(HttpMethod.Put, $"{baseUrl}/api/v1/s2s/users/{ssoUserId}/signature", apiKey);
            req.Content = JsonContent.Create(new { signature_data_url = signatureDataUrl });
            return req;
        }, async res =>
        {
            if (res.StatusCode == HttpStatusCode.BadRequest)
                throw new ArgumentException(await ReadMessageAsync(res, ct) ?? "The signature could not be saved.");
            res.EnsureSuccessStatusCode();
            return true;
        }, ct, throwOnFailure: true);
        Invalidate(ssoUserId);
    }

    /// <summary>Removes the signature in auth-api on the user's behalf.</summary>
    public async Task DeleteAsync(Guid ssoUserId, CancellationToken ct = default)
    {
        if (!AuthApiEndpoint.TryGet(_configuration, out var baseUrl, out var apiKey))
            throw new InvalidOperationException("Signature storage is not available right now.");
        await SendAsync(() => Request(HttpMethod.Delete, $"{baseUrl}/api/v1/s2s/users/{ssoUserId}/signature", apiKey),
            res => { res.EnsureSuccessStatusCode(); return Task.FromResult(true); }, ct, throwOnFailure: true);
        Invalidate(ssoUserId);
    }

    public void Invalidate(Guid ssoUserId) => _cache.Remove(MetaKey(ssoUserId));

    private static string MetaKey(Guid ssoUserId) => $"auth-signature-meta:{ssoUserId}";

    private static HttpRequestMessage Request(HttpMethod method, string url, string apiKey)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Add("X-API-Key", apiKey);
        return req;
    }

    private static async Task<string?> ReadMessageAsync(HttpResponseMessage res, CancellationToken ct)
    {
        try
        {
            var body = await res.Content.ReadFromJsonAsync<Dictionary<string, object>>(cancellationToken: ct);
            return body?.GetValueOrDefault("message")?.ToString() ?? body?.GetValueOrDefault("error")?.ToString();
        }
        catch { return null; }
    }

    /// <summary>
    /// Sends with up to three attempts: network errors, 429 and 5xx are retried after a jittered
    /// backoff (base 250 ms, cap 2 s); anything else is answered by <paramref name="read"/>.
    /// </summary>
    private async Task<T?> SendAsync<T>(Func<HttpRequestMessage> build, Func<HttpResponseMessage, Task<T?>> read,
        CancellationToken ct, bool throwOnFailure = false)
    {
        var client = _httpClientFactory.CreateClient(nameof(AuthApiSignatureClient));
        Exception? last = null;
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                using var req = build();
                using var res = await client.SendAsync(req, ct);
                var status = (int)res.StatusCode;
                if (status == 429 || status >= 500)
                    last = new HttpRequestException($"auth-api answered {status}", null, res.StatusCode);
                else
                    return await read(res);
            }
            catch (ArgumentException) { throw; }
            catch (HttpRequestException ex) { last = ex; }
            catch (TaskCanceledException ex) when (!ct.IsCancellationRequested) { last = ex; }

            if (attempt < MaxAttempts)
                await Task.Delay(Backoff(attempt), ct);
        }
        _logger.LogWarning(last, "auth-api signature call failed after {Attempts} attempts", MaxAttempts);
        if (throwOnFailure)
            throw new InvalidOperationException("Signature storage is not available right now. Please try again.", last);
        return default;
    }

    /// <summary>Full jitter: a random delay up to min(2 s, 250 ms x 2^(attempt-1)).</summary>
    public static TimeSpan Backoff(int attempt)
    {
        var ceiling = Math.Min(2000, 250 * (1 << Math.Max(0, attempt - 1)));
        return TimeSpan.FromMilliseconds(Random.Shared.Next(50, ceiling + 1));
    }
}
