using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.Extensions.Options;
using MultiCountryFxImporter.Api.Models;
using MultiCountryFxImporter.Api.Services.Email;
using MultiCountryFxImporter.Core.Interfaces;
using MultiCountryFxImporter.Core.Models;

namespace MultiCountryFxImporter.Api.Services;

/// <summary>
/// Account e-mails (password reset). Uses the SMTP server configured on the Admin → E-mail page; when none is
/// configured there, the legacy <c>Smtp</c> section of appsettings is used.
/// </summary>
public class SmtpEmailSender : IEmailSender
{
    private readonly SmtpOptions _options;
    private readonly IEmailNotificationSettingsStore _settingsStore;
    private readonly SmtpMailer _mailer;

    public SmtpEmailSender(IOptions<SmtpOptions> options, IEmailNotificationSettingsStore settingsStore, SmtpMailer mailer)
    {
        _options = options.Value;
        _settingsStore = settingsStore;
        _mailer = mailer;
    }

    public async Task SendEmailAsync(string email, string subject, string htmlMessage)
    {
        var content = new MailContent(subject, htmlMessage, SmtpMailer.HtmlToText(htmlMessage));
        var settings = await _settingsStore.ReadAsync(CancellationToken.None);
        if (settings.IsSmtpConfigured)
        {
            await _mailer.SendAsync(settings, new[] { email }, content, CancellationToken.None);
            return;
        }

        if (string.IsNullOrWhiteSpace(_options.Host))
        {
            throw new InvalidOperationException("SMTP is not configured (Admin → E-mail).");
        }

        var legacy = new EmailNotificationSettings
        {
            Host = _options.Host,
            Port = _options.Port,
            Security = _options.EnableSsl ? SmtpSecurity.Auto : SmtpSecurity.None,
            Username = _options.Username,
            FromAddress = string.IsNullOrWhiteSpace(_options.FromAddress) ? _options.Username ?? string.Empty : _options.FromAddress,
            FromName = _options.FromName
        };
        await _mailer.SendAsync(legacy, _options.Password, new[] { email }, content, CancellationToken.None);
    }
}
