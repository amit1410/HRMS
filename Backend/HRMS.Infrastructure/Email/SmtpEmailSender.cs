using System.Net;
using System.Net.Mail;
using System.Net.Sockets;
using HRMS.Application.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HRMS.Infrastructure.Email;

/// <summary>Hostinger-ready SMTP adapter. Credentials are read only from configuration.</summary>
public sealed class SmtpEmailSender(
    IConfiguration configuration,
    ILogger<SmtpEmailSender> logger,
    string emailSection = "Email") : IEmailSender
{
    private readonly ISmtpEmailTransport transport = new SmtpClientEmailTransport();

    internal SmtpEmailSender(IConfiguration configuration, ISmtpEmailTransport transport)
        : this(configuration, NullLogger<SmtpEmailSender>.Instance)
    {
        this.transport = transport;
    }

    public async Task SendWelcomeInviteAsync(WelcomeEmailMessage message, CancellationToken cancellationToken = default)
    {
        var settings = ReadSettings();
        if (string.IsNullOrWhiteSpace(settings.Host) || string.IsNullOrWhiteSpace(settings.FromEmail))
            throw new InvalidOperationException("Email SMTP configuration is incomplete.");

        using var mail = new MailMessage
        {
            From = new MailAddress(settings.FromEmail, settings.FromName),
            Subject = $"Welcome to {message.TenantName} HRMS",
            Body = $"Hello {message.RecipientFirstName},\n\nSet your password here:\n{message.InviteUrl}\n\nThis link expires at {message.ExpiresAtUtc:O} UTC.\n\nPlease contact your administrator if you need help.",
            IsBodyHtml = false
        };
        mail.To.Add(message.RecipientEmail);
        await SendAsync(settings, mail, cancellationToken, includeServerResponse: false);
        var loopbackLink = Uri.TryCreate(message.InviteUrl, UriKind.Absolute, out var inviteUri)
            && (inviteUri.IsLoopback || inviteUri.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase));
        logger.LogInformation("Welcome invitation SMTP accepted an email. From {FromAddress}, Host {SmtpHost}, Port {SmtpPort}, LoopbackLink {LoopbackLink}.",
            mail.From!.Address, settings.Host, settings.Port, loopbackLink);
    }

    public async Task SendLeaveNotificationAsync(LeaveNotificationEmailMessage message, CancellationToken cancellationToken = default)
    {
        var settings = ReadSettings();
        if (string.IsNullOrWhiteSpace(settings.Host) || string.IsNullOrWhiteSpace(settings.FromEmail))
            throw new InvalidOperationException("Email SMTP configuration is incomplete.");
        using var mail = new MailMessage
        {
            From = new MailAddress(settings.FromEmail, settings.FromName),
            Subject = message.Subject,
            Body = message.Body,
            IsBodyHtml = false
        };
        mail.To.Add(message.RecipientEmail);
        await SendAsync(settings, mail, cancellationToken);
    }

    public async Task<string?> SendPasswordResetOtpAsync(OtpDeliveryMessage message, CancellationToken cancellationToken = default)
    {
        var settings = ReadSettings();
        if (string.IsNullOrWhiteSpace(settings.Host) || string.IsNullOrWhiteSpace(settings.FromEmail)) throw new InvalidOperationException("Email SMTP configuration is incomplete.");
        using var mail = new MailMessage
        {
            From = new MailAddress(settings.FromEmail, settings.FromName),
            Subject = $"{message.TenantName} HRMS Password Reset Code",
            Body = $"Hello {message.RecipientFirstName},\n\nYour verification code is: {message.Otp}\n\nThis code expires at {message.ExpiresAtUtc:O} UTC.\n\nIf you did not request a password reset, you can ignore this email.",
            IsBodyHtml = false
        };
        mail.To.Add(message.Destination);
        await SendAsync(settings, mail, cancellationToken, includeServerResponse: false);
        logger.LogInformation("Tenant recovery SMTP accepted an OTP email. From {FromAddress}, Host {SmtpHost}, Port {SmtpPort}.",
            mail.From!.Address, settings.Host, settings.Port);
        return null;
    }

    public Task SendPlatformUsernameReminderAsync(PlatformUsernameReminderMessage message, CancellationToken cancellationToken = default) =>
        SendPlatformMailAsync(message.RecipientEmail, "Platform administrator username reminder", $"Hello {WebUtility.HtmlEncode(message.DisplayName)},\n\nYour platform administrator username is: {message.Username}\n\nIf you did not request this, you can ignore this email.", cancellationToken);

    public Task SendPlatformPasswordResetAsync(PlatformPasswordResetEmailMessage message, CancellationToken cancellationToken = default) =>
        SendPlatformMailAsync(message.RecipientEmail, "Reset your platform administrator password", $"Hello {WebUtility.HtmlEncode(message.DisplayName)},\n\nReset your password using this link:\n{message.ResetUrl}\n\nThis link expires at {message.ExpiresAtUtc:O} UTC and can be used once. If you did not request this, you can ignore this email.", cancellationToken);

    public Task SendPlatformPasswordChangedAsync(PlatformPasswordChangedEmailMessage message, CancellationToken cancellationToken = default) =>
        SendPlatformMailAsync(message.RecipientEmail, "Your platform administrator password was changed", $"Hello {WebUtility.HtmlEncode(message.DisplayName)},\n\nYour platform administrator password was changed at {message.ChangedAtUtc:O} UTC. If you did not make this change, contact support immediately.", cancellationToken);

    private async Task SendPlatformMailAsync(string recipient, string subject, string body, CancellationToken cancellationToken)
    {
        var settings = ReadSettings();
        if (string.IsNullOrWhiteSpace(settings.Host) || string.IsNullOrWhiteSpace(settings.FromEmail)) throw new InvalidOperationException("Email SMTP configuration is incomplete.");
        using var mail = new MailMessage { From = new MailAddress(settings.FromEmail, settings.FromName), Subject = subject, Body = body, IsBodyHtml = false };
        mail.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(
            $"<html><body><h2>Anevra HRMS</h2><p>{WebUtility.HtmlEncode(body).Replace("\n", "<br>")}</p></body></html>",
            System.Text.Encoding.UTF8, System.Net.Mime.MediaTypeNames.Text.Html));
        mail.To.Add(recipient);
        await SendAsync(settings, mail, cancellationToken);
    }

    private async Task SendAsync(SmtpEmailSettings settings, MailMessage mail, CancellationToken cancellationToken, bool includeServerResponse = true)
    {
        try
        {
            await transport.SendAsync(settings, mail, cancellationToken);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new EmailDeliveryException(EmailDeliveryFailureKind.Timeout, "SMTP delivery timed out.", settings.Host, settings.Port, exception);
        }
        catch (SmtpException exception)
        {
            if (includeServerResponse)
            {
                logger.LogError(exception,
                    "SMTP delivery failed. StatusCode {SmtpStatusCode} ({SmtpStatusCodeValue}), ServerResponse {SmtpServerResponse}, Host {SmtpHost}, Port {SmtpPort}, From {SmtpFrom}, Recipient {SmtpRecipient}, EnableSsl {SmtpEnableSsl}.",
                    exception.StatusCode,
                    (int)exception.StatusCode,
                    exception.Message,
                    settings.Host,
                    settings.Port,
                    mail.From?.Address,
                    string.Join(",", mail.To.Select(x => x.Address)),
                    settings.EnableSsl);
            }
            else
            {
                logger.LogError("SMTP delivery failed. StatusCode {SmtpStatusCode}, Host {SmtpHost}, Port {SmtpPort}.",
                    (int)exception.StatusCode, settings.Host, settings.Port);
            }
            var kind = HasTimeoutFailure(exception) ? EmailDeliveryFailureKind.Timeout : HasNetworkFailure(exception) ? EmailDeliveryFailureKind.Network : IsAuthenticationFailure(exception) ? EmailDeliveryFailureKind.Authentication : EmailDeliveryFailureKind.Server;
            var message = kind switch
            {
                EmailDeliveryFailureKind.Authentication => "SMTP authentication failed.",
                EmailDeliveryFailureKind.Network => "SMTP delivery failed due to a network error.",
                _ => "SMTP server rejected or could not complete delivery."
            };
            throw new EmailDeliveryException(kind, message, settings.Host, settings.Port, exception);
        }
        catch (SocketException exception)
        {
            throw new EmailDeliveryException(EmailDeliveryFailureKind.Network, "SMTP delivery failed due to a network error.", settings.Host, settings.Port, exception);
        }
        catch (TimeoutException exception)
        {
            throw new EmailDeliveryException(EmailDeliveryFailureKind.Timeout, "SMTP delivery timed out.", settings.Host, settings.Port, exception);
        }
    }

    private static bool IsAuthenticationFailure(SmtpException exception)
    {
        var status = (int)exception.StatusCode;
        return status is 530 or 534 or 535 or 538
            || exception.ToString().Contains("authentication", StringComparison.OrdinalIgnoreCase)
            || exception.ToString().Contains("5.7.8", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasTimeoutFailure(Exception exception) => exception switch
    {
        WebException { Status: WebExceptionStatus.Timeout } => true,
        _ when exception.InnerException is not null => HasTimeoutFailure(exception.InnerException),
        _ => false
    };

    private static bool HasNetworkFailure(Exception exception) => exception switch
    {
        SocketException => true,
        IOException => true,
        WebException => true,
        AggregateException aggregate => aggregate.InnerExceptions.Any(HasNetworkFailure),
        _ when exception.InnerException is not null => HasNetworkFailure(exception.InnerException),
        _ => false
    };

    private SmtpEmailSettings ReadSettings()
    {
        var email = configuration.GetSection(emailSection);
        return new SmtpEmailSettings(
            email["Smtp:Host"] ?? email["SmtpHost"],
            email.GetValue("Smtp:Port", email.GetValue("SmtpPort", 587)),
            email.GetValue("Smtp:EnableSsl", email.GetValue("EnableSsl", true)),
            email["Smtp:Username"] ?? email["SmtpUsername"],
            email["Smtp:Password"] ?? email["SmtpPassword"],
            email["FromEmail"],
            email["FromName"] ?? string.Empty);
    }
}

internal sealed record SmtpEmailSettings(
    string? Host,
    int Port,
    bool EnableSsl,
    string? Username,
    string? Password,
    string? FromEmail,
    string FromName);

internal interface ISmtpEmailTransport
{
    Task SendAsync(SmtpEmailSettings settings, MailMessage mail, CancellationToken cancellationToken);
}

internal sealed class SmtpClientEmailTransport : ISmtpEmailTransport
{
    internal static SmtpClient CreateClient(SmtpEmailSettings settings) => new(settings.Host, settings.Port)
    {
        EnableSsl = settings.EnableSsl,
        UseDefaultCredentials = false,
        Credentials = new NetworkCredential(settings.Username!, settings.Password!),
        Timeout = 30_000
    };

    public async Task SendAsync(SmtpEmailSettings settings, MailMessage mail, CancellationToken cancellationToken)
    {
        using var client = CreateClient(settings);
        await client.SendMailAsync(mail, cancellationToken);
    }
}
