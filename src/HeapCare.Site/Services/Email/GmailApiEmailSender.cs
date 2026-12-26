using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HeapCare.Site.Services.Email;

/// <summary>
/// Sends email exclusively over HTTPS using the Google Gmail API (users.messages.send)
/// with OAuth 2.0 offline refresh-token renewal and the narrow gmail.send scope.
/// Never uses SMTP and never logs credentials, tokens, or message bodies.
/// </summary>
public sealed class GmailApiEmailSender : IEmailSender
{
    private readonly HttpClient _httpClient;
    private readonly GmailOptions _options;
    private readonly ILogger<GmailApiEmailSender> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);

    private string? _cachedAccessToken;
    private DateTimeOffset _accessTokenExpiresAtUtc = DateTimeOffset.MinValue;

    public GmailApiEmailSender(
        HttpClient httpClient,
        IOptions<GmailOptions> options,
        ILogger<GmailApiEmailSender> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken = default)
    {
        try
        {
            _options.ValidateForSend();
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning("Gmail API skipped for enquiry {Reference}: {Reason}", message.CorrelationReference ?? "n/a", ex.Message);
            return new EmailSendResult(false, ErrorCode: "GMAIL_NOT_CONFIGURED", ErrorSummary: ex.Message);
        }

        string rawMime;
        try
        {
            rawMime = EmailMessageBuilder.BuildRawMimeMessage(
                _options.SenderAddress,
                _options.SenderName,
                message.ToAddress,
                message.ReplyToAddress,
                message.Subject,
                message.PlainTextBody,
                message.HtmlBody);
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning("Gmail API rejected invalid message headers for enquiry {Reference}.", message.CorrelationReference ?? "n/a");
            return new EmailSendResult(false, ErrorCode: "INVALID_MESSAGE", ErrorSummary: ex.Message);
        }

        var tokenResult = await GetAccessTokenAsync(cancellationToken);
        if (!tokenResult.Succeeded)
        {
            return new EmailSendResult(false, ErrorCode: tokenResult.ErrorCode, ErrorSummary: tokenResult.ErrorSummary);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, _options.SendEndpoint)
        {
            Content = JsonContent.Create(new { raw = rawMime })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokenResult.AccessToken);

        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var statusCode = (int)response.StatusCode;
                if (statusCode == 401)
                {
                    InvalidateTokenCache();
                }
                _logger.LogError(
                    "Gmail API send failed for enquiry {Reference} with HTTP {StatusCode}.",
                    message.CorrelationReference ?? "n/a",
                    statusCode);
                return new EmailSendResult(false, ErrorCode: $"GMAIL_HTTP_{statusCode}", ErrorSummary: $"Gmail API returned HTTP {statusCode}.");
            }

            string? messageId = null;
            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!string.IsNullOrWhiteSpace(json))
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("id", out var idProp))
                {
                    messageId = idProp.GetString();
                }
            }

            _logger.LogInformation(
                "Gmail API sent message {MessageId} for enquiry {Reference}.",
                messageId ?? "unknown",
                message.CorrelationReference ?? "n/a");

            return new EmailSendResult(true, ExternalMessageId: messageId);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogError(
                "Gmail API transport error for enquiry {Reference}: {ExceptionType}.",
                message.CorrelationReference ?? "n/a",
                ex.GetType().Name);
            return new EmailSendResult(false, ErrorCode: "GMAIL_TRANSPORT_ERROR", ErrorSummary: "Gmail API HTTPS request failed.");
        }
    }

    private void InvalidateTokenCache()
    {
        _cachedAccessToken = null;
        _accessTokenExpiresAtUtc = DateTimeOffset.MinValue;
    }

    private async Task<(bool Succeeded, string? AccessToken, string? ErrorCode, string? ErrorSummary)> GetAccessTokenAsync(
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(_cachedAccessToken) && _accessTokenExpiresAtUtc > DateTimeOffset.UtcNow.AddMinutes(1))
        {
            return (true, _cachedAccessToken, null, null);
        }

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (!string.IsNullOrEmpty(_cachedAccessToken) && _accessTokenExpiresAtUtc > DateTimeOffset.UtcNow.AddMinutes(1))
            {
                return (true, _cachedAccessToken, null, null);
            }

            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = _options.ClientId,
                ["client_secret"] = _options.ClientSecret,
                ["refresh_token"] = _options.RefreshToken,
                ["grant_type"] = "refresh_token"
            });

            using var response = await _httpClient.PostAsync(_options.TokenEndpoint, content, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var statusCode = (int)response.StatusCode;
                _logger.LogError("Gmail OAuth token refresh failed with HTTP {StatusCode}.", statusCode);
                return (false, null, $"OAUTH_HTTP_{statusCode}", $"Google OAuth token refresh failed with HTTP {statusCode}.");
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("access_token", out var tokenProp) ||
                string.IsNullOrWhiteSpace(tokenProp.GetString()))
            {
                _logger.LogError("Gmail OAuth token response did not contain an access_token.");
                return (false, null, "OAUTH_INVALID_RESPONSE", "Google OAuth token response missing access_token.");
            }

            var expiresIn = doc.RootElement.TryGetProperty("expires_in", out var expProp) && expProp.TryGetInt32(out var secs)
                ? secs
                : 3600;

            _cachedAccessToken = tokenProp.GetString();
            _accessTokenExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, expiresIn));
            return (true, _cachedAccessToken, null, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogError("Gmail OAuth token refresh transport error: {ExceptionType}.", ex.GetType().Name);
            return (false, null, "OAUTH_TRANSPORT_ERROR", "Google OAuth token endpoint request failed.");
        }
        finally
        {
            _tokenLock.Release();
        }
    }
}
