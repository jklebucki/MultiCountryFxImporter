using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using MultiCountryFxImporter.Api.Models;
using MultiCountryFxImporter.Api.Services.Email;
using MultiCountryFxImporter.Core.Interfaces;
using MultiCountryFxImporter.Core.Models;

namespace MultiCountryFxImporter.Api.Controllers;

/// <summary>
/// SMTP server and daily report settings (Admin → E-mail). The SMTP password is write-only: it is encrypted on save
/// and never returned (only <c>hasPassword</c>).
/// </summary>
[ApiController]
[Route("api/admin/email")]
[Authorize(Roles = "Admin")]
public class EmailSettingsController : ControllerBase
{
    private readonly IEmailNotificationSettingsStore _store;
    private readonly ISecretProtector _secretProtector;
    private readonly SmtpMailer _mailer;
    private readonly DailyReportService _reportService;
    private readonly UserManager<IdentityUser> _userManager;
    private readonly SmtpOptions _legacyOptions;
    private readonly ILogger<EmailSettingsController> _logger;

    public EmailSettingsController(
        IEmailNotificationSettingsStore store,
        ISecretProtector secretProtector,
        SmtpMailer mailer,
        DailyReportService reportService,
        UserManager<IdentityUser> userManager,
        IOptions<SmtpOptions> legacyOptions,
        ILogger<EmailSettingsController> logger)
    {
        _store = store;
        _secretProtector = secretProtector;
        _mailer = mailer;
        _reportService = reportService;
        _userManager = userManager;
        _legacyOptions = legacyOptions.Value;
        _logger = logger;
    }

    [HttpGet]
    public async Task<ActionResult<EmailSettingsResponse>> Get(CancellationToken cancellationToken)
        => Ok(await BuildResponseAsync(cancellationToken));

    [HttpPut]
    public async Task<ActionResult<EmailSettingsResponse>> Put([FromBody] EmailSettingsUpdate update, CancellationToken cancellationToken)
    {
        var current = await _store.ReadAsync(cancellationToken);
        var recipients = (update.Recipients ?? new List<string>())
            .SelectMany(SmtpMailer.SplitAddresses)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var errors = Validate(update, recipients);
        if (errors.Count > 0)
        {
            return BadRequest(new { errors });
        }

        var settings = new EmailNotificationSettings
        {
            Host = update.Host?.Trim() ?? string.Empty,
            Port = update.Port,
            Security = update.Security,
            AllowInvalidCertificate = update.AllowInvalidCertificate,
            Username = Clean(update.Username),
            ProtectedPassword = current.ProtectedPassword,
            FromAddress = update.FromAddress?.Trim() ?? string.Empty,
            FromName = string.IsNullOrWhiteSpace(update.FromName) ? "FX Importer" : update.FromName.Trim(),
            ReplyTo = Clean(update.ReplyTo),
            TimeoutSeconds = update.TimeoutSeconds,
            DailyReportEnabled = update.DailyReportEnabled,
            DailyReportTime = NormalizeTime(update.DailyReportTime) ?? "07:00",
            Recipients = recipients,
            InstanceName = string.IsNullOrWhiteSpace(update.InstanceName) ? "FX Importer" : update.InstanceName.Trim(),
            ApplicationUrl = Clean(update.ApplicationUrl)?.TrimEnd('/')
        };

        if (!string.IsNullOrEmpty(update.Password))
        {
            settings.ProtectedPassword = _secretProtector.Protect(update.Password);
        }
        else if (update.ClearPassword)
        {
            settings.ProtectedPassword = null;
        }

        await _store.SaveAsync(settings, cancellationToken);
        // Never log the password; only whether it changed.
        _logger.LogInformation(
            "E-mail settings saved by {User}: {Host}:{Port} ({Security}), daily report {Enabled} at {Time} to {Count} recipient(s); password {PasswordChange}.",
            User.Identity?.Name,
            settings.Host,
            settings.Port,
            settings.Security,
            settings.DailyReportEnabled ? "on" : "off",
            settings.DailyReportTime,
            settings.Recipients.Count,
            !string.IsNullOrEmpty(update.Password) ? "changed" : update.ClearPassword ? "cleared" : "unchanged");

        return Ok(await BuildResponseAsync(cancellationToken));
    }

