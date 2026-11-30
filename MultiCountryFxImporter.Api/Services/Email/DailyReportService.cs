using System.Globalization;
using MultiCountryFxImporter.Core.Interfaces;
using MultiCountryFxImporter.Core.Models;

namespace MultiCountryFxImporter.Api.Services.Email;

/// <summary>Builds, renders and sends the daily report; records the outcome for the Admin → E-mail page.</summary>
public sealed class DailyReportService
{
    private readonly IEmailNotificationSettingsStore _settingsStore;
    private readonly DailyReportBuilder _builder;
    private readonly SmtpMailer _mailer;
    private readonly ILogger<DailyReportService> _logger;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public DailyReportService(
        IEmailNotificationSettingsStore settingsStore,
        DailyReportBuilder builder,
        SmtpMailer mailer,
        ILogger<DailyReportService> logger)
    {
        _settingsStore = settingsStore;
        _builder = builder;
        _mailer = mailer;
        _logger = logger;
    }

    public async Task<(DailyReport Report, MailContent Content)> PreviewAsync(CancellationToken cancellationToken)
    {
        var settings = await _settingsStore.ReadAsync(cancellationToken);
        var report = await _builder.BuildAsync(settings, refreshStatus: false, cancellationToken);
        return (report, DailyReportRenderer.Render(report));
    }

    /// <summary>Sends the report to the configured recipients. Never throws for SMTP errors: the outcome is returned and stored.</summary>
    public async Task<DailyReportDelivery> SendAsync(bool manual, CancellationToken cancellationToken)
    {
        await _sendLock.WaitAsync(cancellationToken);
        try
        {
            var settings = await _settingsStore.ReadAsync(cancellationToken);
            var delivery = new DailyReportDelivery
            {
                AttemptedAtUtc = DateTime.UtcNow,
                Manual = manual,
                Recipients = settings.Recipients.ToList()
            };

            try
            {
                if (!settings.IsSmtpConfigured)
                {
                    throw new InvalidOperationException("SMTP server and sender address are not configured.");
                }

                if (settings.Recipients.Count == 0)
                {
                    throw new InvalidOperationException("No recipients configured.");
                }

                // Scheduled reports check the banks and IFS now; a manual send may use the 5-minute status cache.
                var report = await _builder.BuildAsync(settings, refreshStatus: !manual, cancellationToken);
                var content = DailyReportRenderer.Render(report);
                delivery.Subject = content.Subject;
                delivery.ErrorCount = report.ErrorCount;
                delivery.WarningCount = report.WarningCount;

                await _mailer.SendAsync(settings, settings.Recipients, content, cancellationToken);
                delivery.Success = true;
                delivery.Message = $"Sent to {settings.Recipients.Count} recipient(s).";
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                delivery.Success = false;
                delivery.Message = ex.Message;
                _logger.LogError(ex, "Daily report could not be sent ({Kind}).", manual ? "manual" : "scheduled");
            }

            var state = await _settingsStore.ReadStateAsync(cancellationToken);
            state.LastDelivery = delivery;
            await _settingsStore.SaveStateAsync(state, cancellationToken);
            return delivery;
        }
        finally
        {
            _sendLock.Release();
        }
    }
}

/// <summary>
/// Sends the daily report once a day at the configured server-local time. A report missed while the API was
/// down is sent when it starts again (same day only). A failed send is retried up to
/// <see cref="MaxAttempts"/> times, <see cref="RetryDelay"/> apart.
/// </summary>
public sealed class DailyReportScheduler : BackgroundService
{
    internal const int MaxAttempts = 3;
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);

    private readonly IEmailNotificationSettingsStore _settingsStore;
    private readonly DailyReportService _reportService;
    private readonly ILogger<DailyReportScheduler> _logger;

    public DailyReportScheduler(
        IEmailNotificationSettingsStore settingsStore,
        DailyReportService reportService,
        ILogger<DailyReportScheduler> logger)
    {
        _settingsStore = settingsStore;
        _reportService = reportService;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let the application start (and import its configuration) first.
        await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunIfDueAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Daily report scheduler failed.");
            }

            await Task.Delay(PollInterval, stoppingToken);
        }
    }

    private async Task RunIfDueAsync(CancellationToken stoppingToken)
    {
        var settings = await _settingsStore.ReadAsync(stoppingToken);
        if (!settings.DailyReportEnabled || !settings.IsSmtpConfigured || settings.Recipients.Count == 0)
        {
            return;
        }

        var state = await _settingsStore.ReadStateAsync(stoppingToken);
        if (!IsDue(settings, state, DateTime.Now, DateTime.UtcNow))
        {
            return;
        }

        var today = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        state.Attempts = state.ScheduledDate == today ? state.Attempts + 1 : 1;
        state.ScheduledDate = today;
        state.LastAttemptUtc = DateTime.UtcNow;
        // Record the attempt before sending: a crash during the send must not cause a burst of reports.
        await _settingsStore.SaveStateAsync(state, stoppingToken);

        _logger.LogInformation("Sending the daily report (attempt {Attempt}).", state.Attempts);
        var delivery = await _reportService.SendAsync(manual: false, stoppingToken);
        if (delivery.Success)
        {
            state = await _settingsStore.ReadStateAsync(stoppingToken);
            state.Attempts = MaxAttempts;
            await _settingsStore.SaveStateAsync(state, stoppingToken);
        }
    }

    /// <summary>Due when today's send time has passed and today's report is not sent yet (and retries are left).</summary>
    internal static bool IsDue(EmailNotificationSettings settings, DailyReportState state, DateTime nowLocal, DateTime nowUtc)
    {
        if (!TimeOnly.TryParse(settings.DailyReportTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out var sendAt) ||
            nowLocal < nowLocal.Date.Add(sendAt.ToTimeSpan()))
        {
            return false;
        }

        var today = nowLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (state.ScheduledDate != today)
        {
            return true;
        }

        return state.Attempts < MaxAttempts &&
               (state.LastAttemptUtc is null || nowUtc - state.LastAttemptUtc.Value >= RetryDelay);
    }
}
