using System.Globalization;
using System.Net;
using System.Text;
using MultiCountryFxImporter.Core.Models;

namespace MultiCountryFxImporter.Api.Services.Email;

/// <summary>
/// Renders the daily report as an e-mail: subject, HTML and a plain-text alternative.
/// The HTML follows e-mail client conventions (table layout, inline styles, no scripts, no remote images or
/// fonts, light colour scheme, hidden preheader) so it renders the same in Outlook, Gmail and mobile clients and
/// does not trip content-based spam filters.
/// </summary>
public static class DailyReportRenderer
{
    private const string FontStack = "-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,Helvetica,Arial,sans-serif";

    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;

    /// <summary>
    /// "ERRORS (n) | …" when the report has errors, so the operator sees the problem in the inbox list.
    /// Without errors the word does not appear at all.
    /// </summary>
    public static string Subject(DailyReport report)
    {
        var date = report.ToLocal(report.GeneratedAtUtc).ToString("yyyy-MM-dd", Culture);
        var title = $"{report.InstanceName} daily import report {date}";
        if (report.HasErrors)
        {
            return $"ERRORS ({report.ErrorCount}) | {title}";
        }

        return report.WarningCount > 0
            ? $"{title} | OK, {report.WarningCount} {Plural(report.WarningCount, "warning")}"
            : $"{title} | all OK";
    }

    public static MailContent Render(DailyReport report)
        => new(Subject(report), Html(report), Text(report), HighImportance: report.HasErrors);

