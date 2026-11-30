using System.Text.Json.Serialization;

namespace MultiCountryFxImporter.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SmtpSecurity
{
    /// <summary>SSL on connect for port 465, STARTTLS when the server offers it on other ports.</summary>
    Auto,

    /// <summary>Plain connection (internal relays only).</summary>
    None,

    /// <summary>Plain connection upgraded with STARTTLS (required); usually port 587.</summary>
    StartTls,

    /// <summary>TLS from the first byte (implicit TLS); usually port 465.</summary>
    SslOnConnect
}

/// <summary>
/// SMTP server and daily report settings, edited on the Admin → E-mail page and stored in importer.db.
/// The password is kept encrypted (<see cref="ProtectedPassword"/>) and never returned by the API.
/// </summary>
public sealed class EmailNotificationSettings
{
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 587;
    public SmtpSecurity Security { get; set; } = SmtpSecurity.StartTls;

    /// <summary>Accept TLS certificates that do not validate (self-signed internal relays). Not recommended.</summary>
    public bool AllowInvalidCertificate { get; set; }

    public string? Username { get; set; }
    public string? ProtectedPassword { get; set; }
    public string FromAddress { get; set; } = string.Empty;
    public string FromName { get; set; } = "FX Importer";
    public string? ReplyTo { get; set; }
    public int TimeoutSeconds { get; set; } = 30;

    public bool DailyReportEnabled { get; set; }

    /// <summary>Server local time (HH:mm) of the daily report.</summary>
    public string DailyReportTime { get; set; } = "07:00";

    public List<string> Recipients { get; set; } = new();

    /// <summary>Name of this installation in the subject and header, e.g. "FX Importer PROD".</summary>
    public string InstanceName { get; set; } = "FX Importer";

    /// <summary>Optional public URL of the application, linked from the report.</summary>
    public string? ApplicationUrl { get; set; }

    [JsonIgnore]
    public bool IsSmtpConfigured => !string.IsNullOrWhiteSpace(Host) && !string.IsNullOrWhiteSpace(FromAddress);
}

/// <summary>Outcome of the scheduled daily report (one per server-local day).</summary>
public sealed class DailyReportState
{
    /// <summary>Server-local date of the last scheduled report attempt (yyyy-MM-dd).</summary>
    public string? ScheduledDate { get; set; }
    public int Attempts { get; set; }
    public DateTime? LastAttemptUtc { get; set; }
    public DailyReportDelivery? LastDelivery { get; set; }
}

public sealed class DailyReportDelivery
{
    public DateTime AttemptedAtUtc { get; set; }
    public bool Success { get; set; }
    public bool Manual { get; set; }
    public string Subject { get; set; } = string.Empty;
    public List<string> Recipients { get; set; } = new();
    public int ErrorCount { get; set; }
    public int WarningCount { get; set; }
    public string? Message { get; set; }
}
