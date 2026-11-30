using MultiCountryFxImporter.Core.Models;

namespace MultiCountryFxImporter.Core.Interfaces;

/// <summary>SMTP / daily report settings and the daily report state (importer.db).</summary>
public interface IEmailNotificationSettingsStore
{
    Task<EmailNotificationSettings> ReadAsync(CancellationToken cancellationToken);

    Task SaveAsync(EmailNotificationSettings settings, CancellationToken cancellationToken);

    Task<DailyReportState> ReadStateAsync(CancellationToken cancellationToken);

    Task SaveStateAsync(DailyReportState state, CancellationToken cancellationToken);
}

/// <summary>Liveness signal of the Worker service (written by the Worker, read by the API).</summary>
public interface IWorkerHeartbeatStore
{
    Task WriteAsync(DateTime utcNow, CancellationToken cancellationToken);

    Task<DateTime?> ReadAsync(CancellationToken cancellationToken);
}
