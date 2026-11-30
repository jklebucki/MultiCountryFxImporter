using System.Net;
using System.Text.RegularExpressions;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using MultiCountryFxImporter.Core.Interfaces;
using MultiCountryFxImporter.Core.Models;

namespace MultiCountryFxImporter.Api.Services.Email;

/// <summary>A ready-to-send message: always HTML plus a plain-text alternative (multipart/alternative).</summary>
public sealed record MailContent(string Subject, string HtmlBody, string TextBody, bool HighImportance = false);

/// <summary>
/// Sends mail through the SMTP server configured on the Admin → E-mail page (MailKit).
/// The messages are built to pass common spam filters: multipart/alternative (text + HTML), a Message-ID in the
/// sender's domain, a real Date, UTF-8 headers and RFC 3834 <c>Auto-Submitted</c> so mail servers do not
/// answer them with out-of-office replies. SPF / DKIM / DMARC for the sender domain still have to be set up
/// on the mail server side; they matter more than anything in the message itself.
/// </summary>
public sealed partial class SmtpMailer
{
    private readonly ISecretProtector _secretProtector;
    private readonly ILogger<SmtpMailer> _logger;

    public SmtpMailer(ISecretProtector secretProtector, ILogger<SmtpMailer> logger)
    {
        _secretProtector = secretProtector;
        _logger = logger;
    }

    /// <summary>Sends with the stored settings; the encrypted password is decrypted here.</summary>
    public Task SendAsync(EmailNotificationSettings settings, IReadOnlyCollection<string> recipients, MailContent content, CancellationToken cancellationToken)
        => SendAsync(settings, DecryptPassword(settings), recipients, content, cancellationToken);

    public async Task SendAsync(
        EmailNotificationSettings settings,
        string? password,
        IReadOnlyCollection<string> recipients,
        MailContent content,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(settings.Host))
        {
            throw new InvalidOperationException("SMTP host is not configured.");
        }

        if (!TryParseAddress(settings.FromAddress, out var fromAddress))
        {
            throw new InvalidOperationException("The sender (From) address is missing or invalid.");
        }

        var to = new List<MailboxAddress>();
        foreach (var recipient in recipients)
        {
            if (!TryParseAddress(recipient, out var address))
            {
                throw new InvalidOperationException($"Invalid recipient address '{recipient}'.");
            }

            to.Add(address);
        }

        if (to.Count == 0)
        {
            throw new InvalidOperationException("No recipients.");
        }

        using var message = BuildMessage(settings, fromAddress, to, content);

        using var client = new SmtpClient
        {
            Timeout = Math.Clamp(settings.TimeoutSeconds, 5, 300) * 1000
        };
        if (settings.AllowInvalidCertificate)
        {
            client.ServerCertificateValidationCallback = (_, _, _, _) => true;
        }

        var security = settings.Security switch
        {
            SmtpSecurity.None => SecureSocketOptions.None,
            SmtpSecurity.StartTls => SecureSocketOptions.StartTls,
            SmtpSecurity.SslOnConnect => SecureSocketOptions.SslOnConnect,
            _ => SecureSocketOptions.Auto
        };

        await client.ConnectAsync(settings.Host.Trim(), settings.Port, security, cancellationToken);
        if (!string.IsNullOrWhiteSpace(settings.Username))
        {
            await client.AuthenticateAsync(new NetworkCredential(settings.Username.Trim(), password ?? string.Empty), cancellationToken);
        }

        await client.SendAsync(new MailKit.SendRequest(message), cancellationToken);
        await client.DisconnectAsync(true, cancellationToken);

        _logger.LogInformation(
            "E-mail '{Subject}' sent via {Host}:{Port} to {Recipients}.",
            content.Subject,
            settings.Host,
            settings.Port,
            string.Join(", ", to.Select(address => address.Address)));
    }

    internal static MimeMessage BuildMessage(
        EmailNotificationSettings settings,
        MailboxAddress fromAddress,
        IReadOnlyCollection<MailboxAddress> to,
        MailContent content)
    {
        var message = new MimeMessage();
        var fromName = string.IsNullOrWhiteSpace(settings.FromName) ? fromAddress.Address : settings.FromName.Trim();
        message.From.Add(new MailboxAddress(fromName, fromAddress.Address));
        message.To.AddRange(to);
        if (TryParseAddress(settings.ReplyTo, out var replyTo))
        {
            message.ReplyTo.Add(replyTo);
        }

        message.Subject = content.Subject;
        message.Date = DateTimeOffset.Now;
        var domain = fromAddress.Address[(fromAddress.Address.LastIndexOf('@') + 1)..];
        message.MessageId = MimeKit.Utils.MimeUtils.GenerateMessageId(domain);
        // RFC 3834: machine-generated; suppresses out-of-office / auto replies (Exchange uses X-Auto-Response-Suppress).
        message.Headers.Add("Auto-Submitted", "auto-generated");
        message.Headers.Add("X-Auto-Response-Suppress", "All");
        if (content.HighImportance)
        {
            message.Importance = MessageImportance.High;
        }

        var body = new BodyBuilder
        {
            TextBody = content.TextBody,
            HtmlBody = content.HtmlBody
        };
        message.Body = body.ToMessageBody();
        return message;
    }

    public string? DecryptPassword(EmailNotificationSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.ProtectedPassword))
        {
            return null;
        }

        try
        {
            return _secretProtector.Unprotect(settings.ProtectedPassword);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("The stored SMTP password cannot be decrypted (key ring changed?). Enter it again.", ex);
        }
    }

    public static bool TryParseAddress(string? value, out MailboxAddress address)
    {
        address = null!;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        if (!MailboxAddress.TryParse(value.Trim(), out var parsed) ||
            parsed is null ||
            !SimpleAddress().IsMatch(parsed.Address))
        {
            return false;
        }

        address = parsed;
        return true;
    }

    /// <summary>Splits a list typed by the user (comma, semicolon, whitespace or new line separated).</summary>
    public static List<string> SplitAddresses(string? value)
        => (value ?? string.Empty)
            .Split(new[] { ',', ';', '\n', '\r', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>Plain-text version of a simple HTML body (for messages that only come as HTML).</summary>
    public static string HtmlToText(string html)
    {
        var text = BreakTags().Replace(html, "\n");
        text = LinkTags().Replace(text, "$2 ($1)");
        text = AnyTag().Replace(text, string.Empty);
        text = WebUtility.HtmlDecode(text);
        return MultipleBlankLines().Replace(text, "\n\n").Trim();
    }

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+$")]
    private static partial Regex SimpleAddress();

    [GeneratedRegex(@"<\s*(br|/p|/div|/tr|/h[1-6]|/li)\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex BreakTags();

    [GeneratedRegex("<a\\s[^>]*href\\s*=\\s*[\"']([^\"']*)[\"'][^>]*>(.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex LinkTags();

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex AnyTag();

    [GeneratedRegex(@"\n\s*\n(\s*\n)+")]
    private static partial Regex MultipleBlankLines();
}
