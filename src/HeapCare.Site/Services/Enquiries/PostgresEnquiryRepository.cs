using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace HeapCare.Site.Services.Enquiries;

public sealed class EnquiryStorageOptions
{
    public const string SectionName = "EnquiryStorage";
    public string ConnectionString { get; set; } = string.Empty;
    public bool AutoInitializeSchema { get; set; } = true;
}

public interface IEnquiryRepository
{
    bool IsConfigured { get; }
    Task<StoredEnquiry?> FindByIdempotencyKeyAsync(string idempotencyKey, CancellationToken cancellationToken = default);
    Task<bool> SaveEnquiryWithOutboxAsync(StoredEnquiry enquiry, IReadOnlyList<EmailOutboxEntry> outboxEntries, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<EmailOutboxEntry>> ClaimOutboxBatchAsync(
        IReadOnlyCollection<Guid>? specificOutboxIds,
        int maxBatchSize,
        TimeSpan leaseDuration,
        string workerId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default);
    Task<bool> MarkOutboxSentAsync(Guid outboxId, Guid claimToken, string? externalMessageId, DateTimeOffset sentAtUtc, CancellationToken cancellationToken = default);
    Task<bool> MarkOutboxFailedAsync(Guid outboxId, Guid claimToken, string errorSummary, DateTimeOffset nextAttemptUtc, CancellationToken cancellationToken = default);
}

public sealed class PostgresEnquiryRepository : IEnquiryRepository
{
    public const int MaxAttempts = 5;

    private readonly string _connectionString;
    private readonly bool _autoInit;
    private readonly ILogger<PostgresEnquiryRepository> _logger;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _schemaInitialized;

    public PostgresEnquiryRepository(
        IOptions<EnquiryStorageOptions> options,
        IConfiguration configuration,
        ILogger<PostgresEnquiryRepository> logger)
    {
        _logger = logger;
        _autoInit = options.Value.AutoInitializeSchema;
        _connectionString = ResolveConnectionString(options.Value.ConnectionString, configuration);
    }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_connectionString);

