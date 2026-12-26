using HeapCare.Site.Services.Email;
using Microsoft.Extensions.Options;

namespace HeapCare.Site.Services.Enquiries;

/// <summary>
/// Best-effort retry processor for pending/failed outbox emails while the process is running.
/// Note: On Render Free instances, the process sleeps when idle; pending rows remain safely
/// persisted in PostgreSQL and are retried the next time the service wakes.
/// </summary>
public sealed class EnquiryOutboxBackgroundService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly GmailOptions _gmailOptions;
    private readonly ILogger<EnquiryOutboxBackgroundService> _logger;

    public EnquiryOutboxBackgroundService(
        IServiceScopeFactory scopeFactory,
        IOptions<GmailOptions> gmailOptions,
        ILogger<EnquiryOutboxBackgroundService> logger)
    {
        _scopeFactory = scopeFactory;
        _gmailOptions = gmailOptions.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_gmailOptions.Enabled)
        {
            _logger.LogInformation("Enquiry outbox retry worker idle (Gmail:Enabled=false).");
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(2));
        while (!stoppingToken.IsCancellationRequested && await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var service = scope.ServiceProvider.GetRequiredService<EnquirySubmissionService>();
                var sent = await service.ProcessPendingOutboxAsync(10, cancellationToken: stoppingToken);
                if (sent > 0)
                {
                    _logger.LogInformation("Outbox retry worker dispatched {Count} pending email(s).", sent);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Outbox retry cycle encountered {ExceptionType}.", ex.GetType().Name);
            }
        }
    }
}
