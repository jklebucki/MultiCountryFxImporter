using System.Globalization;
using MultiCountryFxImporter.Core.Interfaces;
using MultiCountryFxImporter.Core.Models;

namespace MultiCountryFxImporter.Api.Services.Email;

public enum ReportLevel
{
    Ok,
    Info,
    Warning,
    Error
}

public sealed class DailyReport
{
    public string InstanceName { get; set; } = "FX Importer";
    public string? ApplicationUrl { get; set; }
    public string ServerName { get; set; } = Environment.MachineName;
    public TimeZoneInfo TimeZone { get; set; } = TimeZoneInfo.Local;
    public DateTime GeneratedAtUtc { get; set; }
    public DateTime WindowStartUtc { get; set; }

    public List<ScheduledRunRow> ScheduledRuns { get; set; } = new();
    public List<ServiceRow> Services { get; set; } = new();

    /// <summary>Manual / API runs in the report window (newest first).</summary>
    public List<ImportHistoryEntry> OtherRuns { get; set; } = new();
    public List<ReportIssue> Issues { get; set; } = new();

    public int ErrorCount => Issues.Count(issue => issue.Level == ReportLevel.Error);
    public int WarningCount => Issues.Count(issue => issue.Level == ReportLevel.Warning);
    public bool HasErrors => ErrorCount > 0;

    public DateTime ToLocal(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), TimeZone);
}

/// <summary>Outcome of one scheduled company × environment pair in the previous import cycle.</summary>
public sealed class ScheduledRunRow
{
    public string Environment { get; set; } = string.Empty;
    public string Company { get; set; } = string.Empty;
    public string CompanyName { get; set; } = string.Empty;
    public string Bank { get; set; } = string.Empty;

    /// <summary>When the run was due (server local time).</summary>
    public DateTime DueLocal { get; set; }
    public ImportHistoryEntry? Run { get; set; }
    public ReportLevel Level { get; set; }
    public string StatusText { get; set; } = string.Empty;
    public string? Note { get; set; }
}

public sealed class ServiceRow
{
    public string Group { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public ReportLevel Level { get; set; }
    public string StatusText { get; set; } = string.Empty;
    public string? Detail { get; set; }
}

public sealed record ReportIssue(ReportLevel Level, string Title, string? Detail);

/// <summary>
/// Collects the daily report: the previous run of every scheduled company × environment pair, manual runs of the
/// last 24 hours and the current state of the services (Worker heartbeat, bank sources, IFS CurrencyRates API).
/// </summary>
public sealed class DailyReportBuilder
{
    /// <summary>A due time this recent counts as "still running": the previous day's run is reported instead.</summary>
    internal static readonly TimeSpan DueGrace = TimeSpan.FromMinutes(15);

    /// <summary>Worker writes a heartbeat every minute; older than this means it is not running.</summary>
    internal static readonly TimeSpan HeartbeatTimeout = TimeSpan.FromMinutes(5);

    private readonly IImportConfigStore _configStore;
    private readonly IImportHistoryStore _historyStore;
    private readonly IWorkerHeartbeatStore _heartbeatStore;
    private readonly BankStatusService _statusService;
    private readonly ILogger<DailyReportBuilder> _logger;

    public DailyReportBuilder(
        IImportConfigStore configStore,
        IImportHistoryStore historyStore,
        IWorkerHeartbeatStore heartbeatStore,
        BankStatusService statusService,
        ILogger<DailyReportBuilder> logger)
    {
        _configStore = configStore;
        _historyStore = historyStore;
        _heartbeatStore = heartbeatStore;
        _statusService = statusService;
        _logger = logger;
    }

