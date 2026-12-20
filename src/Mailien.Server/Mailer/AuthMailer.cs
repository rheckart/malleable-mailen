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

public sealed class LogAuthMailer : IAuthMailer
{
    private readonly ILogger<LogAuthMailer> _logger;

    public LogAuthMailer(ILogger<LogAuthMailer> logger)
    {
        _logger = logger;
    }

    public Task SendAuthChallengeAsync(
        string toEmail,
        string challengeId,
        string code,
        string magicLink,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation(
            "Mailien self-hosted sign-in challenge created. Email={Email} Code={Code} ChallengeId={ChallengeId} MagicLink={MagicLink}",
            toEmail, code, challengeId, magicLink);
        return Task.CompletedTask;
    }
}

public sealed record SmtpOptions(string Host, int Port, string User, string Pass, string From);

public sealed class SmtpAuthMailer : IAuthMailer
{
    private readonly SmtpOptions _options;

    public SmtpAuthMailer(SmtpOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public async Task SendAuthChallengeAsync(
        string toEmail,
        string challengeId,
        string code,
        string magicLink,
        CancellationToken cancellationToken = default)
    {
        var cleanCode = StripCrlf(code);
        var cleanLink = StripCrlf(magicLink);
        var cleanChallenge = StripCrlf(challengeId);

        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(StripCrlf(_options.From)));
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
        var secureOption = _options.Port == 465
            ? SecureSocketOptions.SslOnConnect
            : SecureSocketOptions.StartTlsWhenAvailable;

        await client.ConnectAsync(_options.Host, _options.Port, secureOption, cancellationToken);
        if (!string.IsNullOrEmpty(_options.User) && !string.IsNullOrEmpty(_options.Pass))
            await client.AuthenticateAsync(_options.User, _options.Pass, cancellationToken);

        await client.SendAsync(FormatOptions.Default, new MailKit.SendRequest(message), cancellationToken);
        await client.DisconnectAsync(true, cancellationToken);
    }

    private static string StripCrlf(string value) =>
        (value ?? string.Empty).Replace("\r", string.Empty, StringComparison.Ordinal).Replace("\n", string.Empty, StringComparison.Ordinal);
}