    public static string Html(DailyReport report)
    {
        var generatedLocal = report.ToLocal(report.GeneratedAtUtc);
        var (accent, accentBg, accentBorder) = Palette(report.HasErrors ? ReportLevel.Error : report.WarningCount > 0 ? ReportLevel.Warning : ReportLevel.Ok);
        var okScheduled = report.ScheduledRuns.Count(row => row.Level is ReportLevel.Ok or ReportLevel.Info);
        var imported = report.ScheduledRuns.Sum(row => row.Run?.SuccessfulRates ?? 0);
        var headline = Headline(report);

        var html = new StringBuilder(16_000);
        html.Append("<!DOCTYPE html>\n<html lang=\"en\" xmlns=\"http://www.w3.org/1999/xhtml\">\n<head>\n")
            .Append("<meta charset=\"utf-8\">\n")
            .Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n")
            .Append("<meta name=\"x-apple-disable-message-reformatting\">\n")
            .Append("<meta name=\"color-scheme\" content=\"light\">\n")
            .Append("<meta name=\"supported-color-schemes\" content=\"light\">\n")
            .Append("<title>").Append(E(Subject(report))).Append("</title>\n")
            .Append("</head>\n")
            .Append("<body style=\"margin:0;padding:0;background-color:#f1f5f9;-webkit-text-size-adjust:100%;\">\n");

        // Preheader: the summary line shown next to the subject in the inbox list.
        html.Append("<div style=\"display:none;max-height:0;overflow:hidden;mso-hide:all;font-size:1px;line-height:1px;color:#f1f5f9;\">")
            .Append(E(Preheader(report)))
            .Append("</div>\n");

        html.Append("<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\" style=\"background-color:#f1f5f9;\">\n<tr><td align=\"center\" style=\"padding:24px 12px;\">\n")
            .Append("<table role=\"presentation\" width=\"680\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\" style=\"width:100%;max-width:680px;background-color:#ffffff;border:1px solid #e2e8f0;border-radius:10px;border-collapse:separate;\">\n");

        // Header
        html.Append("<tr><td style=\"background-color:#0f172a;border-radius:10px 10px 0 0;padding:22px 28px;font-family:").Append(FontStack).Append(";\">")
            .Append("<div style=\"font-size:11px;letter-spacing:2px;text-transform:uppercase;color:#a5b4fc;\">Daily import report</div>")
            .Append("<div style=\"font-size:22px;line-height:30px;font-weight:600;color:#ffffff;margin-top:4px;\">").Append(E(report.InstanceName)).Append("</div>")
            .Append("<div style=\"font-size:13px;color:#cbd5e1;margin-top:2px;\">")
            .Append(E(generatedLocal.ToString("dddd, d MMMM yyyy, HH:mm", Culture))).Append(" (").Append(E(TimeZoneLabel(report))).Append(")</div>")
            .Append("</td></tr>\n");

        // Status banner
        html.Append("<tr><td style=\"padding:20px 28px 0 28px;font-family:").Append(FontStack).Append(";\">")
            .Append("<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\"><tr>")
            .Append("<td style=\"background-color:").Append(accentBg).Append(";border:1px solid ").Append(accentBorder)
            .Append(";border-left:5px solid ").Append(accent).Append(";border-radius:6px;padding:14px 16px;\">")
            .Append("<div style=\"font-size:17px;line-height:24px;font-weight:600;color:").Append(accent).Append(";\">").Append(E(headline)).Append("</div>")
            .Append("<div style=\"font-size:13px;line-height:20px;color:#334155;margin-top:2px;\">")
            .Append(E($"Previous import cycle and service status, checked {generatedLocal:HH:mm} on {report.ServerName}."))
            .Append("</div></td></tr></table></td></tr>\n");

        // KPI tiles
        html.Append("<tr><td style=\"padding:16px 22px 4px 22px;font-family:").Append(FontStack).Append(";\">")
            .Append("<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\"><tr>");
        AppendKpi(html, "Scheduled imports OK", $"{okScheduled} / {report.ScheduledRuns.Count}", okScheduled == report.ScheduledRuns.Count ? "#047857" : "#0f172a");
        AppendKpi(html, "Rates imported", imported.ToString("N0", Culture), "#0f172a");
        AppendKpi(html, "Errors", report.ErrorCount.ToString(Culture), report.ErrorCount > 0 ? "#b91c1c" : "#0f172a");
        AppendKpi(html, "Warnings", report.WarningCount.ToString(Culture), report.WarningCount > 0 ? "#b45309" : "#0f172a");
        html.Append("</tr></table></td></tr>\n");

        // Attention required
        var issues = report.Issues
            .Where(issue => issue.Level is ReportLevel.Error or ReportLevel.Warning)
            .OrderByDescending(issue => issue.Level)
            .ToList();
        if (issues.Count > 0)
        {
            AppendSectionTitle(html, "Attention required");
            html.Append("<tr><td style=\"padding:0 28px;font-family:").Append(FontStack).Append(";\">");
            foreach (var issue in issues)
            {
                var (color, bg, border) = Palette(issue.Level);
                html.Append("<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\" style=\"margin:0 0 8px 0;\"><tr>")
                    .Append("<td style=\"background-color:").Append(bg).Append(";border:1px solid ").Append(border)
                    .Append(";border-left:4px solid ").Append(color).Append(";border-radius:6px;padding:10px 14px;\">")
                    .Append("<div style=\"font-size:14px;line-height:20px;font-weight:600;color:").Append(color).Append(";\">")
                    .Append(issue.Level == ReportLevel.Error ? "Error: " : "Warning: ").Append(E(issue.Title)).Append("</div>");
                if (!string.IsNullOrWhiteSpace(issue.Detail))
                {
                    html.Append("<div style=\"font-size:13px;line-height:19px;color:#334155;margin-top:2px;\">").Append(E(Shorten(issue.Detail, 400))).Append("</div>");
                }

                html.Append("</td></tr></table>");
            }

            html.Append("</td></tr>\n");
        }

        // Previous import cycle
        AppendSectionTitle(html, "Previous import cycle (scheduled imports)");
        html.Append("<tr><td style=\"padding:0 28px;font-family:").Append(FontStack).Append(";\">");
        if (report.ScheduledRuns.Count == 0)
        {
            AppendParagraph(html, "No scheduled imports are configured.");
        }
        else
        {
            AppendTableStart(html, "Company", "Env.", "Bank", "Due / started", "Status", "Rates");
            foreach (var row in report.ScheduledRuns)
            {
                var started = row.Run is null ? "–" : report.ToLocal(row.Run.StartedAtUtc).ToString("HH:mm", Culture);
                var due = row.DueLocal == default ? "–" : row.DueLocal.ToString("MM-dd HH:mm", Culture);
                html.Append("<tr>");
                AppendCell(html, $"<strong style=\"color:#0f172a;\">{E(row.Company)}</strong>" +
                                 (row.CompanyName != row.Company ? $"<br><span style=\"color:#64748b;font-size:12px;\">{E(row.CompanyName)}</span>" : string.Empty));
                AppendCell(html, E(row.Environment));
                AppendCell(html, E(row.Bank));
                AppendCell(html, $"{E(due)}<br><span style=\"color:#64748b;font-size:12px;\">started {E(started)}</span>", nowrap: true);
                AppendCell(html, Badge(row.Level, row.StatusText), nowrap: true);
                AppendCell(html, row.Run is null ? "–" : E(RatesText(row.Run)));
                html.Append("</tr>");
                if (!string.IsNullOrWhiteSpace(row.Note) && row.Level != ReportLevel.Ok)
                {
                    html.Append("<tr><td colspan=\"6\" style=\"padding:0 8px 10px 8px;border-bottom:1px solid #e2e8f0;font-size:12px;line-height:18px;color:#475569;\">")
                        .Append(E(Shorten(row.Note, 300))).Append("</td></tr>");
                }
            }

            html.Append("</table>");
        }

        html.Append("</td></tr>\n");

        // Services
        AppendSectionTitle(html, "Service status (now)");
        html.Append("<tr><td style=\"padding:0 28px;font-family:").Append(FontStack).Append(";\">");
        AppendTableStart(html, "Service", "Status", "Details");
        string? group = null;
        foreach (var service in report.Services)
        {
            if (service.Group != group)
            {
                group = service.Group;
                html.Append("<tr><td colspan=\"3\" style=\"padding:12px 8px 4px 8px;font-size:11px;letter-spacing:1px;text-transform:uppercase;color:#64748b;font-weight:600;\">")
                    .Append(E(group)).Append("</td></tr>");
            }

            html.Append("<tr>");
            AppendCell(html, $"<span style=\"color:#0f172a;\">{E(service.Name)}</span>");
            AppendCell(html, Badge(service.Level, service.StatusText), nowrap: true);
            AppendCell(html, string.IsNullOrWhiteSpace(service.Detail) ? "–" : E(Shorten(service.Detail, 250)));
            html.Append("</tr>");
        }

        html.Append("</table></td></tr>\n");

        // Manual imports
        AppendSectionTitle(html, "Manual imports (last 24 hours)");
        html.Append("<tr><td style=\"padding:0 28px;font-family:").Append(FontStack).Append(";\">");
        if (report.OtherRuns.Count == 0)
        {
            AppendParagraph(html, "None.");
        }
        else
        {
            AppendTableStart(html, "Started", "Company", "Env.", "Period", "Status", "Rates");
            foreach (var run in report.OtherRuns.Take(30))
            {
                html.Append("<tr>");
                AppendCell(html, E(report.ToLocal(run.StartedAtUtc).ToString("MM-dd HH:mm", Culture)) +
                                 (string.IsNullOrWhiteSpace(run.User) ? string.Empty : $"<br><span style=\"color:#64748b;font-size:12px;\">{E(run.User)}</span>"), nowrap: true);
                AppendCell(html, $"<strong style=\"color:#0f172a;\">{E(run.Company)}</strong>");
                AppendCell(html, E(run.Environment));
                AppendCell(html, E(PeriodText(run)));
                AppendCell(html, Badge(RunLevel(run.Status), RunStatusText(run.Status)), nowrap: true);
                AppendCell(html, E(RatesText(run)));
                html.Append("</tr>");
            }

            html.Append("</table>");
            if (report.OtherRuns.Count > 30)
            {
                AppendParagraph(html, $"… and {report.OtherRuns.Count - 30} more.");
            }
        }

        html.Append("</td></tr>\n");

        // Footer
        html.Append("<tr><td style=\"padding:24px 28px 26px 28px;font-family:").Append(FontStack).Append(";\">");
        if (report.ApplicationUrl is not null)
        {
            html.Append("<table role=\"presentation\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\" style=\"margin:0 0 18px 0;\"><tr>")
                .Append("<td style=\"background-color:#4f46e5;border-radius:6px;\">")
                .Append("<a href=\"").Append(E(report.ApplicationUrl)).Append("/\" style=\"display:inline-block;padding:10px 18px;font-size:14px;font-weight:600;color:#ffffff;text-decoration:none;\">Open the dashboard</a>")
                .Append("</td></tr></table>");
        }

        html.Append("<div style=\"border-top:1px solid #e2e8f0;padding-top:14px;font-size:12px;line-height:18px;color:#64748b;\">")
            .Append(E($"Automated daily report of {report.InstanceName} (server {report.ServerName}). "))
            .Append(E($"Import runs from {report.ToLocal(report.WindowStartUtc):yyyy-MM-dd HH:mm} to {generatedLocal:yyyy-MM-dd HH:mm}; times are server time ({TimeZoneLabel(report)}). "))
            .Append("Recipients are managed under Admin → E-mail.")
            .Append("</div></td></tr>\n");

        html.Append("</table>\n</td></tr>\n</table>\n</body>\n</html>\n");
        return html.ToString();
    }