    private static string ResolveConnectionString(string configured, IConfiguration configuration)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return ConvertPostgresUriToConnectionString(configured.Trim());
        var fromConn = configuration.GetConnectionString("Enquiries");
        if (!string.IsNullOrWhiteSpace(fromConn)) return ConvertPostgresUriToConnectionString(fromConn.Trim());
        var dbUrl = Environment.GetEnvironmentVariable("DATABASE_URL");
        if (string.IsNullOrWhiteSpace(dbUrl)) return string.Empty;
        return ConvertPostgresUriToConnectionString(dbUrl.Trim());
    }

    internal static string ConvertPostgresUriToConnectionString(string raw)
    {
        if (!raw.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) &&
            !raw.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
        {
            return raw;
        }

        try
        {
            if (Uri.TryCreate(raw, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
            {
                var userInfo = uri.UserInfo.Split(':', 2);
                var sslMode = ParseSslMode(uri.Query);
                var builder = new NpgsqlConnectionStringBuilder
                {
                    Host = uri.Host,
                    Port = uri.Port > 0 ? uri.Port : 5432,
                    Database = uri.AbsolutePath.TrimStart('/'),
                    Username = userInfo.Length > 0 ? Uri.UnescapeDataString(userInfo[0]) : string.Empty,
                    Password = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : string.Empty,
                    SslMode = sslMode,
                    Timeout = 10,
                    CommandTimeout = 15
                };
                return builder.ConnectionString;
            }

            // Fallback parser for URIs whose passwords contain unencoded reserved characters (e.g., '@', '#', ':').
            var schemeEnd = raw.IndexOf("://", StringComparison.Ordinal);
            var remainder = raw[(schemeEnd + 3)..];
            var lastAt = remainder.LastIndexOf('@');
            if (lastAt <= 0) return string.Empty;

            var creds = remainder[..lastAt];
            var hostPart = remainder[(lastAt + 1)..];
            var credColon = creds.IndexOf(':');
            var username = credColon >= 0 ? Uri.UnescapeDataString(creds[..credColon]) : Uri.UnescapeDataString(creds);
            var password = credColon >= 0 ? Uri.UnescapeDataString(creds[(credColon + 1)..]) : string.Empty;

            var qIdx = hostPart.IndexOf('?');
            var query = qIdx >= 0 ? hostPart[qIdx..] : string.Empty;
            var pathAndHost = qIdx >= 0 ? hostPart[..qIdx] : hostPart;
            var slashIdx = pathAndHost.IndexOf('/');
            var hostPort = slashIdx >= 0 ? pathAndHost[..slashIdx] : pathAndHost;
            var database = slashIdx >= 0 ? pathAndHost[(slashIdx + 1)..] : string.Empty;
            var portColon = hostPort.LastIndexOf(':');
            var host = portColon >= 0 ? hostPort[..portColon] : hostPort;
            var port = portColon >= 0 && int.TryParse(hostPort[(portColon + 1)..], out var p) && p > 0 ? p : 5432;

            if (string.IsNullOrWhiteSpace(host)) return string.Empty;

            return new NpgsqlConnectionStringBuilder
            {
                Host = host,
                Port = port,
                Database = database,
                Username = username,
                Password = password,
                SslMode = ParseSslMode(query),
                Timeout = 10,
                CommandTimeout = 15
            }.ConnectionString;
        }
        catch
        {
            // Never crash DI / page rendering on a malformed DATABASE_URL.
            return string.Empty;
        }
    }

    private static SslMode ParseSslMode(string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return SslMode.Prefer;
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split('=', 2);
            if (kv.Length == 2 && string.Equals(kv[0], "sslmode", StringComparison.OrdinalIgnoreCase))
            {
                if (Enum.TryParse<SslMode>(kv[1], ignoreCase: true, out var parsedSsl))
                    return parsedSsl;
            }
        }
        return SslMode.Prefer;
    }

    private async Task EnsureSchemaAsync(CancellationToken ct)
    {
        if (!IsConfigured)
            throw new InvalidOperationException("Enquiry PostgreSQL storage is not configured.");
        if (_schemaInitialized || !_autoInit) return;

        await _initLock.WaitAsync(ct);
        try
        {
            if (_schemaInitialized) return;
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = SchemaSql;
            await cmd.ExecuteNonQueryAsync(ct);
            _schemaInitialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    public async Task<StoredEnquiry?> FindByIdempotencyKeyAsync(string idempotencyKey, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, reference_number, kind, full_name, email, organization_name,
                   phone_number, designation, areas_of_interest, subject, message,
                   privacy_consent_accepted, created_at_utc, idempotency_key
            FROM site_enquiries
            WHERE idempotency_key = @key
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("key", idempotencyKey);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new StoredEnquiry(
            reader.GetGuid(0),
            reader.GetString(1),
            (EnquiryKind)reader.GetInt32(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.GetString(9),
            reader.IsDBNull(10) ? null : reader.GetString(10),
            reader.GetBoolean(11),
            reader.GetFieldValue<DateTimeOffset>(12),
            reader.GetString(13));
    }

    public async Task<bool> SaveEnquiryWithOutboxAsync(
        StoredEnquiry enquiry,
        IReadOnlyList<EmailOutboxEntry> outboxEntries,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        try
        {
            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO site_enquiries (
                        id, reference_number, kind, full_name, email, organization_name,
                        phone_number, designation, areas_of_interest, subject, message,
                        privacy_consent_accepted, created_at_utc, idempotency_key
                    ) VALUES (
                        @id, @ref, @kind, @fullName, @email, @org,
                        @phone, @desig, @areas, @subject, @message,
                        @consent, @created, @idem
                    );
                    """;
                cmd.Parameters.AddWithValue("id", enquiry.Id);
                cmd.Parameters.AddWithValue("ref", enquiry.ReferenceNumber);
                cmd.Parameters.AddWithValue("kind", (int)enquiry.Kind);
                cmd.Parameters.AddWithValue("fullName", enquiry.FullName);
                cmd.Parameters.AddWithValue("email", enquiry.Email);
                cmd.Parameters.AddWithValue("org", (object?)enquiry.OrganizationName ?? DBNull.Value);
                cmd.Parameters.AddWithValue("phone", (object?)enquiry.PhoneNumber ?? DBNull.Value);
                cmd.Parameters.AddWithValue("desig", (object?)enquiry.Designation ?? DBNull.Value);
                cmd.Parameters.AddWithValue("areas", (object?)enquiry.AreasOfInterest ?? DBNull.Value);
                cmd.Parameters.AddWithValue("subject", enquiry.Subject);
                cmd.Parameters.AddWithValue("message", (object?)enquiry.Message ?? DBNull.Value);
                cmd.Parameters.AddWithValue("consent", enquiry.PrivacyConsentAccepted);
                cmd.Parameters.AddWithValue("created", enquiry.CreatedAtUtc);
                cmd.Parameters.AddWithValue("idem", enquiry.IdempotencyKey);
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }

            foreach (var entry in outboxEntries)
            {
                await using var ocmd = conn.CreateCommand();
                ocmd.Transaction = tx;
                ocmd.CommandText = """
                    INSERT INTO site_email_outbox (
                        id, enquiry_id, reference_number, message_kind, to_address, reply_to_address,
                        subject, html_body, plain_text_body, status, attempt_count, next_attempt_utc,
                        lease_until_utc, claimed_by, claim_token
                    ) VALUES (
                        @id, @enqId, @ref, @kind, @to, @replyTo,
                        @subject, @html, @plain, @status, @attempts, @nextAttempt,
                        NULL, NULL, NULL
                    ) ON CONFLICT (enquiry_id, message_kind) DO NOTHING;
                    """;
                ocmd.Parameters.AddWithValue("id", entry.Id);
                ocmd.Parameters.AddWithValue("enqId", entry.EnquiryId);
                ocmd.Parameters.AddWithValue("ref", entry.ReferenceNumber);
                ocmd.Parameters.AddWithValue("kind", (int)entry.MessageKind);
                ocmd.Parameters.AddWithValue("to", entry.ToAddress);
                ocmd.Parameters.AddWithValue("replyTo", (object?)entry.ReplyToAddress ?? DBNull.Value);
                ocmd.Parameters.AddWithValue("subject", entry.Subject);
                ocmd.Parameters.AddWithValue("html", entry.HtmlBody);
                ocmd.Parameters.AddWithValue("plain", entry.PlainTextBody);
                ocmd.Parameters.AddWithValue("status", (int)entry.Status);
                ocmd.Parameters.AddWithValue("attempts", entry.AttemptCount);
                ocmd.Parameters.AddWithValue("nextAttempt", entry.NextAttemptUtc);
                await ocmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await tx.CommitAsync(cancellationToken);
            return true;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            await tx.RollbackAsync(cancellationToken);
            _logger.LogInformation("Duplicate enquiry submission ignored for reference {Reference}.", enquiry.ReferenceNumber);
            return false;
        }
    }

    public async Task<IReadOnlyList<EmailOutboxEntry>> ClaimOutboxBatchAsync(
        IReadOnlyCollection<Guid>? specificOutboxIds,
        int maxBatchSize,
        TimeSpan leaseDuration,
        string workerId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        var safeLimit = Math.Clamp(maxBatchSize, 1, 50);
        var leaseUntil = nowUtc.Add(leaseDuration);
        var safeWorker = workerId.Length > 64 ? workerId[..64] : workerId;

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;

        var idFilter = specificOutboxIds is { Count: > 0 } ? "AND id = ANY(@ids)" : string.Empty;
        // Attempt count is incremented ATOMICALLY on claim so repeated worker crashes cannot bypass MaxAttempts.
        // Each claimed row receives its own unique UUID claim_token (fencing token).
        cmd.CommandText = $"""
            WITH claimed AS (
                SELECT id
                FROM site_email_outbox
                WHERE (
                    (status IN (@pending, @failed) AND next_attempt_utc <= @now AND attempt_count < @maxAttempts)
                    OR
                    (status = @processing AND (lease_until_utc IS NULL OR lease_until_utc <= @now) AND attempt_count < @maxAttempts)
                )
                {idFilter}
                ORDER BY next_attempt_utc ASC
                LIMIT @limit
                FOR UPDATE SKIP LOCKED
            )
            UPDATE site_email_outbox o
            SET status = @processing,
                attempt_count = o.attempt_count + 1,
                lease_until_utc = @leaseUntil,
                claimed_by = @workerId,
                claim_token = gen_random_uuid()
            FROM claimed
            WHERE o.id = claimed.id
            RETURNING o.id, o.enquiry_id, o.reference_number, o.message_kind, o.to_address, o.reply_to_address,
                      o.subject, o.html_body, o.plain_text_body, o.status, o.attempt_count, o.next_attempt_utc,
                      o.last_error, o.external_message_id, o.sent_at_utc, o.lease_until_utc, o.claimed_by, o.claim_token;
            """;
        cmd.Parameters.AddWithValue("pending", (int)EmailDeliveryStatus.Pending);
        cmd.Parameters.AddWithValue("failed", (int)EmailDeliveryStatus.Failed);
        cmd.Parameters.AddWithValue("processing", (int)EmailDeliveryStatus.Processing);
        cmd.Parameters.AddWithValue("maxAttempts", MaxAttempts);
        cmd.Parameters.AddWithValue("now", nowUtc);
        cmd.Parameters.AddWithValue("leaseUntil", leaseUntil);
        cmd.Parameters.AddWithValue("workerId", safeWorker);
        cmd.Parameters.AddWithValue("limit", safeLimit);
        if (specificOutboxIds is { Count: > 0 })
        {
            cmd.Parameters.AddWithValue("ids", specificOutboxIds.ToArray());
        }

        var results = new List<EmailOutboxEntry>();
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                results.Add(new EmailOutboxEntry(
                    reader.GetGuid(0),
                    reader.GetGuid(1),
                    reader.GetString(2),
                    (EmailMessageKind)reader.GetInt32(3),
                    reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.GetString(6),
                    reader.GetString(7),
                    reader.GetString(8),
                    (EmailDeliveryStatus)reader.GetInt32(9),
                    reader.GetInt32(10),
                    reader.GetFieldValue<DateTimeOffset>(11),
                    reader.IsDBNull(12) ? null : reader.GetString(12),
                    reader.IsDBNull(13) ? null : reader.GetString(13),
                    reader.IsDBNull(14) ? null : reader.GetFieldValue<DateTimeOffset>(14),
                    reader.IsDBNull(15) ? null : reader.GetFieldValue<DateTimeOffset>(15),
                    reader.IsDBNull(16) ? null : reader.GetString(16),
                    reader.IsDBNull(17) ? null : reader.GetGuid(17)));
            }
        }

        await tx.CommitAsync(cancellationToken);
        return results;
    }

    public async Task<bool> MarkOutboxSentAsync(
        Guid outboxId,
        Guid claimToken,
        string? externalMessageId,
        DateTimeOffset sentAtUtc,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE site_email_outbox
            SET status = @sent,
                external_message_id = @extId,
                sent_at_utc = @sentAt,
                last_error = NULL,
                lease_until_utc = NULL,
                claimed_by = NULL,
                claim_token = NULL
            WHERE id = @id AND claim_token = @claimToken AND status = @processing;
            """;
        cmd.Parameters.AddWithValue("sent", (int)EmailDeliveryStatus.Sent);
        cmd.Parameters.AddWithValue("processing", (int)EmailDeliveryStatus.Processing);
        cmd.Parameters.AddWithValue("claimToken", claimToken);
        cmd.Parameters.AddWithValue("extId", (object?)externalMessageId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("sentAt", sentAtUtc);
        cmd.Parameters.AddWithValue("id", outboxId);
        return await cmd.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<bool> MarkOutboxFailedAsync(
        Guid outboxId,
        Guid claimToken,
        string errorSummary,
        DateTimeOffset nextAttemptUtc,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        // Does NOT increment attempt_count — already incremented atomically on claim (no double-counting).
        cmd.CommandText = """
            UPDATE site_email_outbox
            SET status = @failed,
                last_error = @err,
                next_attempt_utc = @next,
                lease_until_utc = NULL,
                claimed_by = NULL,
                claim_token = NULL
            WHERE id = @id AND claim_token = @claimToken AND status = @processing;
            """;
        cmd.Parameters.AddWithValue("failed", (int)EmailDeliveryStatus.Failed);
        cmd.Parameters.AddWithValue("processing", (int)EmailDeliveryStatus.Processing);
        cmd.Parameters.AddWithValue("claimToken", claimToken);
        cmd.Parameters.AddWithValue("err", errorSummary.Length > 300 ? errorSummary[..300] : errorSummary);
        cmd.Parameters.AddWithValue("next", nextAttemptUtc);
        cmd.Parameters.AddWithValue("id", outboxId);
        return await cmd.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS site_enquiries (
            id uuid PRIMARY KEY,
            reference_number varchar(40) NOT NULL UNIQUE,
            kind integer NOT NULL,
            full_name varchar(120) NOT NULL,
            email varchar(254) NOT NULL,
            organization_name varchar(160) NULL,
            phone_number varchar(32) NULL,
            designation varchar(120) NULL,
            areas_of_interest varchar(300) NULL,
            subject varchar(160) NOT NULL,
            message text NULL,
            privacy_consent_accepted boolean NOT NULL,
            created_at_utc timestamptz NOT NULL,
            idempotency_key varchar(128) NOT NULL UNIQUE
        );

        CREATE TABLE IF NOT EXISTS site_email_outbox (
            id uuid PRIMARY KEY,
            enquiry_id uuid NOT NULL REFERENCES site_enquiries(id) ON DELETE CASCADE,
            reference_number varchar(40) NOT NULL,
            message_kind integer NOT NULL,
            to_address varchar(254) NOT NULL,
            reply_to_address varchar(254) NULL,
            subject varchar(200) NOT NULL,
            html_body text NOT NULL,
            plain_text_body text NOT NULL,
            status integer NOT NULL,
            attempt_count integer NOT NULL DEFAULT 0,
            next_attempt_utc timestamptz NOT NULL,
            last_error varchar(300) NULL,
            external_message_id varchar(128) NULL,
            sent_at_utc timestamptz NULL,
            lease_until_utc timestamptz NULL,
            claimed_by varchar(64) NULL,
            claim_token uuid NULL,
            UNIQUE (enquiry_id, message_kind)
        );

        ALTER TABLE site_email_outbox ADD COLUMN IF NOT EXISTS lease_until_utc timestamptz NULL;
        ALTER TABLE site_email_outbox ADD COLUMN IF NOT EXISTS claimed_by varchar(64) NULL;
        ALTER TABLE site_email_outbox ADD COLUMN IF NOT EXISTS claim_token uuid NULL;

        CREATE INDEX IF NOT EXISTS ix_site_email_outbox_pending
            ON site_email_outbox (status, next_attempt_utc, lease_until_utc);
        """;
}
