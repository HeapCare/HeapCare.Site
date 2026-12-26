using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HeapCare.Site.Services.Security;

public sealed class TurnstileOptions
{
    public const string SectionName = "Turnstile";

    public bool Enabled { get; set; }
    public string SiteKey { get; set; } = string.Empty;
    public string SecretKey { get; set; } = string.Empty;
    public string VerifyEndpoint { get; set; } = "https://challenges.cloudflare.com/turnstile/v0/siteverify";
}

public interface ITurnstileVerifier
{
    bool IsEnabled { get; }
    string SiteKey { get; }
    Task<bool> VerifyAsync(string? token, string? remoteIp, CancellationToken cancellationToken = default);
}

public sealed class CloudflareTurnstileVerifier : ITurnstileVerifier
{
    private readonly HttpClient _httpClient;
    private readonly TurnstileOptions _options;
    private readonly ILogger<CloudflareTurnstileVerifier> _logger;

    public CloudflareTurnstileVerifier(
        HttpClient httpClient,
        IOptions<TurnstileOptions> options,
        ILogger<CloudflareTurnstileVerifier> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    public bool IsEnabled => _options.Enabled;
    public string SiteKey => _options.SiteKey;

    public async Task<bool> VerifyAsync(string? token, string? remoteIp, CancellationToken cancellationToken = default)
    {
        if (!_options.Enabled)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(_options.SecretKey))
        {
            _logger.LogError("Turnstile verification is enabled but SecretKey is missing.");
            return false;
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        try
        {
            var formFields = new Dictionary<string, string>
            {
                ["secret"] = _options.SecretKey,
                ["response"] = token.Trim()
            };
            if (!string.IsNullOrWhiteSpace(remoteIp))
            {
                formFields["remoteip"] = remoteIp.Trim();
            }

            using var content = new FormUrlEncodedContent(formFields);
            using var response = await _httpClient.PostAsync(_options.VerifyEndpoint, content, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Turnstile verification HTTP {StatusCode}.", (int)response.StatusCode);
                return false;
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("success", out var successProp) && successProp.GetBoolean();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogWarning("Turnstile verification failed: {ExceptionType}.", ex.GetType().Name);
            return false;
        }
    }
}
