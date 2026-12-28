using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HeapCare.Site.Services.Email;

/// <summary>
/// Sends website enquiry and demo emails over HTTPS using the Zoho Mail REST API.
/// Zero SMTP — works cleanly on Render Free. Never logs secrets, tokens, or message bodies.
/// </summary>
public sealed class ZohoMailApiEmailSender(
    HttpClient httpClient,
    IOptions<ZohoMailOptions> options,
    ILogger<ZohoMailApiEmailSender> logger) : IEmailSender
{
    private readonly ZohoMailOptions _options = options.Value;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);

    private string? _cachedAccessToken;
    private DateTimeOffset _accessTokenExpiresAtUtc = DateTimeOffset.MinValue;
    private string? _cachedAccountId;

    public async Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken = default)
    {
        try
        {
            _options.ValidateForSend();
        }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning("Zoho Mail skipped for enquiry {Reference}: {Reason}", message.CorrelationReference ?? "n/a", ex.Message);
            return new EmailSendResult(false, ErrorCode: "ZOHO_NOT_CONFIGURED", ErrorSummary: ex.Message);
        }

        var tokenResult = await GetAccessTokenAsync(cancellationToken);
        if (!tokenResult.Succeeded)
            return new EmailSendResult(false, ErrorCode: tokenResult.ErrorCode, ErrorSummary: tokenResult.ErrorSummary);

        var accountId = await ResolveAccountIdAsync(tokenResult.AccessToken!, cancellationToken);
        if (string.IsNullOrWhiteSpace(accountId))
            return new EmailSendResult(false, ErrorCode: "ZOHO_ACCOUNT_NOT_FOUND", ErrorSummary: "Could not resolve Zoho Mail account ID.");

        var url = $"{_options.ApiBaseUrl.TrimEnd('/')}/api/accounts/{Uri.EscapeDataString(accountId)}/messages";
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(new
            {
                fromAddress = _options.SenderAddress.Trim(),
                toAddress = message.ToAddress.Trim(),
                subject = EmailMessageBuilder.SanitizeHeaderValue(message.Subject, 200),
                content = message.HtmlBody,
                mailFormat = "html"
            })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Zoho-oauthtoken", tokenResult.AccessToken);

        try
        {
            using var response = await httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var code = (int)response.StatusCode;
                if (code == 401)
                {
                    _cachedAccessToken = null;
                    _accessTokenExpiresAtUtc = DateTimeOffset.MinValue;
                }
                logger.LogError("Zoho Mail send failed for enquiry {Reference} with HTTP {StatusCode}.", message.CorrelationReference ?? "n/a", code);
                return new EmailSendResult(false, ErrorCode: $"ZOHO_HTTP_{code}", ErrorSummary: $"Zoho Mail returned HTTP {code}.");
            }

            logger.LogInformation("Zoho Mail sent message for enquiry {Reference}.", message.CorrelationReference ?? "n/a");
            return new EmailSendResult(true);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogError("Zoho Mail transport error for enquiry {Reference}: {ExceptionType}.", message.CorrelationReference ?? "n/a", ex.GetType().Name);
            return new EmailSendResult(false, ErrorCode: "ZOHO_TRANSPORT_ERROR", ErrorSummary: "Zoho Mail HTTPS request failed.");
        }
    }

    private async Task<string?> ResolveAccountIdAsync(string accessToken, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(_options.AccountId)) return _options.AccountId.Trim();
        if (!string.IsNullOrWhiteSpace(_cachedAccountId)) return _cachedAccountId;

        var url = $"{_options.ApiBaseUrl.TrimEnd('/')}/api/accounts";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Zoho-oauthtoken", accessToken);
        using var resp = await httpClient.SendAsync(req, cancellationToken);
        if (!resp.IsSuccessStatusCode)
        {
            logger.LogError("Zoho Mail account lookup failed with HTTP {StatusCode}.", (int)resp.StatusCode);
            return null;
        }

        var json = await resp.Content.ReadAsStringAsync(cancellationToken);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array && data.GetArrayLength() > 0)
        {
            foreach (var acc in data.EnumerateArray())
            {
                if (acc.TryGetProperty("accountId", out var idProp) && !string.IsNullOrWhiteSpace(idProp.GetString()))
                {
                    _cachedAccountId = idProp.GetString();
                    return _cachedAccountId;
                }
            }
        }
        return null;
    }

    private async Task<(bool Succeeded, string? AccessToken, string? ErrorCode, string? ErrorSummary)> GetAccessTokenAsync(
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(_cachedAccessToken) && _accessTokenExpiresAtUtc > DateTimeOffset.UtcNow.AddMinutes(1))
            return (true, _cachedAccessToken, null, null);

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (!string.IsNullOrEmpty(_cachedAccessToken) && _accessTokenExpiresAtUtc > DateTimeOffset.UtcNow.AddMinutes(1))
                return (true, _cachedAccessToken, null, null);

            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["refresh_token"] = _options.RefreshToken,
                ["client_id"] = _options.ClientId,
                ["client_secret"] = _options.ClientSecret,
                ["grant_type"] = "refresh_token"
            });

            using var resp = await httpClient.PostAsync(_options.TokenEndpoint, content, cancellationToken);
            if (!resp.IsSuccessStatusCode)
            {
                var code = (int)resp.StatusCode;
                logger.LogError("Zoho OAuth token refresh failed with HTTP {StatusCode}.", code);
                return (false, null, $"ZOHO_OAUTH_HTTP_{code}", $"Zoho OAuth failed with HTTP {code}.");
            }

            var json = await resp.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("access_token", out var tokProp) || string.IsNullOrWhiteSpace(tokProp.GetString()))
                return (false, null, "ZOHO_OAUTH_INVALID_RESPONSE", "Zoho OAuth response missing access_token.");

            var expiresIn = doc.RootElement.TryGetProperty("expires_in", out var expProp) && expProp.TryGetInt32(out var secs)
                ? secs
                : 3600;
            _cachedAccessToken = tokProp.GetString();
            _accessTokenExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, expiresIn));
            return (true, _cachedAccessToken, null, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogError("Zoho OAuth token refresh error: {ExceptionType}.", ex.GetType().Name);
            return (false, null, "ZOHO_OAUTH_TRANSPORT_ERROR", "Zoho OAuth request failed.");
        }
        finally
        {
            _tokenLock.Release();
        }
    }
}
