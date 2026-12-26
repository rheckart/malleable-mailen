using System.Globalization;
using Mailien.Domain;
using Mailien.Domain.Contracts;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Search;
using MailKit.Security;
using MimeKit;

namespace Mailien.Providers;

public sealed record ImapSmtpEndpoint(
    string ImapHost,
    int ImapPort = 993,
    string SmtpHost = "",
    int SmtpPort = 465,
    bool UseSsl = true,
    bool IsGmail = false);

public sealed class ImapSmtpProvider : IMailProvider
{
    private readonly ISecretStore _secrets;
    private readonly Func<ImapClient> _imapFactory;
    private readonly Func<SmtpClient> _smtpFactory;

    public string ProviderKind => "imap_smtp";

    public ImapSmtpProvider(
        ISecretStore secrets,
        Func<ImapClient>? imapFactory = null,
        Func<SmtpClient>? smtpFactory = null)
    {
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        _imapFactory = imapFactory ?? (() => new ImapClient());
        _smtpFactory = smtpFactory ?? (() => new SmtpClient());
    }

    public static bool IsGmailMode(AccountRecord account, ImapCapabilities? capabilities = null)
    {
        if (string.Equals(account.Provider, "gmail_imap", StringComparison.OrdinalIgnoreCase))
            return true;
        if (account.ServerUrl?.Contains("gmail.com", StringComparison.OrdinalIgnoreCase) == true
            || account.Email.EndsWith("@gmail.com", StringComparison.OrdinalIgnoreCase)
            || account.Email.EndsWith("@googlemail.com", StringComparison.OrdinalIgnoreCase))
            return true;
        return capabilities is not null && capabilities.Contains(ImapCapability.GMailExt1);
    }