    /// <summary>Sends a short test message with the saved settings.</summary>
    [HttpPost("test")]
    public async Task<ActionResult<EmailActionResult>> Test([FromBody] TestEmailRequest? request, CancellationToken cancellationToken)
    {
        var settings = await _store.ReadAsync(cancellationToken);
        if (!settings.IsSmtpConfigured)
        {
            return BadRequest(new { message = "Save the SMTP server and sender address first." });
        }

        var to = request?.To?.Trim();
        if (string.IsNullOrWhiteSpace(to))
        {
            var user = await _userManager.GetUserAsync(User);
            to = user?.Email;
        }

        if (!SmtpMailer.TryParseAddress(to, out _))
        {
            return BadRequest(new { message = "Enter a valid recipient address for the test message." });
        }

        try
        {
            await _mailer.SendAsync(settings, new[] { to! }, TestMessage(settings, User.Identity?.Name), cancellationToken);
            return Ok(new EmailActionResult(true, $"Test message sent to {to}. Check the inbox (and the spam folder)."));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "SMTP test to {Recipient} failed.", to);
            return Ok(new EmailActionResult(false, ex.Message));
        }
    }

    /// <summary>Sends the daily report now to the configured recipients (does not change the daily schedule).</summary>
    [HttpPost("send-report")]
    public async Task<ActionResult<EmailActionResult>> SendReport(CancellationToken cancellationToken)
    {
        var delivery = await _reportService.SendAsync(manual: true, cancellationToken);
        return Ok(new EmailActionResult(
            delivery.Success,
            delivery.Success ? $"Report \"{delivery.Subject}\" sent to {string.Join(", ", delivery.Recipients)}." : delivery.Message ?? "Not sent.",
            delivery));
    }

    /// <summary>The report as it would be sent now (status from the 5-minute cache).</summary>
    [HttpGet("preview")]
    public async Task<ActionResult<ReportPreview>> Preview(CancellationToken cancellationToken)
    {
        var (report, content) = await _reportService.PreviewAsync(cancellationToken);
        return Ok(new ReportPreview(content.Subject, content.HtmlBody, content.TextBody, report.ErrorCount, report.WarningCount));
    }

    private async Task<EmailSettingsResponse> BuildResponseAsync(CancellationToken cancellationToken)
    {
        var settings = await _store.ReadAsync(cancellationToken);
        var state = await _store.ReadStateAsync(cancellationToken);
        var user = await _userManager.GetUserAsync(User);
        var now = DateTimeOffset.Now;
        return new EmailSettingsResponse(
            new EmailSettingsDto
            {
                Host = settings.Host,
                Port = settings.Port,
                Security = settings.Security,
                AllowInvalidCertificate = settings.AllowInvalidCertificate,
                Username = settings.Username,
                HasPassword = !string.IsNullOrWhiteSpace(settings.ProtectedPassword),
                FromAddress = settings.FromAddress,
                FromName = settings.FromName,
                ReplyTo = settings.ReplyTo,
                TimeoutSeconds = settings.TimeoutSeconds,
                DailyReportEnabled = settings.DailyReportEnabled,
                DailyReportTime = settings.DailyReportTime,
                Recipients = settings.Recipients,
                InstanceName = settings.InstanceName,
                ApplicationUrl = settings.ApplicationUrl
            },
            state,
            $"{TimeZoneInfo.Local.Id} (UTC{(now.Offset < TimeSpan.Zero ? "-" : "+")}{now.Offset.Duration():hh\\:mm})",
            now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            !settings.IsSmtpConfigured && !string.IsNullOrWhiteSpace(_legacyOptions.Host),
            user?.Email);
    }

    private static List<string> Validate(EmailSettingsUpdate update, IReadOnlyList<string> recipients)
    {
        var errors = new List<string>();
        var hasHost = !string.IsNullOrWhiteSpace(update.Host);
        if (hasHost && Uri.CheckHostName(update.Host!.Trim()) == UriHostNameType.Unknown)
        {
            errors.Add("SMTP server: enter a host name or IP address (no protocol or port).");
        }

        if (update.Port is < 1 or > 65535)
        {
            errors.Add("Port must be between 1 and 65535.");
        }

        if (update.TimeoutSeconds is < 5 or > 300)
        {
            errors.Add("Timeout must be between 5 and 300 seconds.");
        }

        if (!string.IsNullOrWhiteSpace(update.FromAddress) && !SmtpMailer.TryParseAddress(update.FromAddress, out _))
        {
            errors.Add($"Sender address '{update.FromAddress}' is not valid.");
        }

        if (hasHost && string.IsNullOrWhiteSpace(update.FromAddress))
        {
            errors.Add("Sender address is required.");
        }

        if (!string.IsNullOrWhiteSpace(update.ReplyTo) && !SmtpMailer.TryParseAddress(update.ReplyTo, out _))
        {
            errors.Add($"Reply-To address '{update.ReplyTo}' is not valid.");
        }

        foreach (var recipient in recipients.Where(recipient => !SmtpMailer.TryParseAddress(recipient, out _)))
        {
            errors.Add($"Recipient '{recipient}' is not a valid e-mail address.");
        }

        if (recipients.Count > 50)
        {
            errors.Add("At most 50 recipients.");
        }

        if (NormalizeTime(update.DailyReportTime) is null)
        {
            errors.Add("Daily report time must be HH:mm (server time).");
        }

        if (!string.IsNullOrWhiteSpace(update.ApplicationUrl) &&
            (!Uri.TryCreate(update.ApplicationUrl.Trim(), UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps)))
        {
            errors.Add("Application URL must be an absolute http(s) address.");
        }

        if (update.DailyReportEnabled)
        {
            if (!hasHost)
            {
                errors.Add("The daily report needs an SMTP server.");
            }

            if (recipients.Count == 0)
            {
                errors.Add("The daily report needs at least one recipient.");
            }
        }

        return errors;
    }

    private static string? NormalizeTime(string? value)
        => TimeOnly.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? time.ToString("HH:mm", CultureInfo.InvariantCulture)
            : null;

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static MailContent TestMessage(EmailNotificationSettings settings, string? userName)
    {
        var instance = string.IsNullOrWhiteSpace(settings.InstanceName) ? "FX Importer" : settings.InstanceName;
        var subject = $"{instance}: SMTP test message";
        var sentAt = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);
        var lines = new (string Label, string Value)[]
        {
            ("SMTP server", $"{settings.Host}:{settings.Port} ({settings.Security})"),
            ("Sender", $"{settings.FromName} <{settings.FromAddress}>"),
            ("Requested by", userName ?? "–"),
            ("Sent at", $"{sentAt} from {Environment.MachineName}")
        };

        const string font = "-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,Helvetica,Arial,sans-serif";
        var rows = string.Concat(lines.Select(line =>
            $"<tr><td style=\"padding:6px 12px 6px 0;color:#64748b;white-space:nowrap;\">{WebUtility.HtmlEncode(line.Label)}</td>" +
            $"<td style=\"padding:6px 0;color:#0f172a;\">{WebUtility.HtmlEncode(line.Value)}</td></tr>"));
        var html =
            "<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">" +
            $"<meta name=\"color-scheme\" content=\"light\"><title>{WebUtility.HtmlEncode(subject)}</title></head>" +
            "<body style=\"margin:0;padding:0;background-color:#f1f5f9;\">" +
            "<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\" style=\"background-color:#f1f5f9;\"><tr><td align=\"center\" style=\"padding:24px 12px;\">" +
            $"<table role=\"presentation\" width=\"560\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\" style=\"width:100%;max-width:560px;background-color:#ffffff;border:1px solid #e2e8f0;border-radius:10px;font-family:{font};\">" +
            $"<tr><td style=\"background-color:#0f172a;border-radius:10px 10px 0 0;padding:18px 24px;color:#ffffff;font-size:18px;font-weight:600;\">{WebUtility.HtmlEncode(instance)}</td></tr>" +
            "<tr><td style=\"padding:20px 24px;font-size:14px;line-height:21px;color:#334155;\">" +
            "<p style=\"margin:0 0 12px 0;\">This test message confirms that the e-mail settings work. The daily import report will be delivered the same way.</p>" +
            $"<table role=\"presentation\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\" style=\"font-size:13px;\">{rows}</table>" +
            "</td></tr></table></td></tr></table></body></html>";
        var text = $"{instance}\n\nThis test message confirms that the e-mail settings work. The daily import report will be delivered the same way.\n\n" +
                   string.Join("\n", lines.Select(line => $"{line.Label}: {line.Value}")) + "\n";
        return new MailContent(subject, html, text);
    }
}