    public static string Text(DailyReport report)
    {
        var generatedLocal = report.ToLocal(report.GeneratedAtUtc);
        var text = new StringBuilder(4_000);
        text.AppendLine($"{report.InstanceName} - daily import report");
        text.AppendLine($"{generatedLocal:yyyy-MM-dd HH:mm} ({TimeZoneLabel(report)}), server {report.ServerName}");
        text.AppendLine();
        text.AppendLine(Headline(report));
        text.AppendLine();

        var issues = report.Issues.Where(issue => issue.Level is ReportLevel.Error or ReportLevel.Warning).OrderByDescending(issue => issue.Level).ToList();
        if (issues.Count > 0)
        {
            text.AppendLine("ATTENTION REQUIRED");
            foreach (var issue in issues)
            {
                text.AppendLine($"- {(issue.Level == ReportLevel.Error ? "Error" : "Warning")}: {issue.Title}");
                if (!string.IsNullOrWhiteSpace(issue.Detail))
                {
                    text.AppendLine($"  {Shorten(issue.Detail, 400)}");
                }
            }

            text.AppendLine();
        }

        text.AppendLine("PREVIOUS IMPORT CYCLE (SCHEDULED IMPORTS)");
        if (report.ScheduledRuns.Count == 0)
        {
            text.AppendLine("No scheduled imports are configured.");
        }

        foreach (var row in report.ScheduledRuns)
        {
            var started = row.Run is null ? "-" : report.ToLocal(row.Run.StartedAtUtc).ToString("HH:mm", Culture);
            text.AppendLine($"- {row.Company} / {row.Environment} ({row.Bank}): {row.StatusText}; due {row.DueLocal:MM-dd HH:mm}, started {started}" +
                            (row.Run is null ? string.Empty : $"; {RatesText(row.Run)}"));
            if (!string.IsNullOrWhiteSpace(row.Note) && row.Level != ReportLevel.Ok)
            {
                text.AppendLine($"  {Shorten(row.Note, 300)}");
            }
        }

        text.AppendLine();
        text.AppendLine("SERVICE STATUS (NOW)");
        foreach (var service in report.Services)
        {
            text.AppendLine($"- {service.Group}: {service.Name}: {service.StatusText}" +
                            (string.IsNullOrWhiteSpace(service.Detail) ? string.Empty : $" ({Shorten(service.Detail, 250)})"));
        }

        text.AppendLine();
        text.AppendLine("MANUAL IMPORTS (LAST 24 HOURS)");
        if (report.OtherRuns.Count == 0)
        {
            text.AppendLine("None.");
        }

        foreach (var run in report.OtherRuns.Take(30))
        {
            text.AppendLine($"- {report.ToLocal(run.StartedAtUtc):MM-dd HH:mm} {run.Company} / {run.Environment} {PeriodText(run)}: {RunStatusText(run.Status)}; {RatesText(run)}" +
                            (string.IsNullOrWhiteSpace(run.User) ? string.Empty : $" ({run.User})"));
        }

        text.AppendLine();
        if (report.ApplicationUrl is not null)
        {
            text.AppendLine($"Dashboard: {report.ApplicationUrl}/");
        }

        text.AppendLine($"Automated daily report of {report.InstanceName}. Recipients are managed under Admin -> E-mail.");
        return text.ToString();
    }

