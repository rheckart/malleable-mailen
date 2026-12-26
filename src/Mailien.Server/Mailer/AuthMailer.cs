using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace Mailien.Server.Mailer;

public interface IAuthMailer
{
    Task SendAuthChallengeAsync(
        string toEmail,
        string challengeId,
        string code,
        string magicLink,
        CancellationToken cancellationToken = default);
}

public sealed class LogAuthMailer(ILogger<LogAuthMailer> logger) : IAuthMailer
{
    readonly ILogger<LogAuthMailer> logger = logger;

    public Task SendAuthChallengeAsync(
        string toEmail,
        string challengeId,
        string code,
        string magicLink,
        CancellationToken cancellationToken = default)
    {
        if (this.logger.IsEnabled(LogLevel.Information))
        {
            this.logger.LogInformation(
                "Mailien self-hosted sign-in challenge created. Email={Email} Code={Code} ChallengeId={ChallengeId} MagicLink={MagicLink}",
                toEmail, code, challengeId, magicLink);
        }
        return Task.CompletedTask;
    }
}

public sealed record SmtpOptions(string Host, int Port, string User, string Pass, string From);

public sealed class SmtpAuthMailer(SmtpOptions options) : IAuthMailer
{
    readonly SmtpOptions options = options ?? throw new ArgumentNullException(nameof(options));

    public async Task SendAuthChallengeAsync(
        string toEmail,
        string challengeId,
        string code,
        string magicLink,
        CancellationToken cancellationToken = default)
    {
        string cleanCode = StripCrlf(code);
        string cleanLink = StripCrlf(magicLink);
        string cleanChallenge = StripCrlf(challengeId);

        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(StripCrlf(this.options.From)));
        message.To.Add(MailboxAddress.Parse(StripCrlf(toEmail)));
        message.Subject = $"Your Mailien sign-in code: {cleanCode}";
        message.Body = new TextPart("plain")
        {
            Text =
                $"Your Mailien Cloud sign-in code is: {cleanCode}\r\n\r\n" +
                "Enter this 6-digit code in the Mailien desktop app (valid for 10 minutes).\r\n\r\n" +
                $"Or click this verification link:\r\n{cleanLink}\r\n\r\n" +
                $"Challenge ID: {cleanChallenge}\r\n" +
                "If you did not request this code, you can safely ignore this email.\r\n"
        };

        using var client = new SmtpClient();
        var secureOption = this.options.Port == 465
            ? SecureSocketOptions.SslOnConnect
            : SecureSocketOptions.StartTlsWhenAvailable;

        await client.ConnectAsync(this.options.Host, this.options.Port, secureOption, cancellationToken);
        if (!string.IsNullOrEmpty(this.options.User) && !string.IsNullOrEmpty(this.options.Pass))
            await client.AuthenticateAsync(this.options.User, this.options.Pass, cancellationToken);

        _ = await client.SendAsync(FormatOptions.Default, new MailKit.SendRequest(message), cancellationToken);
        await client.DisconnectAsync(true, cancellationToken);
    }

    static string StripCrlf(string value) =>
        (value ?? string.Empty).Replace("\r", string.Empty, StringComparison.Ordinal).Replace("\n", string.Empty, StringComparison.Ordinal);
}