    public async Task<DailyReport> BuildAsync(EmailNotificationSettings settings, bool refreshStatus, CancellationToken cancellationToken)
    {
        var nowUtc = DateTime.UtcNow;
        var report = new DailyReport
        {
            InstanceName = string.IsNullOrWhiteSpace(settings.InstanceName) ? "FX Importer" : settings.InstanceName.Trim(),
            ApplicationUrl = string.IsNullOrWhiteSpace(settings.ApplicationUrl) ? null : settings.ApplicationUrl.Trim().TrimEnd('/'),
            GeneratedAtUtc = nowUtc,
            WindowStartUtc = nowUtc.AddHours(-24)
        };

        var statusTask = _statusService.GetAsync(refreshStatus, cancellationToken);

        WorkerScheduleFile config;
        try
        {
            config = await _configStore.ReadAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Daily report: cannot read the import configuration.");
            report.Issues.Add(new ReportIssue(ReportLevel.Error, "Import configuration cannot be read", ex.Message));
            config = new WorkerScheduleFile();
        }

        IReadOnlyList<ImportHistoryEntry> history;
        try
        {
            // Two days back: a run due yesterday morning is still the "previous cycle" for a report sent before today's runs.
            history = await _historyStore.GetSinceAsync(nowUtc.AddHours(-50), 5000, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Daily report: cannot read the import history.");
            report.Issues.Add(new ReportIssue(ReportLevel.Error, "Import history cannot be read", ex.Message));
            history = Array.Empty<ImportHistoryEntry>();
        }

        BankStatusSnapshot status;
        try
        {
            status = await statusTask;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Daily report: service status check failed.");
            report.Issues.Add(new ReportIssue(ReportLevel.Error, "Service status check failed", ex.Message));
            status = new BankStatusSnapshot { CheckedAtUtc = nowUtc };
        }

        DateTime? heartbeat = null;
        try
        {
            heartbeat = await _heartbeatStore.ReadAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Daily report: cannot read the worker heartbeat.");
        }

        AddScheduledRuns(report, config, history, status, nowUtc);
        AddOtherRuns(report, history);
        AddServices(report, config, status, heartbeat, nowUtc);
        return report;
    }

    internal static void AddScheduledRuns(
        DailyReport report,
        WorkerScheduleFile config,
        IReadOnlyList<ImportHistoryEntry> history,
        BankStatusSnapshot status,
        DateTime nowUtc)
    {
        var nowLocal = report.ToLocal(nowUtc);

        foreach (var entry in config.WorkerSchedule.Environments
                     .OrderBy(entry => entry.Company, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(entry => entry.Environment, StringComparer.OrdinalIgnoreCase))
        {
            var company = entry.Company.Trim().ToUpperInvariant();
            var environment = entry.Environment.Trim().ToUpperInvariant();
            var profile = config.CompanyProfiles.FirstOrDefault(item => string.Equals(item.Company, company, StringComparison.OrdinalIgnoreCase));
            var bankCode = profile?.BankModule ?? entry.BankModule ?? string.Empty;
            var row = new ScheduledRunRow
            {
                Environment = environment,
                Company = company,
                CompanyName = profile?.DisplayName ?? company,
                Bank = bankCode
            };
            report.ScheduledRuns.Add(row);
            var label = $"{company} / {environment}";

            if (!TimeOnly.TryParse(entry.RunAtLocalTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out var runAt))
            {
                row.Level = ReportLevel.Error;
                row.StatusText = "Invalid schedule";
                row.Note = $"Run time '{entry.RunAtLocalTime}' cannot be read.";
                report.Issues.Add(new ReportIssue(ReportLevel.Error, $"{label}: invalid schedule time", row.Note));
                continue;
            }

            var due = nowLocal.Date.Add(runAt.ToTimeSpan());
            if (due > nowLocal - DueGrace)
            {
                due = due.AddDays(-1);
            }

            row.DueLocal = due;
            var dueDate = due.Date;
            row.Run = history
                .Where(run => run.Trigger == ImportTrigger.Scheduler &&
                              string.Equals(run.Company, company, StringComparison.OrdinalIgnoreCase) &&
                              string.Equals(run.Environment, environment, StringComparison.OrdinalIgnoreCase) &&
                              report.ToLocal(run.StartedAtUtc).Date == dueDate)
                .MaxBy(run => run.Id);

            if (row.Run is null)
            {
                row.Level = ReportLevel.Error;
                row.StatusText = "Not run";
                row.Note = $"No scheduled run found for {due:yyyy-MM-dd} (due {due:HH:mm}). Check that the Worker service is running.";
                report.Issues.Add(new ReportIssue(ReportLevel.Error, $"{label}: scheduled import did not run", row.Note));
                continue;
            }

            var run = row.Run;
            row.Note = run.Message;
            switch (run.Status)
            {
                case ImportRunStatus.Success:
                    row.Level = ReportLevel.Ok;
                    row.StatusText = "Success";
                    break;
                case ImportRunStatus.PartialSuccess:
                    row.Level = ReportLevel.Error;
                    row.StatusText = "Partial";
                    report.Issues.Add(new ReportIssue(ReportLevel.Error, $"{label}: partial import", run.Message ?? $"{run.FailedRates} of {run.TotalRates} rates failed in IFS."));
                    break;
                case ImportRunStatus.NoData:
                    row.Level = ReportLevel.Warning;
                    row.StatusText = "No data";
                    report.Issues.Add(new ReportIssue(ReportLevel.Warning, $"{label}: no rates imported", run.Message));
                    break;
                case ImportRunStatus.Preview:
                    row.Level = ReportLevel.Info;
                    row.StatusText = "Preview";
                    break;
                default:
                    row.Level = ReportLevel.Error;
                    row.StatusText = "Failed";
                    report.Issues.Add(new ReportIssue(ReportLevel.Error, $"{label}: import failed ({FailureText(run.FailureKind)})", run.Message));
                    break;
            }

            if (run.MissingCurrencies.Count > 0 && run.Status is ImportRunStatus.Success or ImportRunStatus.PartialSuccess)
            {
                if (row.Level == ReportLevel.Ok)
                {
                    row.Level = ReportLevel.Warning;
                }

                var missing = string.Join(", ", run.MissingCurrencies);
                report.Issues.Add(new ReportIssue(ReportLevel.Warning, $"{label}: no bank rate for {missing}", "These IFS company currencies are not published by the bank."));
            }
        }
    }

    internal static void AddOtherRuns(DailyReport report, IReadOnlyList<ImportHistoryEntry> history)
    {
        report.OtherRuns = history
            .Where(run => run.Trigger != ImportTrigger.Scheduler && run.StartedAtUtc >= report.WindowStartUtc)
            .OrderByDescending(run => run.Id)
            .ToList();

        var failed = report.OtherRuns.Where(run => run.Status is ImportRunStatus.Failed or ImportRunStatus.PartialSuccess).ToList();
        if (failed.Count > 0)
        {
            report.Issues.Add(new ReportIssue(
                ReportLevel.Warning,
                $"{failed.Count} manual import(s) in the last 24 hours did not complete",
                string.Join("; ", failed.Take(5).Select(run => $"{run.Company} / {run.Environment}: {run.Message}"))));
        }
    }

    internal static void AddServices(DailyReport report, WorkerScheduleFile config, BankStatusSnapshot status, DateTime? heartbeatUtc, DateTime nowUtc)
    {
        report.Services.Add(new ServiceRow
        {
            Group = "Application",
            Name = "Web application (API)",
            Level = ReportLevel.Ok,
            StatusText = "Running",
            Detail = $"Server {report.ServerName}, up since {report.ToLocal(StartedAtUtc):yyyy-MM-dd HH:mm}"
        });

        var worker = new ServiceRow { Group = "Application", Name = "Worker (scheduled imports)" };
        if (heartbeatUtc is null)
        {
            worker.Level = ReportLevel.Warning;
            worker.StatusText = "Unknown";
            worker.Detail = "No heartbeat recorded yet (the Worker writes one every minute since this version).";
            report.Issues.Add(new ReportIssue(ReportLevel.Warning, "Worker status unknown", worker.Detail));
        }
        else
        {
            var age = nowUtc - heartbeatUtc.Value;
            var seen = $"last heartbeat {report.ToLocal(heartbeatUtc.Value):yyyy-MM-dd HH:mm:ss} ({FormatAge(age)} ago)";
            if (age <= HeartbeatTimeout)
            {
                worker.Level = ReportLevel.Ok;
                worker.StatusText = "Running";
                worker.Detail = $"{char.ToUpperInvariant(seen[0])}{seen[1..]}";
            }
            else
            {
                worker.Level = ReportLevel.Error;
                worker.StatusText = "Not running";
                worker.Detail = $"No heartbeat for {FormatAge(age)}; {seen}. Scheduled imports are not running.";
                report.Issues.Add(new ReportIssue(ReportLevel.Error, "Worker service is not running", worker.Detail));
            }
        }

        report.Services.Add(worker);

        foreach (var bank in status.Banks)
        {
            var row = new ServiceRow
            {
                Group = "Bank source",
                Name = string.IsNullOrWhiteSpace(bank.DisplayName) ? bank.Code : $"{bank.Code} – {bank.DisplayName}",
                Level = FromAvailability(bank.Status),
                StatusText = AvailabilityText(bank.Status),
                Detail = JoinDetail(
                    bank.LastPublicationDate is { } last ? $"last publication {last:yyyy-MM-dd}" : null,
                    bank.ExpectedPublicationDate is { } expected && bank.Status != AvailabilityStatus.Up ? $"expected {expected:yyyy-MM-dd}" : null,
                    bank.Status == AvailabilityStatus.Down || bank.Status == AvailabilityStatus.Stale ? bank.Message : null,
                    bank.Status != AvailabilityStatus.Down ? $"{bank.LatencyMs} ms" : null)
            };
            report.Services.Add(row);
            AddAvailabilityIssue(report, row, $"Bank source {bank.Code}");
        }

        var environments = config.IfsEnvironments.ToDictionary(env => env.Code, StringComparer.OrdinalIgnoreCase);
        foreach (var ifs in status.Ifs)
        {
            var name = environments.TryGetValue(ifs.Environment, out var env) && !string.IsNullOrWhiteSpace(env.DisplayName) && env.DisplayName != env.Code
                ? $"{ifs.Environment} – {env.DisplayName}"
                : ifs.Environment;
            var row = new ServiceRow
            {
                Group = "IFS CurrencyRates API",
                Name = name,
                Level = FromAvailability(ifs.Status),
                StatusText = AvailabilityText(ifs.Status),
                Detail = JoinDetail(
                    ifs.CurrencyCount is { } count && ifs.ProbeCompany is not null ? $"{count} currencies for {ifs.ProbeCompany}" : null,
                    ifs.Status != AvailabilityStatus.Up ? ifs.Message : null,
                    ifs.Status is AvailabilityStatus.Up or AvailabilityStatus.Stale ? $"{ifs.LatencyMs} ms" : null)
            };
            report.Services.Add(row);
            AddAvailabilityIssue(report, row, $"IFS environment {ifs.Environment}");
        }
    }

    /// <summary>Start of this API process (for the "up since" line).</summary>
    internal static DateTime StartedAtUtc { get; } = DateTime.UtcNow;

    private static void AddAvailabilityIssue(DailyReport report, ServiceRow row, string label)
    {
        if (row.Level is ReportLevel.Error or ReportLevel.Warning)
        {
            report.Issues.Add(new ReportIssue(row.Level, $"{label}: {row.StatusText.ToLowerInvariant()}", row.Detail));
        }
    }

    private static ReportLevel FromAvailability(AvailabilityStatus status) => status switch
    {
        AvailabilityStatus.Up => ReportLevel.Ok,
        AvailabilityStatus.Down => ReportLevel.Error,
        AvailabilityStatus.Unknown => ReportLevel.Info,
        _ => ReportLevel.Warning
    };

    private static string AvailabilityText(AvailabilityStatus status) => status switch
    {
        AvailabilityStatus.Up => "Available",
        AvailabilityStatus.Down => "Unavailable",
        AvailabilityStatus.Stale => "Stale",
        _ => "Not checked"
    };

    private static string FailureText(ImportFailureKind kind) => kind switch
    {
        ImportFailureKind.Validation => "configuration",
        ImportFailureKind.CompanyCurrencies => "IFS company currencies",
        ImportFailureKind.BankSource => "bank source",
        ImportFailureKind.IfsImport => "IFS import",
        _ => "error"
    };

    private static string? JoinDetail(params string?[] parts)
    {
        var text = string.Join(" · ", parts.Where(part => !string.IsNullOrWhiteSpace(part)));
        return text.Length == 0 ? null : text;
    }

    internal static string FormatAge(TimeSpan age)
    {
        if (age.TotalMinutes < 1)
        {
            return $"{Math.Max(0, (int)age.TotalSeconds)} s";
        }

        if (age.TotalHours < 1)
        {
            return $"{(int)age.TotalMinutes} min";
        }

        if (age.TotalDays < 2)
        {
            return $"{(int)age.TotalHours} h {age.Minutes} min";
        }

        return $"{(int)age.TotalDays} days";
    }
}