    private static string Headline(DailyReport report)
    {
        if (report.HasErrors)
        {
            return $"{report.ErrorCount} {Plural(report.ErrorCount, "error")} {(report.ErrorCount == 1 ? "needs" : "need")} attention" +
                   (report.WarningCount > 0 ? $" ({report.WarningCount} {Plural(report.WarningCount, "warning")})" : string.Empty);
        }

        return report.WarningCount > 0
            ? $"No errors, {report.WarningCount} {Plural(report.WarningCount, "warning")}"
            : "All scheduled imports succeeded and all services are available";
    }

    private static string Preheader(DailyReport report)
    {
        var ok = report.ScheduledRuns.Count(row => row.Level is ReportLevel.Ok or ReportLevel.Info);
        var worker = report.Services.FirstOrDefault(service => service.Name.StartsWith("Worker", StringComparison.Ordinal));
        return $"{Headline(report)}. {ok} of {report.ScheduledRuns.Count} scheduled imports OK" +
               (worker is null ? "." : $", Worker {worker.StatusText.ToLowerInvariant()}.");
    }

    private static void AppendKpi(StringBuilder html, string label, string value, string color)
    {
        html.Append("<td width=\"25%\" valign=\"top\" style=\"padding:6px;\">")
            .Append("<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\"><tr>")
            .Append("<td style=\"background-color:#f8fafc;border:1px solid #e2e8f0;border-radius:6px;padding:10px 12px;font-family:").Append(FontStack).Append(";\">")
            .Append("<div style=\"font-size:11px;line-height:15px;color:#64748b;text-transform:uppercase;letter-spacing:0.5px;\">").Append(E(label)).Append("</div>")
            .Append("<div style=\"font-size:22px;line-height:30px;font-weight:600;color:").Append(color).Append(";\">").Append(E(value)).Append("</div>")
            .Append("</td></tr></table></td>");
    }