public sealed class EmailSettingsDto
{
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 587;
    public SmtpSecurity Security { get; set; } = SmtpSecurity.StartTls;
    public bool AllowInvalidCertificate { get; set; }
    public string? Username { get; set; }
    public bool HasPassword { get; set; }
    public string FromAddress { get; set; } = string.Empty;
    public string FromName { get; set; } = "FX Importer";
    public string? ReplyTo { get; set; }
    public int TimeoutSeconds { get; set; } = 30;
    public bool DailyReportEnabled { get; set; }
    public string DailyReportTime { get; set; } = "07:00";
    public List<string> Recipients { get; set; } = new();
    public string InstanceName { get; set; } = "FX Importer";
    public string? ApplicationUrl { get; set; }
}

public sealed class EmailSettingsUpdate
{
    public string? Host { get; set; }
    public int Port { get; set; } = 587;
    public SmtpSecurity Security { get; set; } = SmtpSecurity.StartTls;
    public bool AllowInvalidCertificate { get; set; }
    public string? Username { get; set; }

    /// <summary>New password; empty keeps the stored one.</summary>
    public string? Password { get; set; }
    public bool ClearPassword { get; set; }
    public string? FromAddress { get; set; }
    public string? FromName { get; set; }
    public string? ReplyTo { get; set; }
    public int TimeoutSeconds { get; set; } = 30;
    public bool DailyReportEnabled { get; set; }
    public string? DailyReportTime { get; set; }
    public List<string>? Recipients { get; set; }
    public string? InstanceName { get; set; }
    public string? ApplicationUrl { get; set; }
}

public sealed class TestEmailRequest
{
    public string? To { get; set; }
}

public sealed record EmailSettingsResponse(
    EmailSettingsDto Settings,
    DailyReportState State,
    string ServerTimeZone,
    string ServerTimeNow,
    bool UsingLegacyAppSettingsSmtp,
    string? CurrentUserEmail);

public sealed record EmailActionResult(bool Success, string Message, DailyReportDelivery? Delivery = null);

public sealed record ReportPreview(string Subject, string Html, string Text, int ErrorCount, int WarningCount);
