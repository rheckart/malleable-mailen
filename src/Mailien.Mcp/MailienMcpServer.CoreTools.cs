using System.Text;
using System.Text.Json.Nodes;
using Mailien.Domain;
using Mailien.Domain.Contracts;
using static Mailien.Mcp.JsonRpcHelpers;

namespace Mailien.Mcp;

public sealed partial class MailienMcpServer
{
    private static readonly HashSet<string> CommonWebmailDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "gmail.com", "googlemail.com", "outlook.com", "hotmail.com", "live.com",
        "icloud.com", "me.com", "yahoo.com", "fastmail.com", "proton.me", "protonmail.com"
    };

    private async Task<(JsonObject, bool)> ToolListAccountsAsync(McpPolicy policy, CancellationToken ct)
    {
        var accounts = await _options.LocalStore.GetAccountsAsync(ct).ConfigureAwait(false);
        var arr = new JsonArray();
        foreach (var acc in accounts)
        {
            var ids = await _options.LocalStore.GetIdentitiesAsync(acc.Id, ct).ConfigureAwait(false);
            arr.Add(AccountToJson(acc, ids));
        }

        return (new JsonObject
        {
            ["ok"] = true,
            ["count"] = arr.Count,
            ["accounts"] = arr,
            ["policy"] = new JsonObject
            {
                ["enabled"] = policy.Enabled,
                ["allow_send"] = policy.AllowSend,
                ["allow_permanent_delete"] = policy.AllowPermanentDelete
            }
        }, false);
    }

    private async Task<(JsonObject, bool)> ToolListMailboxesAsync(JsonObject args, CancellationToken ct)
    {
        var filterAccountId = GetString(args, "account_id").Trim();
        var accounts = await _options.LocalStore.GetAccountsAsync(ct).ConfigureAwait(false);
        var arr = new JsonArray();
        var unifiedUnread = new JsonObject
        {
            ["inbox"] = 0,
            ["starred"] = 0,
            ["sent"] = 0,
            ["drafts"] = 0,
            ["trash"] = 0,
            ["junk"] = 0
        };

        foreach (var acc in accounts)
        {
            if (!string.IsNullOrEmpty(filterAccountId) && acc.Id != filterAccountId)
                continue;
            var mbs = await _options.LocalStore.GetMailboxesAsync(acc.Id, ct).ConfigureAwait(false);
            foreach (var mb in mbs)
            {
                arr.Add(MailboxToJson(mb));
                var role = mb.Role?.ToLowerInvariant();
                if (role is not null && unifiedUnread.ContainsKey(role))
                {
                    var cur = unifiedUnread[role]?.GetValue<int>() ?? 0;
                    unifiedUnread[role] = cur + mb.UnreadCount;
                }
            }
        }

        return (new JsonObject
        {
            ["ok"] = true,
            ["unified_unread"] = unifiedUnread,
            ["count"] = arr.Count,
            ["mailboxes"] = arr
        }, false);
    }

    private async Task<(JsonObject, bool)> ToolSyncMailAsync(JsonObject args, CancellationToken ct)
    {
        var accountId = GetString(args, "account_id").Trim();
        var includeCalendar = GetBool(args, "include_calendar");
        var includeContacts = GetBool(args, "include_contacts");

        if (_options.DemoMode && _options.SyncEngine is null)
        {
            var inbox = await _options.LocalStore.ListThreadsAsync(label: "inbox", limit: 1000, ct: ct).ConfigureAwait(false);
            return (new JsonObject
            {
                ["ok"] = true,
                ["demo_mode"] = true,
                ["synced"] = true,
                ["unified_inbox_unread"] = inbox.Count(t => t.UnreadCount > 0)
            }, false);
        }

        if (_options.SyncEngine is null)
            return (MakeToolErrorPayload("SyncEngine is unavailable."), true);

        if (!string.IsNullOrEmpty(accountId))
        {
            var syncRes = await _options.SyncEngine.SyncAccountAsync(accountId, ct).ConfigureAwait(false);
            if (includeCalendar && _options.CalendarProvider is not null)
            {
                var acc = await _options.LocalStore.GetAccountAsync(accountId, ct).ConfigureAwait(false);
                if (acc is not null)
                {
                    var calRes = await _options.CalendarProvider.SyncCalendarsAsync(acc, null, ct).ConfigureAwait(false);
                    foreach (var c in calRes.Calendars)
                        await _options.LocalStore.UpsertCalendarAsync(c, ct).ConfigureAwait(false);
                    if (calRes.Events.Count > 0)
                        await _options.LocalStore.UpsertCalendarEventsAsync(calRes.Events, ct).ConfigureAwait(false);
                }
            }
            if (includeContacts && _options.ContactsProvider is not null)
            {
                var acc = await _options.LocalStore.GetAccountAsync(accountId, ct).ConfigureAwait(false);
                if (acc is not null)
                {
                    var conRes = await _options.ContactsProvider.SyncContactsAsync(acc, null, ct).ConfigureAwait(false);
                    foreach (var ab in conRes.AddressBooks)
                        await _options.LocalStore.UpsertAddressBookAsync(ab, ct).ConfigureAwait(false);
                    if (conRes.Contacts.Count > 0)
                        await _options.LocalStore.UpsertContactsAsync(conRes.Contacts, ct).ConfigureAwait(false);
                }
            }

            return (new JsonObject
            {
                ["ok"] = true,
                ["completed"] = true,
                ["account_id"] = accountId,
                ["messages_synced"] = syncRes.Messages.Count,
                ["threads_synced"] = syncRes.Threads.Count,
                ["deleted_messages"] = syncRes.DeletedMessageIds.Count
            }, false);
        }

        await _options.SyncEngine.SyncAllAccountsAsync(ct).ConfigureAwait(false);
        return (new JsonObject
        {
            ["ok"] = true,
            ["completed"] = true,
            ["account_id"] = null
        }, false);
    }

    private async Task<(JsonObject, bool)> ToolListThreadsAsync(JsonObject args, CancellationToken ct)
    {
        var scope = GetString(args, "scope", "unified:inbox").Trim();
        var accountId = GetString(args, "account_id").Trim();
        var label = GetString(args, "label").Trim();
        var filter = GetString(args, "filter", "all").Trim().ToLowerInvariant();
        var query = GetString(args, "query").Trim();
        var limit = Math.Clamp(GetInt(args, "limit", 25), 1, 200);
        var offset = Math.Max(0, GetInt(args, "offset", 0));

        if (scope.StartsWith("account:", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(accountId))
            accountId = scope["account:".Length..].Trim();
        else if (scope.StartsWith("mailbox:", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(label))
            label = scope["mailbox:".Length..].Trim();
        else if (string.IsNullOrEmpty(label))
        {
            var normalized = scope.ToLowerInvariant();
            if (normalized is "unified:inbox" or "inbox") label = "inbox";
            else if (normalized is "starred") filter = "starred";
            else if (normalized is "sent" or "drafts" or "trash" or "archive" or "spam" or "junk") label = normalized;
        }

        IReadOnlyList<ThreadRecord> threads;
        if (_options.QueryEngine is not null)
        {
            var parts = new List<string>();
            if (!string.IsNullOrEmpty(label))
                parts.Add(label.Equals("inbox", StringComparison.OrdinalIgnoreCase) ? "in:inbox" : $"label:{label}");
            if (filter == "unread")
                parts.Add("unread:true");
            else if (filter == "starred")
                parts.Add("starred:true");
            if (!string.IsNullOrEmpty(query))
                parts.Add(query);

            var compiledQuery = string.Join(' ', parts);
            threads = await _options.QueryEngine.QueryThreadsAsync(compiledQuery, Math.Min(limit + offset + 50, 500), 0, ct).ConfigureAwait(false);
        }
        else
        {
            threads = await _options.LocalStore.ListThreadsAsync(
                string.IsNullOrEmpty(accountId) ? null : accountId,
                string.IsNullOrEmpty(label) ? null : label,
                limit: 500,
                offset: 0,
                ct: ct).ConfigureAwait(false);
        }

        IEnumerable<ThreadRecord> filtered = threads;
        if (!string.IsNullOrEmpty(accountId))
            filtered = filtered.Where(t => t.AccountId == accountId);
        if (filter == "unread")
            filtered = filtered.Where(t => t.UnreadCount > 0);
        else if (filter == "starred")
            filtered = filtered.Where(t => t.IsStarred);
        if (_options.QueryEngine is null && !string.IsNullOrEmpty(query))
            filtered = filtered.Where(t =>
                t.Subject.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                t.Snippet.Contains(query, StringComparison.OrdinalIgnoreCase));

        var slice = filtered.Skip(offset).Take(limit).ToList();
        var arr = new JsonArray();
        foreach (var t in slice)
            arr.Add(ThreadToJson(t));

        return (new JsonObject
        {
            ["ok"] = true,
            ["count"] = arr.Count,
            ["threads"] = arr
        }, false);
    }

    private async Task<(JsonObject, bool)> ToolSearchEmailsAsync(JsonObject args, CancellationToken ct)
    {
        var query = GetString(args, "query").Trim();
        var accountId = GetString(args, "account_id").Trim();
        var from = GetString(args, "from").Trim();
        var to = GetString(args, "to").Trim();
        var subject = GetString(args, "subject").Trim();
        var label = GetString(args, "label").Trim();
        var hasAttachments = GetBool(args, "has_attachments");
        var unreadOnly = GetBool(args, "unread_only");
        var starredOnly = GetBool(args, "starred_only");
        var includeTrashSpam = GetBool(args, "include_trash_spam");
        var afterDate = ParseIsoDate(GetString(args, "after_date"), endOfDayIfDateOnly: false);
        var beforeDate = ParseIsoDate(GetString(args, "before_date"), endOfDayIfDateOnly: true);
        var limit = Math.Clamp(GetInt(args, "limit", 25), 1, 200);
        var offset = Math.Max(0, GetInt(args, "offset", 0));

        IReadOnlyList<ThreadRecord> threads;
        if (_options.QueryEngine is not null)
        {
            var parts = new List<string>();
            if (!string.IsNullOrEmpty(label)) parts.Add($"label:{label}");
            if (!string.IsNullOrEmpty(from)) parts.Add($"from:{from}");
            if (!string.IsNullOrEmpty(subject)) parts.Add($"subject:{subject}");
            if (hasAttachments) parts.Add("has:attachment");
            if (unreadOnly) parts.Add("unread:true");
            if (starredOnly) parts.Add("starred:true");
            if (!string.IsNullOrEmpty(query)) parts.Add(query);

            threads = await _options.QueryEngine.QueryThreadsAsync(string.Join(' ', parts), 500, 0, ct).ConfigureAwait(false);
        }
        else
        {
            threads = await _options.LocalStore.ListThreadsAsync(
                string.IsNullOrEmpty(accountId) ? null : accountId,
                string.IsNullOrEmpty(label) ? null : label,
                limit: 500,
                offset: 0,
                ct: ct).ConfigureAwait(false);
        }

        var results = new List<ThreadRecord>();
        foreach (var t in threads)
        {
            if (!string.IsNullOrEmpty(accountId) && t.AccountId != accountId)
                continue;
            if (!includeTrashSpam && t.Labels.Any(l =>
                    l.Equals("trash", StringComparison.OrdinalIgnoreCase) ||
                    l.Equals("spam", StringComparison.OrdinalIgnoreCase) ||
                    l.Equals("junk", StringComparison.OrdinalIgnoreCase)))
                continue;
            if (hasAttachments && !t.HasAttachments)
                continue;
            if (unreadOnly && t.UnreadCount == 0)
                continue;
            if (starredOnly && !t.IsStarred)
                continue;
            if (afterDate is { } after && t.LastMessageAt < after)
                continue;
            if (beforeDate is { } before && t.LastMessageAt > before)
                continue;
            if (!string.IsNullOrEmpty(subject) && !t.Subject.Contains(subject, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!string.IsNullOrEmpty(to) || !string.IsNullOrEmpty(from) || (_options.QueryEngine is null && !string.IsNullOrEmpty(query)))
            {
                var msgs = await _options.LocalStore.GetMessagesByThreadAsync(t.Id, ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(from) && !msgs.Any(m =>
                        m.From.Email.Contains(from, StringComparison.OrdinalIgnoreCase) ||
                        m.From.Name.Contains(from, StringComparison.OrdinalIgnoreCase)))
                    continue;
                if (!string.IsNullOrEmpty(to) && !msgs.Any(m =>
                        m.To.Any(r => r.Email.Contains(to, StringComparison.OrdinalIgnoreCase) || r.Name.Contains(to, StringComparison.OrdinalIgnoreCase))))
                    continue;
                if (_options.QueryEngine is null && !string.IsNullOrEmpty(query) &&
                    !t.Subject.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                    !t.Snippet.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                    !msgs.Any(m =>
                        m.BodyText.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        m.From.Formatted.Contains(query, StringComparison.OrdinalIgnoreCase)))
                    continue;
            }

            results.Add(t);
        }

        var slice = results.Skip(offset).Take(limit).ToList();
        var arr = new JsonArray();
        foreach (var t in slice)
            arr.Add(ThreadToJson(t));

        return (new JsonObject
        {
            ["ok"] = true,
            ["count"] = arr.Count,
            ["total_matched"] = results.Count,
            ["threads"] = arr
        }, false);
    }

    private async Task<(JsonObject, bool)> ToolGetThreadAsync(JsonObject args, CancellationToken ct)
    {
        var threadId = GetString(args, "thread_id").Trim();
        if (string.IsNullOrEmpty(threadId))
            return (MakeToolErrorPayload("Missing required 'thread_id' parameter."), true);

        var format = GetString(args, "format", "text");
        var maxBodyChars = GetInt(args, "max_body_chars", 50000);
        var markAsRead = GetBool(args, "mark_as_read");

        var thread = await _options.LocalStore.GetThreadAsync(threadId, ct).ConfigureAwait(false);
        if (thread is null)
            return (MakeToolErrorPayload($"Thread not found: {threadId}"), true);

        var msgs = (await _options.LocalStore.GetMessagesByThreadAsync(threadId, ct).ConfigureAwait(false))
            .OrderBy(m => m.Date)
            .ToList();

        if (markAsRead && thread.UnreadCount > 0)
        {
            var unreadIds = msgs.Where(m => !m.IsRead).Select(m => m.Id).ToList();
            if (unreadIds.Count > 0)
            {
                await ApplyThreadMutationInternalAsync(thread, MailMutationKind.MarkRead, null, ct).ConfigureAwait(false);
                thread = await _options.LocalStore.GetThreadAsync(threadId, ct).ConfigureAwait(false) ?? thread;
                msgs = (await _options.LocalStore.GetMessagesByThreadAsync(threadId, ct).ConfigureAwait(false))
                    .OrderBy(m => m.Date)
                    .ToList();
            }
        }

        var msgArr = new JsonArray();
        foreach (var m in msgs)
            msgArr.Add(MessageToJson(m, format, maxBodyChars));

        return (new JsonObject
        {
            ["ok"] = true,
            ["thread"] = ThreadToJson(thread),
            ["messages"] = msgArr
        }, false);
    }

    private async Task<(JsonObject, bool)> ToolGetMessageAsync(JsonObject args, CancellationToken ct)
    {
        var messageId = GetString(args, "message_id").Trim();
        if (string.IsNullOrEmpty(messageId))
            return (MakeToolErrorPayload("Missing required 'message_id' parameter."), true);

        var format = GetString(args, "format", "text");
        var maxBodyChars = GetInt(args, "max_body_chars", 50000);

        var msg = await _options.LocalStore.GetMessageAsync(messageId, ct).ConfigureAwait(false);
        if (msg is null)
            return (MakeToolErrorPayload($"Message not found: {messageId}"), true);

        return (new JsonObject
        {
            ["ok"] = true,
            ["message"] = MessageToJson(msg, format, maxBodyChars)
        }, false);
    }

    private async Task<(JsonObject, bool)> ToolDownloadAttachmentAsync(JsonObject args, CancellationToken ct)
    {
        var attachmentId = GetString(args, "attachment_id").Trim();
        if (string.IsNullOrEmpty(attachmentId))
            return (MakeToolErrorPayload("Missing required 'attachment_id' parameter."), true);

        var messageId = GetString(args, "message_id").Trim();
        var destPath = GetString(args, "dest_path").Trim();
        var includeText = GetBool(args, "include_text");

        MessageRecord? foundMsg = null;
        AttachmentRecord? foundAtt = null;

        if (!string.IsNullOrEmpty(messageId))
        {
            foundMsg = await _options.LocalStore.GetMessageAsync(messageId, ct).ConfigureAwait(false);
            foundAtt = foundMsg?.Attachments.FirstOrDefault(a => a.Id == attachmentId);
        }
        else
        {
            var threads = await _options.LocalStore.ListThreadsAsync(limit: 500, ct: ct).ConfigureAwait(false);
            foreach (var t in threads)
            {
                if (!t.HasAttachments)
                    continue;
                var msgs = await _options.LocalStore.GetMessagesByThreadAsync(t.Id, ct).ConfigureAwait(false);
                foreach (var m in msgs)
                {
                    var att = m.Attachments.FirstOrDefault(a => a.Id == attachmentId);
                    if (att is not null)
                    {
                        foundMsg = m;
                        foundAtt = att;
                        break;
                    }
                }
                if (foundAtt is not null)
                    break;
            }
        }

        if (foundMsg is null || foundAtt is null)
            return (MakeToolErrorPayload($"Attachment not found: {attachmentId}"), true);

        var account = await _options.LocalStore.GetAccountAsync(foundMsg.AccountId, ct).ConfigureAwait(false);
        var provider = ResolveMailProvider(foundMsg.AccountId);
        byte[]? bytes = null;
        if (account is not null && provider is not null)
            bytes = await provider.DownloadAttachmentAsync(account, foundMsg.Id, foundAtt.Id, ct).ConfigureAwait(false);

        if (bytes is null)
            return (MakeToolErrorPayload($"Attachment content unavailable for '{attachmentId}'."), true);

        string targetPath;
        if (!string.IsNullOrEmpty(destPath))
        {
            targetPath = Path.GetFullPath(destPath);
        }
        else
        {
            var cacheDir = Path.GetFullPath(_options.AttachmentCacheDirectory ?? Path.Combine(Path.GetTempPath(), "mailien-attachments"));
            Directory.CreateDirectory(cacheDir);
            var safeFileName = Path.GetFileName(string.IsNullOrWhiteSpace(foundAtt.Filename) ? attachmentId : foundAtt.Filename);
            targetPath = Path.GetFullPath(Path.Combine(cacheDir, $"{attachmentId}_{safeFileName}"));
            if (!targetPath.StartsWith(cacheDir + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                return (MakeToolErrorPayload("Invalid attachment filename."), true);
        }

        var parentDir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(parentDir))
            Directory.CreateDirectory(parentDir);

        await File.WriteAllBytesAsync(targetPath, bytes, ct).ConfigureAwait(false);

        var res = new JsonObject
        {
            ["ok"] = true,
            ["attachment_id"] = foundAtt.Id,
            ["message_id"] = foundMsg.Id,
            ["filename"] = foundAtt.Filename,
            ["mime_type"] = foundAtt.MimeType,
            ["size_bytes"] = bytes.Length,
            ["path"] = targetPath
        };

        if (includeText && bytes.Length <= 256 * 1024 &&
            (foundAtt.MimeType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
             foundAtt.MimeType.Contains("json", StringComparison.OrdinalIgnoreCase) ||
             foundAtt.MimeType.Contains("calendar", StringComparison.OrdinalIgnoreCase)))
        {
            res["text_content"] = Encoding.UTF8.GetString(bytes);
        }

        return (res, false);
    }

    private async Task<(JsonObject, bool)> ToolUpdateThreadAsync(JsonObject args, McpPolicy policy, CancellationToken ct)
    {
        var action = GetString(args, "action").Trim().ToLowerInvariant();
        string[] validActions =
        [
            "archive", "trash", "untrash", "purge", "spam",
            "mark_read", "mark_unread", "star", "unstar",
            "add_label", "remove_label"
        ];
        if (!validActions.Contains(action, StringComparer.Ordinal))
            return (MakeToolErrorPayload($"Invalid action: {action}"), true);

        // SECURITY INVARIANT: never allow purge unless AllowPermanentDelete is explicitly enabled.
        if (action == "purge" && !policy.AllowPermanentDelete)
            return (MakeToolErrorPayload("Permanent deletion (purge) is disabled by MCP policy (AllowPermanentDelete=false)."), true);

        var threadIds = CollectThreadIds(args);
        if (threadIds.Count == 0)
            return (MakeToolErrorPayload("Provide 'thread_id' or 'thread_ids'."), true);

        var label = GetString(args, "label").Trim();
        var needsLabel = action is "add_label" or "remove_label";
        if (needsLabel && string.IsNullOrEmpty(label))
            return (MakeToolErrorPayload($"Action '{action}' requires a 'label' parameter."), true);

        var mutationKind = action switch
        {
            "archive" => MailMutationKind.Archive,
            "trash" => MailMutationKind.Trash,
            "untrash" => MailMutationKind.AddLabel,
            "purge" => MailMutationKind.PermanentDelete,
            "spam" => MailMutationKind.AddLabel,
            "mark_read" => MailMutationKind.MarkRead,
            "mark_unread" => MailMutationKind.MarkUnread,
            "star" => MailMutationKind.Star,
            "unstar" => MailMutationKind.Unstar,
            "add_label" => MailMutationKind.AddLabel,
            "remove_label" => MailMutationKind.RemoveLabel,
            _ => action
        };

        var effectiveLabel = action switch
        {
            "untrash" => "Inbox",
            "spam" => "Spam",
            _ => string.IsNullOrEmpty(label) ? null : label
        };

        var results = new JsonArray();
        var succeeded = 0;
        var failed = 0;

        foreach (var tid in threadIds)
        {
            var thread = await _options.LocalStore.GetThreadAsync(tid, ct).ConfigureAwait(false);
            if (thread is null)
            {
                failed++;
                results.Add(new JsonObject
                {
                    ["thread_id"] = tid,
                    ["ok"] = false,
                    ["status"] = "not_found",
                    ["error"] = "Thread not found."
                });
                continue;
            }

            if (action == "untrash")
                await ApplyThreadMutationInternalAsync(thread, MailMutationKind.RemoveLabel, "Trash", ct).ConfigureAwait(false);
            else if (action == "spam")
                await ApplyThreadMutationInternalAsync(thread, MailMutationKind.Archive, null, ct).ConfigureAwait(false);

            await ApplyThreadMutationInternalAsync(thread, mutationKind, effectiveLabel, ct).ConfigureAwait(false);
            succeeded++;
            results.Add(new JsonObject
            {
                ["thread_id"] = tid,
                ["ok"] = true,
                ["status"] = "applied"
            });
        }

        return (new JsonObject
        {
            ["ok"] = failed == 0,
            ["action"] = action,
            ["succeeded"] = succeeded,
            ["failed"] = failed,
            ["results"] = results
        }, failed > 0 && succeeded == 0);
    }

    private async Task<(JsonObject, bool)> ToolDeleteThreadAsync(JsonObject args, McpPolicy policy, CancellationToken ct)
    {
        var permanent = GetBool(args, "permanent");
        if (permanent)
        {
            // SECURITY INVARIANT: strictly enforce AllowPermanentDelete policy before any delete/confirm check.
            if (!policy.AllowPermanentDelete)
                return (MakeToolErrorPayload("Permanent deletion is disabled by MCP policy (AllowPermanentDelete=false)."), true);

            if (!GetBool(args, "confirm_permanent"))
                return (MakeToolErrorPayload("Permanent deletion requires confirm_permanent=true."), true);
        }

        var forwarded = (JsonObject)args.DeepClone();
        forwarded["action"] = permanent ? "purge" : "trash";
        return await ToolUpdateThreadAsync(forwarded, policy, ct).ConfigureAwait(false);
    }

    private async Task ApplyThreadMutationInternalAsync(
        ThreadRecord thread,
        string mutationKind,
        string? label,
        CancellationToken ct)
    {
        var msgs = await _options.LocalStore.GetMessagesByThreadAsync(thread.Id, ct).ConfigureAwait(false);
        var msgIds = msgs.Select(m => m.Id).ToList();
        var req = new MailMutationRequest(thread.AccountId, mutationKind, msgIds, Label: label, ThreadId: thread.Id);

        if (_options.SyncEngine is not null)
        {
            await _options.SyncEngine.EnqueueMutationAsync(req, ct).ConfigureAwait(false);
        }
        else
        {
            var provider = ResolveMailProvider(thread.AccountId);
            if (provider is not null)
            {
                var acc = await _options.LocalStore.GetAccountAsync(thread.AccountId, ct).ConfigureAwait(false);
                if (acc is not null)
                    await provider.ApplyMutationAsync(acc, req, ct).ConfigureAwait(false);
            }
        }

        if (mutationKind == MailMutationKind.PermanentDelete)
        {
            foreach (var m in msgs)
                await _options.LocalStore.DeleteMessageAsync(m.Id, ct).ConfigureAwait(false);
            await _options.LocalStore.DeleteThreadAsync(thread.Id, ct).ConfigureAwait(false);
            return;
        }

        var updatedMsgs = new List<MessageRecord>(msgs.Count);
        foreach (var m in msgs)
        {
            var labels = new List<string>(m.Labels);
            bool isRead = m.IsRead;
            bool isStarred = m.IsStarred;

            switch (mutationKind)
            {
                case MailMutationKind.MarkRead:
                    isRead = true;
                    break;
                case MailMutationKind.MarkUnread:
                    isRead = false;
                    break;
                case MailMutationKind.Star:
                    isStarred = true;
                    break;
                case MailMutationKind.Unstar:
                    isStarred = false;
                    break;
                case MailMutationKind.Archive:
                    labels.RemoveAll(l => l.Equals("Inbox", StringComparison.OrdinalIgnoreCase));
                    break;
                case MailMutationKind.Trash:
                    labels.RemoveAll(l => l.Equals("Inbox", StringComparison.OrdinalIgnoreCase));
                    if (!labels.Any(l => l.Equals("Trash", StringComparison.OrdinalIgnoreCase)))
                        labels.Add("Trash");
                    break;
                case MailMutationKind.AddLabel when !string.IsNullOrWhiteSpace(label):
                    if (!labels.Any(l => l.Equals(label, StringComparison.OrdinalIgnoreCase)))
                        labels.Add(label);
                    break;
                case MailMutationKind.RemoveLabel when !string.IsNullOrWhiteSpace(label):
                    labels.RemoveAll(l => l.Equals(label, StringComparison.OrdinalIgnoreCase));
                    break;
            }

            updatedMsgs.Add(m with { IsRead = isRead, IsStarred = isStarred, Labels = labels });
        }

        if (updatedMsgs.Count > 0)
            await _options.LocalStore.UpsertMessagesAsync(updatedMsgs, ct).ConfigureAwait(false);

        var threadLabels = new List<string>(thread.Labels);
        switch (mutationKind)
        {
            case MailMutationKind.Archive:
                threadLabels.RemoveAll(l => l.Equals("Inbox", StringComparison.OrdinalIgnoreCase));
                break;
            case MailMutationKind.Trash:
                threadLabels.RemoveAll(l => l.Equals("Inbox", StringComparison.OrdinalIgnoreCase));
                if (!threadLabels.Any(l => l.Equals("Trash", StringComparison.OrdinalIgnoreCase)))
                    threadLabels.Add("Trash");
                break;
            case MailMutationKind.AddLabel when !string.IsNullOrWhiteSpace(label):
                if (!threadLabels.Any(l => l.Equals(label, StringComparison.OrdinalIgnoreCase)))
                    threadLabels.Add(label);
                break;
            case MailMutationKind.RemoveLabel when !string.IsNullOrWhiteSpace(label):
                threadLabels.RemoveAll(l => l.Equals(label, StringComparison.OrdinalIgnoreCase));
                break;
        }

        var updatedThread = thread with
        {
            UnreadCount = mutationKind == MailMutationKind.MarkRead
                ? 0
                : mutationKind == MailMutationKind.MarkUnread
                    ? Math.Max(1, msgs.Count)
                    : updatedMsgs.Count > 0 ? updatedMsgs.Count(m => !m.IsRead) : thread.UnreadCount,
            IsStarred = mutationKind == MailMutationKind.Star
                ? true
                : mutationKind == MailMutationKind.Unstar
                    ? false
                    : updatedMsgs.Count > 0 ? updatedMsgs.Any(m => m.IsStarred) : thread.IsStarred,
            Labels = threadLabels
        };
        await _options.LocalStore.UpsertThreadsAsync([updatedThread], ct).ConfigureAwait(false);
    }

    private async Task<(JsonObject, bool)> ToolSendEmailAsync(JsonObject args, McpPolicy policy, CancellationToken ct)
    {
        // SECURITY INVARIANT: strictly enforce AllowSend policy.
        if (!policy.AllowSend)
            return (MakeToolErrorPayload("Sending email is disabled by MCP policy (AllowSend=false). Use save_draft instead."), true);

        var to = ParseRecipients(args, "to");
        var cc = ParseRecipients(args, "cc");
        var bcc = ParseRecipients(args, "bcc");
        if (to.Count == 0 && cc.Count == 0 && bcc.Count == 0)
            return (MakeToolErrorPayload("At least one recipient (to, cc, or bcc) is required."), true);

        var (account, identity, idErr) = await ResolveIdentityAsync(
            GetString(args, "account_id"),
            GetString(args, "identity_id"),
            GetString(args, "from_email"),
            ct).ConfigureAwait(false);
        if (account is null || identity is null)
            return (MakeToolErrorPayload(idErr ?? "No sending identity available."), true);

        var subject = GetString(args, "subject");
        var bodyText = GetString(args, "body_text");
        var bodyHtml = GetString(args, "body_html");
        if (GetBool(args, "include_signature") && !string.IsNullOrWhiteSpace(identity.Signature))
            bodyText = $"{bodyText}\n\n-- \n{identity.Signature}";

        var req = new SendMessageRequest(
            account.Id,
            identity.Id,
            new EmailAddress(identity.Name, identity.Email),
            to, cc, bcc,
            subject,
            bodyText,
            string.IsNullOrWhiteSpace(bodyHtml) ? null : bodyHtml);

        var (sentId, sendErr) = await SendMessageInternalAsync(account, req, ct).ConfigureAwait(false);
        if (sendErr is not null)
            return (MakeToolErrorPayload(sendErr), true);

        return (new JsonObject
        {
            ["ok"] = true,
            ["sent"] = true,
            ["message_id"] = sentId,
            ["account_id"] = account.Id,
            ["from"] = EmailAddrToJson(req.From),
            ["to"] = EmailListToJson(to),
            ["cc"] = EmailListToJson(cc),
            ["bcc"] = EmailListToJson(bcc),
            ["subject"] = subject
        }, false);
    }

    private async Task<(JsonObject, bool)> ToolReplyToMessageAsync(JsonObject args, McpPolicy policy, CancellationToken ct)
    {
        var asDraft = GetBool(args, "as_draft");
        // SECURITY INVARIANT: strictly enforce AllowSend whenever sending (not saving as draft).
        if (!asDraft && !policy.AllowSend)
            return (MakeToolErrorPayload("Sending email is disabled by MCP policy (AllowSend=false). Pass as_draft=true to save a reply draft instead."), true);

        var (orig, resolveErr) = await ResolveTargetMessageAsync(args, ct).ConfigureAwait(false);
        if (orig is null)
            return (MakeToolErrorPayload(resolveErr ?? "Message not found."), true);

        var (account, identity, idErr) = await ResolveIdentityAsync(
            orig.AccountId,
            GetString(args, "identity_id"),
            GetString(args, "from_email"),
            ct).ConfigureAwait(false);
        if (account is null || identity is null)
            return (MakeToolErrorPayload(idErr ?? "No sending identity available."), true);

        var to = ParseRecipients(args, "to");
        if (to.Count == 0)
            to.Add(orig.From);

        var cc = ParseRecipients(args, "cc");
        if (GetBool(args, "reply_all"))
        {
            foreach (var r in orig.To.Concat(orig.Cc))
            {
                if (string.Equals(r.Email, identity.Email, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!to.Any(x => string.Equals(x.Email, r.Email, StringComparison.OrdinalIgnoreCase)) &&
                    !cc.Any(x => string.Equals(x.Email, r.Email, StringComparison.OrdinalIgnoreCase)))
                {
                    cc.Add(r);
                }
            }
        }

        var bcc = ParseRecipients(args, "bcc");
        var subject = GetString(args, "subject").Trim();
        if (string.IsNullOrEmpty(subject))
            subject = orig.Subject.StartsWith("Re:", StringComparison.OrdinalIgnoreCase)
                ? orig.Subject
                : $"Re: {orig.Subject}";

        var bodyText = GetString(args, "body_text");
        if (GetBool(args, "quote_original", fallback: true))
            bodyText += QuotePlainReply(orig);
        var bodyHtml = GetString(args, "body_html");

        if (asDraft)
        {
            var draft = new DraftRecord(
                Id: Guid.NewGuid().ToString("N"),
                AccountId: account.Id,
                IdentityId: identity.Id,
                ReplyToMessageId: orig.Id,
                ThreadId: orig.ThreadId,
                To: to,
                Cc: cc,
                Bcc: bcc,
                Subject: subject,
                BodyText: bodyText,
                BodyHtml: string.IsNullOrWhiteSpace(bodyHtml) ? null : bodyHtml,
                Attachments: [],
                UpdatedAt: DateTimeOffset.UtcNow);
            await _options.LocalStore.UpsertDraftAsync(draft, ct).ConfigureAwait(false);
            return (new JsonObject
            {
                ["ok"] = true,
                ["saved_as_draft"] = true,
                ["sent"] = false,
                ["draft"] = DraftToJson(draft)
            }, false);
        }

        var req = new SendMessageRequest(
            account.Id,
            identity.Id,
            new EmailAddress(identity.Name, identity.Email),
            to, cc, bcc,
            subject,
            bodyText,
            string.IsNullOrWhiteSpace(bodyHtml) ? null : bodyHtml,
            InReplyTo: orig.Id,
            References: orig.Id);

        var (sentId, sendErr) = await SendMessageInternalAsync(account, req, ct).ConfigureAwait(false);
        if (sendErr is not null)
            return (MakeToolErrorPayload(sendErr), true);

        return (new JsonObject
        {
            ["ok"] = true,
            ["sent"] = true,
            ["message_id"] = sentId,
            ["in_reply_to"] = orig.Id,
            ["thread_id"] = orig.ThreadId,
            ["subject"] = subject
        }, false);
    }

    private async Task<(JsonObject, bool)> ToolForwardMessageAsync(JsonObject args, McpPolicy policy, CancellationToken ct)
    {
        var asDraft = GetBool(args, "as_draft");
        // SECURITY INVARIANT: strictly enforce AllowSend whenever sending (not saving as draft).
        if (!asDraft && !policy.AllowSend)
            return (MakeToolErrorPayload("Sending email is disabled by MCP policy (AllowSend=false). Pass as_draft=true to save a forward draft instead."), true);

        var to = ParseRecipients(args, "to");
        var cc = ParseRecipients(args, "cc");
        var bcc = ParseRecipients(args, "bcc");
        if (to.Count == 0 && cc.Count == 0 && bcc.Count == 0)
            return (MakeToolErrorPayload("At least one recipient (to, cc, or bcc) is required."), true);

        var (orig, resolveErr) = await ResolveTargetMessageAsync(args, ct).ConfigureAwait(false);
        if (orig is null)
            return (MakeToolErrorPayload(resolveErr ?? "Message not found."), true);

        var (account, identity, idErr) = await ResolveIdentityAsync(
            orig.AccountId,
            GetString(args, "identity_id"),
            GetString(args, "from_email"),
            ct).ConfigureAwait(false);
        if (account is null || identity is null)
            return (MakeToolErrorPayload(idErr ?? "No sending identity available."), true);

        var subject = GetString(args, "subject").Trim();
        if (string.IsNullOrEmpty(subject))
            subject = orig.Subject.StartsWith("Fwd:", StringComparison.OrdinalIgnoreCase)
                ? orig.Subject
                : $"Fwd: {orig.Subject}";

        var intro = GetString(args, "body_text");
        var bodyText = $"{intro}\n\n---------- Forwarded message ---------\n" +
                       $"From: {orig.From.Formatted}\nDate: {orig.Date:R}\nSubject: {orig.Subject}\n\n{orig.BodyText}";
        var bodyHtml = GetString(args, "body_html");

        if (asDraft)
        {
            var draft = new DraftRecord(
                Id: Guid.NewGuid().ToString("N"),
                AccountId: account.Id,
                IdentityId: identity.Id,
                ReplyToMessageId: orig.Id,
                ThreadId: null,
                To: to,
                Cc: cc,
                Bcc: bcc,
                Subject: subject,
                BodyText: bodyText,
                BodyHtml: string.IsNullOrWhiteSpace(bodyHtml) ? null : bodyHtml,
                Attachments: [],
                UpdatedAt: DateTimeOffset.UtcNow);
            await _options.LocalStore.UpsertDraftAsync(draft, ct).ConfigureAwait(false);
            return (new JsonObject
            {
                ["ok"] = true,
                ["saved_as_draft"] = true,
                ["sent"] = false,
                ["draft"] = DraftToJson(draft)
            }, false);
        }

        var req = new SendMessageRequest(
            account.Id,
            identity.Id,
            new EmailAddress(identity.Name, identity.Email),
            to, cc, bcc,
            subject,
            bodyText,
            string.IsNullOrWhiteSpace(bodyHtml) ? null : bodyHtml);

        var (sentId, sendErr) = await SendMessageInternalAsync(account, req, ct).ConfigureAwait(false);
        if (sendErr is not null)
            return (MakeToolErrorPayload(sendErr), true);

        return (new JsonObject
        {
            ["ok"] = true,
            ["sent"] = true,
            ["message_id"] = sentId,
            ["forwarded_message_id"] = orig.Id,
            ["subject"] = subject
        }, false);
    }

    private async Task<(MessageRecord? Message, string? Error)> ResolveTargetMessageAsync(JsonObject args, CancellationToken ct)
    {
        var messageId = GetString(args, "message_id").Trim();
        var threadId = GetString(args, "thread_id").Trim();
        if (string.IsNullOrEmpty(messageId) && string.IsNullOrEmpty(threadId))
            return (null, "Provide either 'message_id' or 'thread_id'.");

        if (!string.IsNullOrEmpty(messageId))
        {
            var msg = await _options.LocalStore.GetMessageAsync(messageId, ct).ConfigureAwait(false);
            return msg is null ? (null, $"Message not found: {messageId}") : (msg, null);
        }

        var msgs = await _options.LocalStore.GetMessagesByThreadAsync(threadId, ct).ConfigureAwait(false);
        var latest = msgs.OrderByDescending(m => m.Date).FirstOrDefault();
        return latest is null ? (null, $"No messages found for thread: {threadId}") : (latest, null);
    }

    private async Task<(string? SentId, string? Error)> SendMessageInternalAsync(
        AccountRecord account,
        SendMessageRequest req,
        CancellationToken ct)
    {
        var provider = ResolveMailProvider(account.Id);
        if (provider is not null)
        {
            var sentId = await provider.SendMessageAsync(account, req, ct).ConfigureAwait(false);
            return (sentId, null);
        }

        if (_options.DemoMode)
            return ($"demo-sent-{Guid.NewGuid():N}", null);

        return (null, "Mail provider is unavailable for sending.");
    }

    private async Task<(JsonObject, bool)> ToolListDraftsAsync(JsonObject args, CancellationToken ct)
    {
        var accountId = GetString(args, "account_id").Trim();
        var drafts = await _options.LocalStore.ListDraftsAsync(
            string.IsNullOrEmpty(accountId) ? null : accountId, ct).ConfigureAwait(false);
        var arr = new JsonArray();
        foreach (var d in drafts)
            arr.Add(DraftToJson(d));

        return (new JsonObject
        {
            ["ok"] = true,
            ["count"] = arr.Count,
            ["drafts"] = arr
        }, false);
    }

    private async Task<(JsonObject, bool)> ToolSaveDraftAsync(JsonObject args, CancellationToken ct)
    {
        var draftId = GetString(args, "draft_id").Trim();
        var existing = string.IsNullOrEmpty(draftId)
            ? null
            : await _options.LocalStore.GetDraftAsync(draftId, ct).ConfigureAwait(false);

        var (account, identity, idErr) = await ResolveIdentityAsync(
            string.IsNullOrWhiteSpace(GetString(args, "account_id")) ? (existing?.AccountId ?? string.Empty) : GetString(args, "account_id"),
            string.IsNullOrWhiteSpace(GetString(args, "identity_id")) ? (existing?.IdentityId ?? string.Empty) : GetString(args, "identity_id"),
            GetString(args, "from_email"),
            ct).ConfigureAwait(false);
        if (account is null || identity is null)
            return (MakeToolErrorPayload(idErr ?? "No account configured."), true);

        var to = args.ContainsKey("to") ? ParseRecipients(args, "to") : (existing?.To.ToList() ?? []);
        var cc = args.ContainsKey("cc") ? ParseRecipients(args, "cc") : (existing?.Cc.ToList() ?? []);
        var bcc = args.ContainsKey("bcc") ? ParseRecipients(args, "bcc") : (existing?.Bcc.ToList() ?? []);

        var bodyHtml = args.ContainsKey("body_html") ? GetString(args, "body_html") : existing?.BodyHtml;
        var draft = new DraftRecord(
            Id: existing?.Id ?? (string.IsNullOrEmpty(draftId) ? Guid.NewGuid().ToString("N") : draftId),
            AccountId: account.Id,
            IdentityId: identity.Id,
            ReplyToMessageId: args.ContainsKey("reply_to_message_id") ? NullIfBlank(GetString(args, "reply_to_message_id")) : existing?.ReplyToMessageId,
            ThreadId: args.ContainsKey("thread_id") ? NullIfBlank(GetString(args, "thread_id")) : existing?.ThreadId,
            To: to,
            Cc: cc,
            Bcc: bcc,
            Subject: args.ContainsKey("subject") ? GetString(args, "subject") : (existing?.Subject ?? string.Empty),
            BodyText: args.ContainsKey("body_text") ? GetString(args, "body_text") : (existing?.BodyText ?? string.Empty),
            BodyHtml: string.IsNullOrWhiteSpace(bodyHtml) ? null : bodyHtml,
            Attachments: existing?.Attachments ?? [],
            UpdatedAt: DateTimeOffset.UtcNow,
            ScheduledSendAt: existing?.ScheduledSendAt);

        await _options.LocalStore.UpsertDraftAsync(draft, ct).ConfigureAwait(false);
        return (new JsonObject
        {
            ["ok"] = true,
            ["draft"] = DraftToJson(draft)
        }, false);
    }

    private async Task<(JsonObject, bool)> ToolDeleteDraftAsync(JsonObject args, CancellationToken ct)
    {
        var draftId = GetString(args, "draft_id").Trim();
        if (string.IsNullOrEmpty(draftId))
            return (MakeToolErrorPayload("Missing required 'draft_id' parameter."), true);

        var existing = await _options.LocalStore.GetDraftAsync(draftId, ct).ConfigureAwait(false);
        if (existing is null)
            return (MakeToolErrorPayload($"Draft not found: {draftId}"), true);

        await _options.LocalStore.DeleteDraftAsync(draftId, ct).ConfigureAwait(false);
        return (new JsonObject
        {
            ["ok"] = true,
            ["deleted"] = true,
            ["draft_id"] = draftId
        }, false);
    }

    private async Task<(JsonObject, bool)> ToolSendDraftAsync(JsonObject args, McpPolicy policy, CancellationToken ct)
    {
        // SECURITY INVARIANT: strictly enforce AllowSend policy.
        if (!policy.AllowSend)
            return (MakeToolErrorPayload("Sending email is disabled by MCP policy (AllowSend=false)."), true);

        var draftId = GetString(args, "draft_id").Trim();
        if (string.IsNullOrEmpty(draftId))
            return (MakeToolErrorPayload("Missing required 'draft_id' parameter."), true);

        var draft = await _options.LocalStore.GetDraftAsync(draftId, ct).ConfigureAwait(false);
        if (draft is null)
            return (MakeToolErrorPayload($"Draft not found: {draftId}"), true);

        var (account, identity, idErr) = await ResolveIdentityAsync(
            draft.AccountId,
            draft.IdentityId ?? string.Empty,
            string.Empty,
            ct).ConfigureAwait(false);
        if (account is null || identity is null)
            return (MakeToolErrorPayload(idErr ?? "No sending identity available."), true);

        var req = new SendMessageRequest(
            account.Id,
            identity.Id,
            new EmailAddress(identity.Name, identity.Email),
            draft.To, draft.Cc, draft.Bcc,
            draft.Subject,
            draft.BodyText,
            draft.BodyHtml,
            InReplyTo: draft.ReplyToMessageId);

        var (sentId, sendErr) = await SendMessageInternalAsync(account, req, ct).ConfigureAwait(false);
        if (sendErr is not null)
            return (MakeToolErrorPayload(sendErr), true);

        await _options.LocalStore.DeleteDraftAsync(draft.Id, ct).ConfigureAwait(false);
        return (new JsonObject
        {
            ["ok"] = true,
            ["sent"] = true,
            ["draft_id"] = draft.Id,
            ["message_id"] = sentId
        }, false);
    }

    private async Task<(JsonObject, bool)> ToolListCalendarsAsync(JsonObject args, CancellationToken ct)
    {
        var accountId = GetString(args, "account_id").Trim();
        var calendars = await _options.LocalStore.GetCalendarsAsync(
            string.IsNullOrEmpty(accountId) ? null : accountId, ct).ConfigureAwait(false);
        var arr = new JsonArray();
        foreach (var c in calendars)
            arr.Add(CalendarToJson(c));

        return (new JsonObject
        {
            ["ok"] = true,
            ["count"] = arr.Count,
            ["calendars"] = arr
        }, false);
    }

    private async Task<(JsonObject, bool)> ToolListCalendarEventsAsync(JsonObject args, CancellationToken ct)
    {
        var start = ParseIsoDate(GetString(args, "start_date"), endOfDayIfDateOnly: false)
            ?? new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero);
        var end = ParseIsoDate(GetString(args, "end_date"), endOfDayIfDateOnly: true)
            ?? start.AddDays(7);
        var calendarId = GetString(args, "calendar_id").Trim();
        var onlyVisible = GetBool(args, "only_visible");

        HashSet<string>? visibleIds = null;
        if (onlyVisible)
        {
            var cals = await _options.LocalStore.GetCalendarsAsync(ct: ct).ConfigureAwait(false);
            visibleIds = cals.Where(c => c.IsVisible).Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        }

        var events = await _options.LocalStore.GetCalendarEventsAsync(
            start, end, string.IsNullOrEmpty(calendarId) ? null : calendarId, ct).ConfigureAwait(false);
        var arr = new JsonArray();
        foreach (var ev in events)
        {
            if (visibleIds is not null && !visibleIds.Contains(ev.CalendarId))
                continue;
            arr.Add(EventToJson(ev));
        }

        return (new JsonObject
        {
            ["ok"] = true,
            ["count"] = arr.Count,
            ["events"] = arr
        }, false);
    }

    private async Task<(JsonObject, bool)> ToolSaveCalendarEventAsync(JsonObject args, CancellationToken ct)
    {
        var title = GetString(args, "title").Trim();
        if (string.IsNullOrEmpty(title))
            return (MakeToolErrorPayload("Missing required 'title' parameter."), true);

        var allDay = GetBool(args, "all_day");
        var start = CombineDateAndTime(GetString(args, "start_date"), GetString(args, "start_time"), allDay);
        if (start is null)
            return (MakeToolErrorPayload("Valid 'start_date' is required."), true);

        var endDateStr = GetString(args, "end_date");
        var endTimeStr = GetString(args, "end_time");
        var end = CombineDateAndTime(
            string.IsNullOrWhiteSpace(endDateStr) ? GetString(args, "start_date") : endDateStr,
            endTimeStr,
            allDay,
            fallback: allDay ? start.Value.AddDays(1) : start.Value.AddHours(1));
        if (end is null || (string.IsNullOrWhiteSpace(endDateStr) && string.IsNullOrWhiteSpace(endTimeStr)))
            end = allDay ? start.Value.AddDays(1) : start.Value.AddHours(1);

        var calendarId = GetString(args, "calendar_id").Trim();
        var calendars = await _options.LocalStore.GetCalendarsAsync(ct: ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(calendarId))
        {
            var primary = calendars.FirstOrDefault(c => c.IsDefault && !c.IsReadOnly)
                ?? calendars.FirstOrDefault(c => !c.IsReadOnly)
                ?? calendars.FirstOrDefault();
            calendarId = primary?.Id ?? "default";
        }

        var attendees = ParseRecipients(args, "attendees").Select(a => a.Email).ToList();
        var eventId = GetString(args, "event_id").Trim();
        var ev = new CalendarEventRecord(
            Id: string.IsNullOrEmpty(eventId) ? Guid.NewGuid().ToString("N") : eventId,
            CalendarId: calendarId,
            Title: title,
            Start: start.Value,
            End: end.Value,
            AttendeeEmails: attendees,
            IsAllDay: allDay);

        var cal = calendars.FirstOrDefault(c => c.Id == calendarId);
        if (_options.CalendarProvider is not null && cal is not null)
        {
            var acc = await _options.LocalStore.GetAccountAsync(cal.AccountId, ct).ConfigureAwait(false);
            if (acc is not null)
                ev = await _options.CalendarProvider.UpsertEventAsync(acc, ev, ct).ConfigureAwait(false);
        }

        await _options.LocalStore.UpsertCalendarEventsAsync([ev], ct).ConfigureAwait(false);
        return (new JsonObject
        {
            ["ok"] = true,
            ["event"] = EventToJson(ev)
        }, false);
    }

    private async Task<(JsonObject, bool)> ToolDeleteCalendarEventAsync(JsonObject args, CancellationToken ct)
    {
        var eventId = GetString(args, "event_id").Trim();
        if (string.IsNullOrEmpty(eventId))
            return (MakeToolErrorPayload("Missing required 'event_id' parameter."), true);

        var calendarId = GetString(args, "calendar_id").Trim();
        if (_options.CalendarProvider is not null && !string.IsNullOrEmpty(calendarId))
        {
            var cals = await _options.LocalStore.GetCalendarsAsync(ct: ct).ConfigureAwait(false);
            var cal = cals.FirstOrDefault(c => c.Id == calendarId);
            if (cal is not null)
            {
                var acc = await _options.LocalStore.GetAccountAsync(cal.AccountId, ct).ConfigureAwait(false);
                if (acc is not null)
                    await _options.CalendarProvider.DeleteEventAsync(acc, calendarId, eventId, ct).ConfigureAwait(false);
            }
        }

        await _options.LocalStore.DeleteCalendarEventAsync(eventId, ct).ConfigureAwait(false);
        return (new JsonObject
        {
            ["ok"] = true,
            ["deleted"] = true,
            ["event_id"] = eventId
        }, false);
    }

    private async Task<(JsonObject, bool)> ToolRsvpInviteAsync(JsonObject args, McpPolicy policy, CancellationToken ct)
    {
        var messageId = GetString(args, "message_id").Trim();
        var status = GetString(args, "status").Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(messageId))
            return (MakeToolErrorPayload("Missing required 'message_id' parameter."), true);
        if (status is not ("ACCEPTED" or "TENTATIVE" or "DECLINED"))
            return (MakeToolErrorPayload("Invalid status. Expected ACCEPTED, TENTATIVE, or DECLINED."), true);

        var msg = await _options.LocalStore.GetMessageAsync(messageId, ct).ConfigureAwait(false);
        if (msg is null)
            return (MakeToolErrorPayload($"Message not found: {messageId}"), true);

        var annotation = new AnnotationRecord(
            EntityType: "message",
            EntityId: msg.Id,
            Namespace: "mailien.rsvp",
            JsonPayload: new JsonObject
            {
                ["status"] = status,
                ["responded_at"] = DateTimeOffset.UtcNow.ToString("O")
            }.ToJsonString(),
            UpdatedAt: DateTimeOffset.UtcNow);
        await _options.LocalStore.UpsertAnnotationAsync(annotation, ct).ConfigureAwait(false);

        var replySent = false;
        if (policy.AllowSend)
        {
            var (account, identity, _) = await ResolveIdentityAsync(msg.AccountId, string.Empty, string.Empty, ct).ConfigureAwait(false);
            if (account is not null && identity is not null && ResolveMailProvider(account.Id) is not null)
            {
                var req = new SendMessageRequest(
                    account.Id,
                    identity.Id,
                    new EmailAddress(identity.Name, identity.Email),
                    [msg.From], [], [],
                    $"RSVP ({status}): {msg.Subject}",
                    $"Invitation response: {status}");
                var (_, err) = await SendMessageInternalAsync(account, req, ct).ConfigureAwait(false);
                replySent = err is null;
            }
        }

        return (new JsonObject
        {
            ["ok"] = true,
            ["message_id"] = msg.Id,
            ["status"] = status,
            ["reply_sent"] = replySent
        }, false);
    }

    private async Task<(JsonObject, bool)> ToolListAddressBooksAsync(JsonObject args, CancellationToken ct)
    {
        var accountId = GetString(args, "account_id").Trim();
        var books = await _options.LocalStore.GetAddressBooksAsync(
            string.IsNullOrEmpty(accountId) ? null : accountId, ct).ConfigureAwait(false);
        var arr = new JsonArray();
        foreach (var b in books)
            arr.Add(AddressBookToJson(b));

        return (new JsonObject
        {
            ["ok"] = true,
            ["count"] = arr.Count,
            ["address_books"] = arr
        }, false);
    }

    private async Task<(JsonObject, bool)> ToolSearchContactsAsync(JsonObject args, CancellationToken ct)
    {
        var query = GetString(args, "query").Trim();
        var addressBookId = GetString(args, "address_book_id").Trim();
        var limit = Math.Clamp(GetInt(args, "limit", 50), 1, 200);

        var contacts = string.IsNullOrEmpty(query)
            ? await _options.LocalStore.GetContactsAsync(
                string.IsNullOrEmpty(addressBookId) ? null : addressBookId, limit, 0, ct).ConfigureAwait(false)
            : await _options.LocalStore.SearchContactsAsync(query, limit, ct).ConfigureAwait(false);

        var arr = new JsonArray();
        foreach (var c in contacts)
            arr.Add(ContactToJson(c));

        return (new JsonObject
        {
            ["ok"] = true,
            ["count"] = arr.Count,
            ["contacts"] = arr
        }, false);
    }

    private async Task<(JsonObject, bool)> ToolSaveContactAsync(JsonObject args, CancellationToken ct)
    {
        var displayName = GetString(args, "display_name").Trim();
        var email = GetString(args, "email").Trim();
        var secondary = GetString(args, "secondary_email").Trim();
        var groups = GetStringList(args, "groups");

        var emails = new List<string>();
        if (!string.IsNullOrEmpty(email)) emails.Add(email);
        if (!string.IsNullOrEmpty(secondary) && !emails.Contains(secondary, StringComparer.OrdinalIgnoreCase)) emails.Add(secondary);

        if (string.IsNullOrEmpty(displayName) && emails.Count == 0)
            return (MakeToolErrorPayload("Provide at least 'display_name' or 'email'."), true);

        var contactId = GetString(args, "contact_id").Trim();
        var contact = new ContactRecord(
            Id: string.IsNullOrEmpty(contactId) ? Guid.NewGuid().ToString("N") : contactId,
            DisplayName: string.IsNullOrEmpty(displayName) ? emails[0] : displayName,
            Emails: emails,
            Groups: groups);

        var addressBookId = GetString(args, "address_book_id").Trim();
        if (_options.ContactsProvider is not null && !string.IsNullOrEmpty(addressBookId))
        {
            var books = await _options.LocalStore.GetAddressBooksAsync(ct: ct).ConfigureAwait(false);
            var ab = books.FirstOrDefault(b => b.Id == addressBookId);
            if (ab is not null)
            {
                var acc = await _options.LocalStore.GetAccountAsync(ab.AccountId, ct).ConfigureAwait(false);
                if (acc is not null)
                    contact = await _options.ContactsProvider.UpsertContactAsync(acc, addressBookId, contact, ct).ConfigureAwait(false);
            }
        }

        await _options.LocalStore.UpsertContactsAsync([contact], ct).ConfigureAwait(false);
        return (new JsonObject
        {
            ["ok"] = true,
            ["contact"] = ContactToJson(contact)
        }, false);
    }

    private async Task<(JsonObject, bool)> ToolDeleteContactAsync(JsonObject args, CancellationToken ct)
    {
        var contactId = GetString(args, "contact_id").Trim();
        if (string.IsNullOrEmpty(contactId))
            return (MakeToolErrorPayload("Missing required 'contact_id' parameter."), true);

        var addressBookId = GetString(args, "address_book_id").Trim();
        if (_options.ContactsProvider is not null && !string.IsNullOrEmpty(addressBookId))
        {
            var books = await _options.LocalStore.GetAddressBooksAsync(ct: ct).ConfigureAwait(false);
            var ab = books.FirstOrDefault(b => b.Id == addressBookId);
            if (ab is not null)
            {
                var acc = await _options.LocalStore.GetAccountAsync(ab.AccountId, ct).ConfigureAwait(false);
                if (acc is not null)
                    await _options.ContactsProvider.DeleteContactAsync(acc, addressBookId, contactId, ct).ConfigureAwait(false);
            }
        }

        await _options.LocalStore.DeleteContactAsync(contactId, ct).ConfigureAwait(false);
        return (new JsonObject
        {
            ["ok"] = true,
            ["deleted"] = true,
            ["contact_id"] = contactId
        }, false);
    }

    private async Task<(JsonObject, bool)> ToolCheckEmailScamAsync(JsonObject args, CancellationToken ct)
    {
        var (msg, err) = await ResolveTargetMessageAsync(args, ct).ConfigureAwait(false);
        if (msg is null)
            return (MakeToolErrorPayload(err ?? "Message not found."), true);

        var useAi = GetBool(args, "use_ai");
        ScamAssessmentRecord assessment;
        if (_options.ScamShield is not null)
        {
            assessment = await _options.ScamShield.AssessMessageAsync(msg, context: null, allowRemoteAi: useAi, ct).ConfigureAwait(false);
        }
        else
        {
            assessment = await _options.LocalStore.GetScamAssessmentAsync(msg.Id, ct).ConfigureAwait(false)
                ?? new ScamAssessmentRecord(
                    msg.Id, msg.ThreadId, msg.AccountId,
                    msg.LocalScamScore, [], null, null, DateTimeOffset.UtcNow);
        }

        return (new JsonObject
        {
            ["ok"] = true,
            ["assessment"] = ScamAssessmentToJson(assessment)
        }, false);
    }

    private async Task<(JsonObject, bool)> ToolListScamAlertsAsync(JsonObject args, CancellationToken ct)
    {
        var limit = Math.Clamp(GetInt(args, "limit", 50), 1, 200);
        var assessments = await _options.LocalStore.ListScamAssessmentsAsync(limit, 0, ct).ConfigureAwait(false);
        var arr = new JsonArray();
        foreach (var a in assessments)
        {
            if (a.LocalScore > 0 || a.AiVerdict is not null || string.Equals(a.UserVerdict, "scam", StringComparison.OrdinalIgnoreCase))
                arr.Add(ScamAssessmentToJson(a));
        }

        return (new JsonObject
        {
            ["ok"] = true,
            ["count"] = arr.Count,
            ["alerts"] = arr
        }, false);
    }

    private async Task<(JsonObject, bool)> ToolBlockScamSenderAsync(JsonObject args, CancellationToken ct)
    {
        var threadId = GetString(args, "thread_id").Trim();
        var senderEmail = GetString(args, "sender_email").Trim().ToLowerInvariant();
        var singleDomain = GetString(args, "domain").Trim().ToLowerInvariant();
        var domains = GetStringList(args, "domains").Select(d => d.ToLowerInvariant()).ToList();
        var markAsSpam = GetBool(args, "mark_as_spam", fallback: true);
        var reason = GetString(args, "reason", "Blocked via MCP").Trim();

        if (!string.IsNullOrEmpty(singleDomain) && !domains.Contains(singleDomain, StringComparer.Ordinal))
            domains.Add(singleDomain);

        if (!string.IsNullOrEmpty(threadId) && string.IsNullOrEmpty(senderEmail))
        {
            var msgs = await _options.LocalStore.GetMessagesByThreadAsync(threadId, ct).ConfigureAwait(false);
            var first = msgs.OrderBy(m => m.Date).FirstOrDefault();
            if (first is not null)
                senderEmail = first.From.Email.Trim().ToLowerInvariant();
        }

        if (string.IsNullOrEmpty(senderEmail) && domains.Count == 0)
            return (MakeToolErrorPayload("Provide 'thread_id', 'sender_email', 'domain', or 'domains'."), true);

        var added = new JsonArray();
        var now = DateTimeOffset.UtcNow;

        if (!string.IsNullOrEmpty(senderEmail))
        {
            var entry = new ScamBlockedEntry("sender", senderEmail, reason, now);
            await _options.LocalStore.UpsertBlockedEntryAsync(entry, ct).ConfigureAwait(false);
            added.Add(BlockedEntryToJson(entry));
        }

        foreach (var d in domains)
        {
            if (CommonWebmailDomains.Contains(d))
                continue;
            var entry = new ScamBlockedEntry("domain", d, reason, now);
            await _options.LocalStore.UpsertBlockedEntryAsync(entry, ct).ConfigureAwait(false);
            added.Add(BlockedEntryToJson(entry));
        }

        if (markAsSpam && !string.IsNullOrEmpty(threadId))
        {
            var thread = await _options.LocalStore.GetThreadAsync(threadId, ct).ConfigureAwait(false);
            if (thread is not null)
            {
                await ApplyThreadMutationInternalAsync(thread, MailMutationKind.Archive, null, ct).ConfigureAwait(false);
                await ApplyThreadMutationInternalAsync(thread, MailMutationKind.AddLabel, "Spam", ct).ConfigureAwait(false);
            }
        }

        return (new JsonObject
        {
            ["ok"] = true,
            ["blocked_count"] = added.Count,
            ["blocked"] = added
        }, false);
    }

    private async Task<(JsonObject, bool)> ToolUnblockScamSenderAsync(JsonObject args, CancellationToken ct)
    {
        var value = GetString(args, "value").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(value))
            return (MakeToolErrorPayload("Missing required 'value' parameter."), true);

        var kind = GetString(args, "kind").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(kind))
            kind = value.Contains('@') ? "sender" : "domain";

        if (kind is not ("sender" or "domain"))
            return (MakeToolErrorPayload("Invalid kind. Expected 'sender' or 'domain'."), true);

        await _options.LocalStore.DeleteBlockedEntryAsync(kind, value, ct).ConfigureAwait(false);
        return (new JsonObject
        {
            ["ok"] = true,
            ["unblocked"] = true,
            ["kind"] = kind,
            ["value"] = value
        }, false);
    }

    private async Task<(JsonObject, bool)> ToolListBlockedSendersAsync(CancellationToken ct)
    {
        var entries = await _options.LocalStore.GetBlockedEntriesAsync(ct).ConfigureAwait(false);
        var arr = new JsonArray();
        foreach (var e in entries)
            arr.Add(BlockedEntryToJson(e));

        return (new JsonObject
        {
            ["ok"] = true,
            ["count"] = arr.Count,
            ["blocked"] = arr
        }, false);
    }

    private static string? NullIfBlank(string value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