    private static void AppendSectionTitle(StringBuilder html, string title)
        => html.Append("<tr><td style=\"padding:22px 28px 8px 28px;font-family:").Append(FontStack)
            .Append(";font-size:15px;line-height:22px;font-weight:600;color:#0f172a;\">")
            .Append(E(title)).Append("</td></tr>\n");

    private static void AppendParagraph(StringBuilder html, string text)
        => html.Append("<p style=\"margin:0 0 8px 0;font-size:13px;line-height:20px;color:#475569;\">").Append(E(text)).Append("</p>");

    private static void AppendTableStart(StringBuilder html, params string[] headers)
    {
        html.Append("<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\" style=\"border-collapse:collapse;font-size:13px;line-height:19px;color:#334155;\"><tr>");
        foreach (var header in headers)
        {
            html.Append("<th align=\"left\" style=\"padding:6px 8px;border-bottom:2px solid #e2e8f0;font-size:11px;letter-spacing:0.5px;text-transform:uppercase;color:#64748b;font-weight:600;\">")
                .Append(E(header)).Append("</th>");
        }

        html.Append("</tr>");
    }

    private static void AppendCell(StringBuilder html, string innerHtml, bool nowrap = false)
        => html.Append("<td valign=\"top\" style=\"padding:8px;border-bottom:1px solid #f1f5f9;")
            .Append(nowrap ? "white-space:nowrap;" : string.Empty).Append("\">")
            .Append(innerHtml).Append("</td>");

    private static string Badge(ReportLevel level, string text)
    {
        var (color, bg, border) = Palette(level);
        return $"<span style=\"display:inline-block;padding:2px 9px;border-radius:10px;border:1px solid {border};background-color:{bg};color:{color};font-size:12px;font-weight:600;\">{E(text)}</span>";
    }

    private static (string Color, string Background, string Border) Palette(ReportLevel level) => level switch
    {
        ReportLevel.Error => ("#b91c1c", "#fef2f2", "#fecaca"),
        ReportLevel.Warning => ("#b45309", "#fffbeb", "#fde68a"),
        ReportLevel.Ok => ("#047857", "#ecfdf5", "#a7f3d0"),
        _ => ("#475569", "#f1f5f9", "#e2e8f0")
    };

    private static ReportLevel RunLevel(ImportRunStatus status) => status switch
    {
        ImportRunStatus.Success => ReportLevel.Ok,
        ImportRunStatus.NoData or ImportRunStatus.PartialSuccess => ReportLevel.Warning,
        ImportRunStatus.Preview => ReportLevel.Info,
        _ => ReportLevel.Error
    };

    private static string RunStatusText(ImportRunStatus status) => status switch
    {
        ImportRunStatus.PartialSuccess => "Partial",
        ImportRunStatus.NoData => "No data",
        _ => status.ToString()
    };

    private static string RatesText(ImportHistoryEntry run)
    {
        var parts = new List<string> { $"{run.SuccessfulRates} new" };
        if (run.AlreadyExistingRates > 0)
        {
            parts.Add($"{run.AlreadyExistingRates} existing");
        }

        if (run.FailedRates > 0)
        {
            parts.Add($"{run.FailedRates} failed");
        }

        return string.Join(" · ", parts);
    }

    private static string PeriodText(ImportHistoryEntry run) => run.Mode switch
    {
        ImportMode.Date when run.From is { } date => date.ToString("yyyy-MM-dd", Culture),
        ImportMode.Range when run.From is { } from && run.To is { } to => $"{from:yyyy-MM-dd} – {to:yyyy-MM-dd}",
        _ => "current"
    };

    private static string TimeZoneLabel(DailyReport report)
    {
        var offset = report.TimeZone.GetUtcOffset(report.GeneratedAtUtc);
        var sign = offset < TimeSpan.Zero ? "-" : "+";
        return $"UTC{sign}{offset.Duration():hh\\:mm}";
    }

    private static string Plural(int count, string word) => count == 1 ? word : word + "s";

    private static string Shorten(string value, int max)
    {
        var singleLine = value.ReplaceLineEndings(" ").Trim();
        return singleLine.Length <= max ? singleLine : singleLine[..(max - 1)] + "…";
    }

    private static string E(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);
}
