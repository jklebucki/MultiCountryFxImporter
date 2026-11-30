using System.Globalization;
using System.Text.Json;
using MultiCountryFxImporter.Core.Interfaces;
using MultiCountryFxImporter.Core.Models;

namespace MultiCountryFxImporter.Infrastructure;

/// <summary>
/// E-mail settings and the daily report state as JSON documents in <c>config_meta</c> of importer.db.
/// The SMTP password is stored encrypted by the caller (<see cref="EmailNotificationSettings.ProtectedPassword"/>).
/// </summary>
public sealed class SqliteEmailNotificationSettingsStore : IEmailNotificationSettingsStore
{
    private const string SettingsKey = "email_notification_settings";
    private const string StateKey = "daily_report_state";

    private readonly string _databasePath;

    public SqliteEmailNotificationSettingsStore(string databasePath)
    {
        _databasePath = Path.GetFullPath(databasePath);
    }

    public async Task<EmailNotificationSettings> ReadAsync(CancellationToken cancellationToken)
        => await ReadJsonAsync<EmailNotificationSettings>(SettingsKey, cancellationToken) ?? new EmailNotificationSettings();

    public Task SaveAsync(EmailNotificationSettings settings, CancellationToken cancellationToken)
        => WriteJsonAsync(SettingsKey, settings, cancellationToken);

    public async Task<DailyReportState> ReadStateAsync(CancellationToken cancellationToken)
        => await ReadJsonAsync<DailyReportState>(StateKey, cancellationToken) ?? new DailyReportState();

    public Task SaveStateAsync(DailyReportState state, CancellationToken cancellationToken)
        => WriteJsonAsync(StateKey, state, cancellationToken);

    private async Task<T?> ReadJsonAsync<T>(string key, CancellationToken cancellationToken) where T : class
    {
        await using var connection = await ImporterDatabase.OpenAsync(_databasePath, cancellationToken);
        var json = await ImporterDatabase.GetMetaAsync(connection, key, null, cancellationToken);
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(json, ImportConfigStore.JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task WriteJsonAsync<T>(string key, T value, CancellationToken cancellationToken)
    {
        await using var connection = await ImporterDatabase.OpenAsync(_databasePath, cancellationToken);
        var json = JsonSerializer.Serialize(value, ImportConfigStore.JsonOptions);
        await ImporterDatabase.SetMetaAsync(connection, key, json, null, cancellationToken);
    }
}

/// <summary>Worker heartbeat (UTC timestamp) in <c>config_meta</c> of importer.db.</summary>
public sealed class SqliteWorkerHeartbeatStore : IWorkerHeartbeatStore
{
    private const string HeartbeatKey = "worker_heartbeat_utc";

    private readonly string _databasePath;

    public SqliteWorkerHeartbeatStore(string databasePath)
    {
        _databasePath = Path.GetFullPath(databasePath);
    }

    public async Task WriteAsync(DateTime utcNow, CancellationToken cancellationToken)
    {
        await using var connection = await ImporterDatabase.OpenAsync(_databasePath, cancellationToken);
        await ImporterDatabase.SetMetaAsync(
            connection,
            HeartbeatKey,
            DateTime.SpecifyKind(utcNow, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture),
            null,
            cancellationToken);
    }

    public async Task<DateTime?> ReadAsync(CancellationToken cancellationToken)
    {
        await using var connection = await ImporterDatabase.OpenAsync(_databasePath, cancellationToken);
        var value = await ImporterDatabase.GetMetaAsync(connection, HeartbeatKey, null, cancellationToken);
        return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed)
            ? DateTime.SpecifyKind(parsed, DateTimeKind.Utc)
            : null;
    }
}