    public static ImapSmtpEndpoint ResolveEndpoint(AccountRecord account)
    {
        var isGmail = IsGmailMode(account);
        if (isGmail && string.IsNullOrWhiteSpace(account.ServerUrl))
            return new ImapSmtpEndpoint("imap.gmail.com", 993, "smtp.gmail.com", 465, UseSsl: true, IsGmail: true);

        var raw = account.ServerUrl?.Trim() ?? string.Empty;
        if (Uri.TryCreate(raw, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
        {
            var host = uri.Host;
            var port = uri.IsDefaultPort ? 993 : uri.Port;
            var smtpHost = host.StartsWith("imap.", StringComparison.OrdinalIgnoreCase)
                ? "smtp." + host[5..]
                : host;
            return new ImapSmtpEndpoint(host, port, smtpHost, 465, UseSsl: !uri.Scheme.Equals("imap", StringComparison.OrdinalIgnoreCase), IsGmail: isGmail);
        }

        if (!string.IsNullOrWhiteSpace(raw))
        {
            var parts = raw.Split(':', 2);
            var host = parts[0].Trim();
            var port = parts.Length == 2 && int.TryParse(parts[1], out var p) ? p : 993;
            var smtpHost = host.StartsWith("imap.", StringComparison.OrdinalIgnoreCase)
                ? "smtp." + host[5..]
                : host;
            return new ImapSmtpEndpoint(host, port, smtpHost, 465, UseSsl: port != 143, IsGmail: isGmail);
        }

        var domain = account.Email.Contains('@') ? account.Email[(account.Email.LastIndexOf('@') + 1)..] : "localhost";
        return new ImapSmtpEndpoint($"imap.{domain}", 993, $"smtp.{domain}", 465, UseSsl: true, IsGmail: isGmail);
    }

    public static MimeMessage BuildMimeMessage(SendMessageRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(request.From.Name, request.From.Email));
        foreach (var to in request.To)
            message.To.Add(new MailboxAddress(to.Name, to.Email));
        foreach (var cc in request.Cc)
            message.Cc.Add(new MailboxAddress(cc.Name, cc.Email));
        foreach (var bcc in request.Bcc)
            message.Bcc.Add(new MailboxAddress(bcc.Name, bcc.Email));
        if (request.ReplyTo is not null && !string.IsNullOrWhiteSpace(request.ReplyTo.Email))
            message.ReplyTo.Add(new MailboxAddress(request.ReplyTo.Name, request.ReplyTo.Email));

        message.Subject = request.Subject ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(request.InReplyTo))
            message.InReplyTo = request.InReplyTo;
        if (!string.IsNullOrWhiteSpace(request.References))
        {
            foreach (var r in request.References.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                message.References.Add(r);
        }

        var builder = new BodyBuilder
        {
            TextBody = request.BodyText ?? string.Empty,
            HtmlBody = request.BodyHtml
        };
        if (request.Attachments is { Count: > 0 })
        {
            foreach (var att in request.Attachments)
            {
                var contentType = ContentType.TryParse(att.MimeType, out var ct)
                    ? ct
                    : new ContentType("application", "octet-stream");
                if (att.IsInline)
                {
                    var res = builder.LinkedResources.Add(att.Filename, att.Content, contentType);
                    if (!string.IsNullOrWhiteSpace(att.ContentId))
                        res.ContentId = att.ContentId;
                }
                else
                {
                    builder.Attachments.Add(att.Filename, att.Content, contentType);
                }
            }
        }
        message.Body = builder.ToMessageBody();
        return message;
    }

    public async Task<ProviderSyncResult> SyncAsync(AccountRecord account, string? cursor, CancellationToken ct = default)
    {
        var endpoint = ResolveEndpoint(account);
        var password = await LoadPasswordAsync(account, ct).ConfigureAwait(false);

        using var client = _imapFactory();
        await ConnectAndAuthImapAsync(client, endpoint, account, password, ct).ConfigureAwait(false);

        var isGmail = IsGmailMode(account, client.Capabilities);
        var mailboxes = new List<MailboxRecord>();
        var personal = client.GetFolders(client.PersonalNamespaces[0], cancellationToken: ct);
        foreach (var folder in personal)
        {
            var role = MapSpecialUseRole(folder.Attributes);
            mailboxes.Add(new MailboxRecord(
                Id: folder.FullName,
                AccountId: account.Id,
                Name: folder.Name,
                ParentId: folder.ParentFolder?.FullName,
                Role: role,
                TotalCount: folder.Count,
                UnreadCount: folder.Unread));
        }

        var inbox = client.Inbox;
        await inbox.OpenAsync(FolderAccess.ReadOnly, ct).ConfigureAwait(false);

        var lastUid = uint.TryParse(cursor, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0u;
        var uids = lastUid > 0
            ? await inbox.SearchAsync(SearchQuery.Uids(new UniqueIdRange(new UniqueId(lastUid + 1), UniqueId.MaxValue)), ct).ConfigureAwait(false)
            : await inbox.SearchAsync(SearchQuery.All, ct).ConfigureAwait(false);

        var recentUids = uids.TakeLast(100).ToList();
        var messages = new List<MessageRecord>();
        var nextUid = lastUid;

        if (recentUids.Count > 0)
        {
            var items = MessageSummaryItems.UniqueId
                        | MessageSummaryItems.Flags
                        | MessageSummaryItems.Envelope
                        | MessageSummaryItems.InternalDate
                        | MessageSummaryItems.Headers
                        | MessageSummaryItems.BodyStructure;
            if (isGmail)
                items |= MessageSummaryItems.GMailLabels | MessageSummaryItems.GMailThreadId;

            var summaries = await inbox.FetchAsync(recentUids, items, ct).ConfigureAwait(false);
            foreach (var summary in summaries)
            {
                if (summary.UniqueId.Id > nextUid)
                    nextUid = summary.UniqueId.Id;

                var mime = await inbox.GetMessageAsync(summary.UniqueId, ct).ConfigureAwait(false);
                var threadId = isGmail && summary.GMailThreadId.HasValue
                    ? $"gmth_{summary.GMailThreadId.Value}"
                    : NormalizeThreadId(mime);

                var labels = new List<string> { "inbox" };
                if (isGmail && summary.GMailLabels is not null)
                {
                    foreach (var lbl in summary.GMailLabels)
                    {
                        if (!string.IsNullOrWhiteSpace(lbl) && !labels.Contains(lbl, StringComparer.OrdinalIgnoreCase))
                            labels.Add(lbl);
                    }
                }

                messages.Add(ParseMimeMessage(summary.UniqueId.Id.ToString(CultureInfo.InvariantCulture), account.Id, threadId, mime, summary, labels));
            }
        }

        await client.DisconnectAsync(true, ct).ConfigureAwait(false);

        var threads = messages
            .GroupBy(m => m.ThreadId, StringComparer.Ordinal)
            .Select(g =>
            {
                var ordered = g.OrderByDescending(m => m.Date).ToList();
                var latest = ordered[0];
                return new ThreadRecord(
                    Id: g.Key,
                    AccountId: account.Id,
                    Subject: latest.Subject,
                    Snippet: latest.Snippet,
                    MessageCount: ordered.Count,
                    UnreadCount: ordered.Count(m => !m.IsRead),
                    IsStarred: ordered.Any(m => m.IsStarred),
                    HasAttachments: ordered.Any(m => m.Attachments.Count > 0),
                    LastMessageAt: latest.Date,
                    Labels: ordered.SelectMany(m => m.Labels).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
            })
            .ToList();

        return new ProviderSyncResult(account.Id, nextUid.ToString(CultureInfo.InvariantCulture), mailboxes, threads, messages, [], FullSync: lastUid == 0);
    }

    public async Task<MessageRecord?> GetMessageAsync(AccountRecord account, string messageId, CancellationToken ct = default)
    {
        if (!uint.TryParse(messageId, out var uidVal))
            return null;
        var endpoint = ResolveEndpoint(account);
        var password = await LoadPasswordAsync(account, ct).ConfigureAwait(false);

        using var client = _imapFactory();
        await ConnectAndAuthImapAsync(client, endpoint, account, password, ct).ConfigureAwait(false);
        await client.Inbox.OpenAsync(FolderAccess.ReadOnly, ct).ConfigureAwait(false);
        var uid = new UniqueId(uidVal);
        var mime = await client.Inbox.GetMessageAsync(uid, ct).ConfigureAwait(false);
        var isGmail = IsGmailMode(account, client.Capabilities);
        var items = MessageSummaryItems.UniqueId | MessageSummaryItems.Flags | MessageSummaryItems.InternalDate;
        if (isGmail)
            items |= MessageSummaryItems.GMailLabels | MessageSummaryItems.GMailThreadId;
        var summary = (await client.Inbox.FetchAsync([uid], items, ct).ConfigureAwait(false)).FirstOrDefault();
        await client.DisconnectAsync(true, ct).ConfigureAwait(false);

        var threadId = isGmail && summary?.GMailThreadId.HasValue == true
            ? $"gmth_{summary.GMailThreadId.Value}"
            : NormalizeThreadId(mime);
        var labels = new List<string> { "inbox" };
        if (isGmail && summary?.GMailLabels is not null)
            labels.AddRange(summary.GMailLabels);

        return ParseMimeMessage(messageId, account.Id, threadId, mime, summary, labels);
    }

    public async Task<byte[]?> DownloadAttachmentAsync(AccountRecord account, string messageId, string attachmentId, CancellationToken ct = default)
    {
        if (!uint.TryParse(messageId, out var uidVal))
            return null;
        var endpoint = ResolveEndpoint(account);
        var password = await LoadPasswordAsync(account, ct).ConfigureAwait(false);

        using var client = _imapFactory();
        await ConnectAndAuthImapAsync(client, endpoint, account, password, ct).ConfigureAwait(false);
        await client.Inbox.OpenAsync(FolderAccess.ReadOnly, ct).ConfigureAwait(false);
        var mime = await client.Inbox.GetMessageAsync(new UniqueId(uidVal), ct).ConfigureAwait(false);
        await client.DisconnectAsync(true, ct).ConfigureAwait(false);

        foreach (var part in mime.Attachments.OfType<MimePart>())
        {
            if (string.Equals(part.FileName, attachmentId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(part.ContentId, attachmentId, StringComparison.OrdinalIgnoreCase))
            {
                if (part.Content is null)
                    continue;
                using var ms = new MemoryStream();
                await part.Content.DecodeToAsync(ms, ct).ConfigureAwait(false);
                return ms.ToArray();
            }
        }
        return null;
    }

    public async Task<string> SendMessageAsync(AccountRecord account, SendMessageRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var endpoint = ResolveEndpoint(account);
        var password = await LoadPasswordAsync(account, ct).ConfigureAwait(false);
        var message = BuildMimeMessage(request);

        using var smtp = _smtpFactory();
        var sslOptions = endpoint.UseSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTlsWhenAvailable;
        await smtp.ConnectAsync(endpoint.SmtpHost, endpoint.SmtpPort, sslOptions, ct).ConfigureAwait(false);
        var username = string.IsNullOrWhiteSpace(account.Username) ? account.Email : account.Username;
        if (!string.IsNullOrEmpty(password))
            await smtp.AuthenticateAsync(username, password, ct).ConfigureAwait(false);

        // MailKit 5.1.1 SendAsync contract takes SendRequest(message).
        await smtp.SendAsync(FormatOptions.Default, new SendRequest(message), ct).ConfigureAwait(false);
        await smtp.DisconnectAsync(true, ct).ConfigureAwait(false);
        return message.MessageId ?? Guid.NewGuid().ToString("N");
    }

    public async Task ApplyMutationAsync(AccountRecord account, MailMutationRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var uids = request.MessageIds
            .Select(id => uint.TryParse(id, out var v) ? new UniqueId(v) : UniqueId.Invalid)
            .Where(u => u.IsValid)
            .ToList();
        if (uids.Count == 0)
            return;

        var endpoint = ResolveEndpoint(account);
        var password = await LoadPasswordAsync(account, ct).ConfigureAwait(false);

        using var client = _imapFactory();
        await ConnectAndAuthImapAsync(client, endpoint, account, password, ct).ConfigureAwait(false);
        var isGmail = IsGmailMode(account, client.Capabilities);
        var inbox = client.Inbox;
        await inbox.OpenAsync(FolderAccess.ReadWrite, ct).ConfigureAwait(false);

        switch (request.Kind)
        {
            case MailMutationKind.MarkRead:
                await inbox.AddFlagsAsync(uids, MessageFlags.Seen, true, ct).ConfigureAwait(false);
                break;
            case MailMutationKind.MarkUnread:
                await inbox.RemoveFlagsAsync(uids, MessageFlags.Seen, true, ct).ConfigureAwait(false);
                break;
            case MailMutationKind.Star:
                await inbox.AddFlagsAsync(uids, MessageFlags.Flagged, true, ct).ConfigureAwait(false);
                break;
            case MailMutationKind.Unstar:
                await inbox.RemoveFlagsAsync(uids, MessageFlags.Flagged, true, ct).ConfigureAwait(false);
                break;
            case MailMutationKind.AddLabel:
                if (isGmail && !string.IsNullOrWhiteSpace(request.Label))
                    await inbox.AddLabelsAsync(uids, [request.Label], true, ct).ConfigureAwait(false);
                break;
            case MailMutationKind.RemoveLabel:
                if (isGmail && !string.IsNullOrWhiteSpace(request.Label))
                    await inbox.RemoveLabelsAsync(uids, [request.Label], true, ct).ConfigureAwait(false);
                break;
            case MailMutationKind.Archive:
                if (isGmail)
                {
                    // Gmail IMAP archive removes Inbox label (retaining message in All Mail + any other X-GM-LABELS).
                    await inbox.AddFlagsAsync(uids, MessageFlags.Deleted, true, ct).ConfigureAwait(false);
                    await inbox.ExpungeAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    var archive = client.GetFolder(SpecialFolder.Archive) ?? await client.GetFolderAsync("Archive", ct).ConfigureAwait(false);
                    await inbox.MoveToAsync(uids, archive, ct).ConfigureAwait(false);
                }
                break;
            case MailMutationKind.Trash:
            {
                var trash = client.GetFolder(SpecialFolder.Trash) ?? await client.GetFolderAsync("Trash", ct).ConfigureAwait(false);
                await inbox.MoveToAsync(uids, trash, ct).ConfigureAwait(false);
                break;
            }
            case MailMutationKind.MoveToMailbox:
                if (!string.IsNullOrWhiteSpace(request.MailboxId))
                {
                    var target = await client.GetFolderAsync(request.MailboxId, ct).ConfigureAwait(false);
                    await inbox.MoveToAsync(uids, target, ct).ConfigureAwait(false);
                }
                break;
            case MailMutationKind.PermanentDelete:
                await inbox.AddFlagsAsync(uids, MessageFlags.Deleted, true, ct).ConfigureAwait(false);
                await inbox.ExpungeAsync(ct).ConfigureAwait(false);
                break;
            default:
                throw new ProviderRejectedException($"Unsupported IMAP mutation kind '{request.Kind}'.");
        }

        await client.DisconnectAsync(true, ct).ConfigureAwait(false);
    }

    public async Task<bool> TestConnectionAsync(AccountRecord account, CancellationToken ct = default)
    {
        try
        {
            var endpoint = ResolveEndpoint(account);
            var password = await LoadPasswordAsync(account, ct).ConfigureAwait(false);
            using var client = _imapFactory();
            await ConnectAndAuthImapAsync(client, endpoint, account, password, ct).ConfigureAwait(false);
            await client.DisconnectAsync(true, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static async Task ConnectAndAuthImapAsync(
        ImapClient client,
        ImapSmtpEndpoint endpoint,
        AccountRecord account,
        string password,
        CancellationToken ct)
    {
        var sslOptions = endpoint.UseSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTlsWhenAvailable;
        await client.ConnectAsync(endpoint.ImapHost, endpoint.ImapPort, sslOptions, ct).ConfigureAwait(false);
        var username = string.IsNullOrWhiteSpace(account.Username) ? account.Email : account.Username;
        if (!string.IsNullOrEmpty(password))
            await client.AuthenticateAsync(username, password, ct).ConfigureAwait(false);
    }

    private async Task<string> LoadPasswordAsync(AccountRecord account, CancellationToken ct) =>
        await AccountSecretKeys.GetFirstSecretAsync(
            _secrets, ct, AccountSecretKeys.ImapPasswordKeys(account.Id)).ConfigureAwait(false)
        ?? string.Empty;

    private static string? MapSpecialUseRole(FolderAttributes attrs)
    {
        if (attrs.HasFlag(FolderAttributes.Inbox)) return "inbox";
        if (attrs.HasFlag(FolderAttributes.Sent)) return "sent";
        if (attrs.HasFlag(FolderAttributes.Drafts)) return "drafts";
        if (attrs.HasFlag(FolderAttributes.Trash)) return "trash";
        if (attrs.HasFlag(FolderAttributes.Junk)) return "junk";
        if (attrs.HasFlag(FolderAttributes.Archive)) return "archive";
        return null;
    }

    private static string NormalizeThreadId(MimeMessage mime)
    {
        if (mime.References.Count > 0)
            return mime.References[0];
        if (!string.IsNullOrWhiteSpace(mime.InReplyTo))
            return mime.InReplyTo;
        return !string.IsNullOrWhiteSpace(mime.MessageId) ? mime.MessageId : Guid.NewGuid().ToString("N");
    }

    private static MessageRecord ParseMimeMessage(
        string id,
        string accountId,
        string threadId,
        MimeMessage mime,
        IMessageSummary? summary,
        IReadOnlyList<string> labels)
    {
        var fromBox = mime.From.Mailboxes.FirstOrDefault();
        var from = fromBox is not null
            ? new EmailAddress(fromBox.Name ?? string.Empty, fromBox.Address ?? string.Empty)
            : new EmailAddress(string.Empty, string.Empty);
        var to = mime.To.Mailboxes.Select(m => new EmailAddress(m.Name ?? string.Empty, m.Address ?? string.Empty)).ToList();
        var cc = mime.Cc.Mailboxes.Select(m => new EmailAddress(m.Name ?? string.Empty, m.Address ?? string.Empty)).ToList();
        var text = mime.TextBody ?? string.Empty;
        var html = mime.HtmlBody;
        var flags = summary?.Flags ?? MessageFlags.None;
        var attachments = mime.Attachments
            .OfType<MimePart>()
            .Select((p, idx) => new AttachmentRecord(
                Id: !string.IsNullOrEmpty(p.ContentId) ? p.ContentId : (p.FileName ?? $"att-{idx}"),
                Filename: p.FileName ?? $"attachment-{idx}",
                MimeType: p.ContentType.MimeType,
                SizeBytes: p.Content?.Stream?.Length ?? 0L,
                IsInline: p.ContentDisposition?.Disposition?.Equals("inline", StringComparison.OrdinalIgnoreCase) == true))
            .ToList();

        return new MessageRecord(
            Id: id,
            AccountId: accountId,
            ThreadId: threadId,
            From: from,
            To: to,
            Cc: cc,
            Subject: mime.Subject ?? string.Empty,
            Snippet: ProviderHttpHelpers.BuildSnippet(text),
            BodyText: text,
            Date: summary?.InternalDate ?? mime.Date,
            IsRead: flags.HasFlag(MessageFlags.Seen),
            IsStarred: flags.HasFlag(MessageFlags.Flagged),
            HasListUnsubscribe: mime.Headers.Contains("List-Unsubscribe"),
            AuthResults: ProviderHttpHelpers.UnfoldHeaderValue(mime.Headers["Authentication-Results"]),
            Labels: labels,
            Attachments: attachments,
            LinkHosts: ProviderHttpHelpers.ExtractLinkHosts(text, html),
            BodyHtml: string.IsNullOrWhiteSpace(html) ? null : html);
    }
}
