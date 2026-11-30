using MimeKit;
using MultiCountryFxImporter.Api.Services;
using MultiCountryFxImporter.Api.Services.Email;
using MultiCountryFxImporter.Core.Models;
using MultiCountryFxImporter.Infrastructure;
using MultiCountryFxImporter.Tests.Fakes;

namespace MultiCountryFxImporter.Tests;

public class DailyReportTests
{
    private static readonly DateTime Now = new(2026, 11, 30, 7, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Yesterday = new(2026, 11, 29, 12, 10, 30, DateTimeKind.Utc);

    private static WorkerScheduleFile Config() => new()
    {
        IfsEnvironments = FakeConfigStore.StandardEnvironments(),
        CompanyProfiles =
        {
            new CompanyImportProfile { Company = "KFT", DisplayName = "Company KFT", BankModule = "MNB" },
            new CompanyImportProfile { Company = "SRL", DisplayName = "Company SRL", BankModule = "BNR" }
        },
        WorkerSchedule = new WorkerScheduleOptions
        {
            Environments =
            {
                new WorkerScheduleEntry { Environment = "PROD", Company = "KFT", RunAtLocalTime = "12:10:00" },
                new WorkerScheduleEntry { Environment = "PROD", Company = "SRL", RunAtLocalTime = "12:10:00" }
            }
        }
    };

    private static ImportHistoryEntry Run(long id, string company, ImportRunStatus status, DateTime startedUtc, ImportTrigger trigger = ImportTrigger.Scheduler)
        => new()
        {
            Id = id,
            Company = company,
            Environment = "PROD",
            BankModule = company == "KFT" ? "MNB" : "BNR",
            Trigger = trigger,
            Status = status,
            StartedAtUtc = startedUtc,
            TotalRates = 10,
            SuccessfulRates = status == ImportRunStatus.Success ? 10 : 0,
            FailedRates = status == ImportRunStatus.Failed ? 10 : 0,
            Message = status == ImportRunStatus.Failed ? "IFS rejected all rates." : "10 rates imported."
        };

    private static DailyReport Build(IReadOnlyList<ImportHistoryEntry> history, DateTime? heartbeat, AvailabilityStatus ifs)
    {
        var report = new DailyReport
        {
            InstanceName = "FX Importer",
            TimeZone = TimeZoneInfo.Utc,
            GeneratedAtUtc = Now,
            WindowStartUtc = Now.AddHours(-24)
        };
        var status = new BankStatusSnapshot
        {
            CheckedAtUtc = Now,
            Banks = { new BankAvailability { Code = "MNB", DisplayName = "Magyar Nemzeti Bank", Status = AvailabilityStatus.Up } },
            Ifs = { new IfsAvailability { Environment = "PROD", Status = ifs, Message = "timeout" } }
        };
        var config = Config();
        DailyReportBuilder.AddScheduledRuns(report, config, history, status, Now);
        DailyReportBuilder.AddOtherRuns(report, history);
        DailyReportBuilder.AddServices(report, config, status, heartbeat, Now);
        return report;
    }

    [Fact]
    public void AllSucceeded_SubjectHasNoErrorsWord()
    {
        var report = Build(new[] { Run(1, "KFT", ImportRunStatus.Success, Yesterday), Run(2, "SRL", ImportRunStatus.Success, Yesterday) },
            Now.AddMinutes(-1), AvailabilityStatus.Up);

        Assert.Equal(0, report.ErrorCount);
        Assert.All(report.ScheduledRuns, row => Assert.Equal(ReportLevel.Ok, row.Level));
        var subject = DailyReportRenderer.Subject(report);
        Assert.DoesNotContain("ERROR", subject, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("FX Importer daily import report 2026-11-30 | all OK", subject);
    }

    [Fact]
    public void FailedAndMissedRuns_SubjectStartsWithErrors()
    {
        // SRL ran two days ago only: the previous cycle (yesterday 12:10) was missed.
        var report = Build(new[] { Run(1, "SRL", ImportRunStatus.Success, Yesterday.AddDays(-1)), Run(2, "KFT", ImportRunStatus.Failed, Yesterday) },
            Now.AddMinutes(-1), AvailabilityStatus.Up);

        var kft = report.ScheduledRuns.Single(row => row.Company == "KFT");
        var srl = report.ScheduledRuns.Single(row => row.Company == "SRL");
        Assert.Equal("Failed", kft.StatusText);
        Assert.Equal("Not run", srl.StatusText);
        Assert.Equal(new DateTime(2026, 11, 29, 12, 10, 0), srl.DueLocal);
        Assert.Equal(2, report.ErrorCount);
        Assert.StartsWith("ERRORS (2) | ", DailyReportRenderer.Subject(report));
    }

    [Fact]
    public void RunDueToday_IsUsedOnceTheTimeHasPassed()
    {
        var later = Now.AddHours(6);
        var report = new DailyReport { TimeZone = TimeZoneInfo.Utc, GeneratedAtUtc = later, WindowStartUtc = later.AddHours(-24) };
        var today = new DateTime(2026, 11, 30, 12, 11, 0, DateTimeKind.Utc);
        DailyReportBuilder.AddScheduledRuns(report, Config(),
            new[] { Run(1, "KFT", ImportRunStatus.Success, today.AddDays(-1)), Run(2, "KFT", ImportRunStatus.Success, today) },
            new BankStatusSnapshot(), later);

        var kft = report.ScheduledRuns.Single(row => row.Company == "KFT");
        Assert.Equal(2, kft.Run?.Id);
        Assert.Equal(new DateTime(2026, 11, 30, 12, 10, 0), kft.DueLocal);
    }

    [Fact]
    public void StaleWorkerHeartbeatAndUnavailableIfs_AreErrors()
    {
        var report = Build(new[] { Run(1, "KFT", ImportRunStatus.Success, Yesterday), Run(2, "SRL", ImportRunStatus.Success, Yesterday) },
            Now.AddHours(-3), AvailabilityStatus.Down);

        Assert.Equal("Not running", report.Services.Single(service => service.Name.StartsWith("Worker")).StatusText);
        Assert.Equal(2, report.ErrorCount);
        Assert.StartsWith("ERRORS (2)", DailyReportRenderer.Subject(report));
    }

    [Fact]
    public void Warnings_DoNotPutErrorsInTheSubject()
    {
        var report = Build(new[] { Run(1, "KFT", ImportRunStatus.NoData, Yesterday), Run(2, "SRL", ImportRunStatus.Success, Yesterday) },
            Now.AddMinutes(-1), AvailabilityStatus.Stale);

        Assert.Equal(0, report.ErrorCount);
        Assert.Equal(2, report.WarningCount);
        Assert.Equal("FX Importer daily import report 2026-11-30 | OK, 2 warnings", DailyReportRenderer.Subject(report));
    }

    [Fact]
    public void Html_IsEncodedAndHasNoScriptsOrRemoteImages()
    {
        var failed = Run(1, "KFT", ImportRunStatus.Failed, Yesterday);
        failed.Message = "<script>alert(1)</script>";
        var report = Build(new[] { failed }, Now.AddMinutes(-1), AvailabilityStatus.Up);

        var content = DailyReportRenderer.Render(report);
        Assert.DoesNotContain("<script", content.HtmlBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<img", content.HtmlBody, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&lt;script&gt;", content.HtmlBody);
        Assert.Contains("ATTENTION REQUIRED", content.TextBody);
        Assert.True(content.HighImportance);
    }

    [Fact]
    public void Message_IsMultipartAlternativeWithAutoSubmittedHeader()
    {
        var settings = new EmailNotificationSettings { FromAddress = "fx@example.com", FromName = "FX Importer", ReplyTo = "it@example.com" };
        Assert.True(SmtpMailer.TryParseAddress(settings.FromAddress, out var from));
        Assert.True(SmtpMailer.TryParseAddress("ops@example.com", out var to));

        using var message = SmtpMailer.BuildMessage(settings, from, new[] { to }, new MailContent("Subject", "<p>Hi</p>", "Hi"));

        var body = Assert.IsType<MultipartAlternative>(message.Body);
        Assert.Equal(2, body.Count);
        Assert.Equal("text/plain", body[0].ContentType.MimeType);
        Assert.Equal("text/html", body[1].ContentType.MimeType);
        Assert.Equal("auto-generated", message.Headers["Auto-Submitted"]);
        Assert.EndsWith("@example.com", message.MessageId);
        Assert.Equal("it@example.com", ((MailboxAddress)message.ReplyTo.Single()).Address);
    }

    [Theory]
    [InlineData("a@x.pl; b@y.pl,\nc@z.pl  a@x.pl", 3)]
    [InlineData("", 0)]
    public void SplitAddresses_AcceptsCommonSeparators(string input, int expected)
        => Assert.Equal(expected, SmtpMailer.SplitAddresses(input).Count);

    [Theory]
    [InlineData("ops@example.com", true)]
    [InlineData("Operator <ops@example.com>", true)]
    [InlineData("not-an-address", false)]
    [InlineData("", false)]
    public void TryParseAddress_ValidatesAddresses(string input, bool expected)
        => Assert.Equal(expected, SmtpMailer.TryParseAddress(input, out _));

    [Fact]
    public void Scheduler_IsDueOncePerDayWithLimitedRetries()
    {
        var settings = new EmailNotificationSettings { DailyReportTime = "07:00" };
        var beforeTime = new DateTime(2026, 11, 30, 6, 59, 0);
        var due = new DateTime(2026, 11, 30, 7, 0, 30);
        var utc = new DateTime(2026, 11, 30, 6, 0, 30, DateTimeKind.Utc);

        Assert.False(DailyReportScheduler.IsDue(settings, new DailyReportState(), beforeTime, utc));
        Assert.True(DailyReportScheduler.IsDue(settings, new DailyReportState { ScheduledDate = "2026-11-29", Attempts = 3 }, due, utc));

        var sent = new DailyReportState { ScheduledDate = "2026-11-30", Attempts = DailyReportScheduler.MaxAttempts, LastAttemptUtc = utc };
        Assert.False(DailyReportScheduler.IsDue(settings, sent, due.AddHours(5), utc.AddHours(5)));

        var failedOnce = new DailyReportState { ScheduledDate = "2026-11-30", Attempts = 1, LastAttemptUtc = utc };
        Assert.False(DailyReportScheduler.IsDue(settings, failedOnce, due.AddMinutes(5), utc.AddMinutes(5)));
        Assert.True(DailyReportScheduler.IsDue(settings, failedOnce, due.AddMinutes(11), utc.AddMinutes(11)));
    }

    [Fact]
    public async Task SettingsStateAndHeartbeat_RoundTripThroughImporterDb()
    {
        using var dir = new TempDirectory();
        var path = dir.Combine(ImporterDatabase.FileName);
        var store = new SqliteEmailNotificationSettingsStore(path);
        var heartbeat = new SqliteWorkerHeartbeatStore(path);

        Assert.False((await store.ReadAsync(CancellationToken.None)).IsSmtpConfigured);
        Assert.Null(await heartbeat.ReadAsync(CancellationToken.None));

        await store.SaveAsync(new EmailNotificationSettings
        {
            Host = "smtp.example.com",
            Port = 465,
            Security = SmtpSecurity.SslOnConnect,
            FromAddress = "fx@example.com",
            ProtectedPassword = "cipher",
            DailyReportEnabled = true,
            Recipients = { "ops@example.com" }
        }, CancellationToken.None);
        await store.SaveStateAsync(new DailyReportState { ScheduledDate = "2026-11-30", Attempts = 1 }, CancellationToken.None);
        var beat = new DateTime(2026, 11, 30, 8, 0, 0, DateTimeKind.Utc);
        await heartbeat.WriteAsync(beat, CancellationToken.None);

        var settings = await store.ReadAsync(CancellationToken.None);
        Assert.Equal(SmtpSecurity.SslOnConnect, settings.Security);
        Assert.Equal("cipher", settings.ProtectedPassword);
        Assert.Equal(new[] { "ops@example.com" }, settings.Recipients);
        Assert.Equal("2026-11-30", (await store.ReadStateAsync(CancellationToken.None)).ScheduledDate);
        Assert.Equal(beat, await heartbeat.ReadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task HistoryStore_GetSince_ReturnsRunsFromTheWindow()
    {
        using var dir = new TempDirectory();
        var store = new SqliteImportHistoryStore(dir.Combine("import-history.db"));
        foreach (var hoursAgo in new[] { 30, 20, 2 })
        {
            await store.AddAsync(new ImportRunResult
            {
                Environment = "PROD",
                Company = "KFT",
                BankModule = "MNB",
                StartedAtUtc = Now.AddHours(-hoursAgo),
                Status = ImportRunStatus.Success
            }, CancellationToken.None);
        }

        var runs = await store.GetSinceAsync(Now.AddHours(-24), 100, CancellationToken.None);

        Assert.Equal(2, runs.Count);
        Assert.True(runs[0].StartedAtUtc < runs[1].StartedAtUtc);
    }
}
