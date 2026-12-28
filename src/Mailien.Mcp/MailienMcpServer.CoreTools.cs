using System.Text;
using System.Text.Json.Nodes;
using Mailien.Domain;
using Mailien.Domain.Contracts;
using static Mailien.Mcp.JsonRpcHelpers;

namespace Mailien.Mcp;

public sealed partial class MailienMcpServer
{
    static readonly HashSet<string> CommonWebmailDomains =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "gmail.com", "googlemail.com", "outlook.com", "hotmail.com", "live.com",
        "icloud.com", "me.com", "yahoo.com", "fastmail.com", "proton.me", "protonmail.com"
    ];

    async Task<(JsonObject, bool)> ToolListAccountsAsync(McpPolicy policy, CancellationToken ct)
    {
        var accounts = await options.LocalStore.GetAccountsAsync(ct).ConfigureAwait(false);
        var arr = new JsonArray();
        foreach (var acc in accounts)
        {
            var ids = await options.LocalStore.GetIdentitiesAsync(acc.Id, ct).ConfigureAwait(false);
            arr.Add((JsonNode)AccountToJson(acc, ids));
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

    async Task<(JsonObject, bool)> ToolListMailboxesAsync(JsonObject args, CancellationToken ct)
    {
        string filterAccountId = GetString(args, "account_id").Trim();
        var accounts = await options.LocalStore.GetAccountsAsync(ct).ConfigureAwait(false);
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
            var mbs = await options.LocalStore.GetMailboxesAsync(acc.Id, ct).ConfigureAwait(false);
            foreach (var mb in mbs)
            {
                arr.Add((JsonNode)MailboxToJson(mb));
                string? role = mb.Role?.ToLowerInvariant();
                if (role is not null && unifiedUnread.ContainsKey(role))
                {
                    int cur = unifiedUnread[role]?.GetValue<int>() ?? 0;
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

    async Task<(JsonObject, bool)> ToolSyncMailAsync(JsonObject args, CancellationToken ct)
    {
        string accountId = GetString(args, "account_id").Trim();
        bool includeCalendar = GetBool(args, "include_calendar");
        bool includeContacts = GetBool(args, "include_contacts");

        if (options.DemoMode && options.SyncEngine is null)
        {
            var inbox = await options.LocalStore.ListThreadsAsync(label: "inbox", limit: 1000, ct: ct).ConfigureAwait(false);
            return (new JsonObject
            {
                ["ok"] = true,
                ["demo_mode"] = true,
                ["synced"] = true,
                ["unified_inbox_unread"] = inbox.Count(t => t.UnreadCount > 0)
            }, false);
        }

        if (options.SyncEngine is null)
            return (MakeToolErrorPayload("SyncEngine is unavailable."), true);

        if (!string.IsNullOrEmpty(accountId))
        {
            var syncRes = await options.SyncEngine.SyncAccountAsync(accountId, ct).ConfigureAwait(false);
            if (includeCalendar && options.CalendarProvider is not null)
            {
                var acc = await options.LocalStore.GetAccountAsync(accountId, ct).ConfigureAwait(false);
                if (acc is not null)
                {
                    var calRes = await options.CalendarProvider.SyncCalendarsAsync(acc, null, ct).ConfigureAwait(false);
                    foreach (var c in calRes.Calendars)
                        await options.LocalStore.UpsertCalendarAsync(c, ct).ConfigureAwait(false);
                    if (calRes.Events.Count > 0)
                        await options.LocalStore.UpsertCalendarEventsAsync(calRes.Events, ct).ConfigureAwait(false);
                }
            }
            if (includeContacts && options.ContactsProvider is not null)
            {
                var acc = await options.LocalStore.GetAccountAsync(accountId, ct).ConfigureAwait(false);
                if (acc is not null)
                {
                    var conRes = await options.ContactsProvider.SyncContactsAsync(acc, null, ct).ConfigureAwait(false);
                    foreach (var ab in conRes.AddressBooks)
                        await options.LocalStore.UpsertAddressBookAsync(ab, ct).ConfigureAwait(false);
                    if (conRes.Contacts.Count > 0)
                        await options.LocalStore.UpsertContactsAsync(conRes.Contacts, ct).ConfigureAwait(false);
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

        await options.SyncEngine.SyncAllAccountsAsync(ct).ConfigureAwait(false);
        return (new JsonObject
        {
            ["ok"] = true,
            ["completed"] = true,
            ["account_id"] = null
        }, false);
    }

    async Task<(JsonObject, bool)> ToolListThreadsAsync(JsonObject args, CancellationToken ct)
    {
        var (accountId, label, filter) = ResolveListThreadsScope(args);
        string query = GetString(args, "query").Trim();
        int limit = Math.Clamp(GetInt(args, "limit", 25), 1, 200);
        int offset = Math.Max(0, GetInt(args, "offset", 0));

        var threads = options.QueryEngine is not null
            ? await options.QueryEngine.QueryThreadsAsync(BuildListThreadsQuery(label, filter, query), Math.Min(limit + offset + 50, 500), 0, ct).ConfigureAwait(false)
            : await options.LocalStore.ListThreadsAsync(
                string.IsNullOrEmpty(accountId) ? null : accountId,
                string.IsNullOrEmpty(label) ? null : label,
                limit: 500,
                offset: 0,
                ct: ct).ConfigureAwait(false);

        var slice = FilterThreads(threads, accountId, filter, options.QueryEngine is null ? query : string.Empty)
            .Skip(offset)
            .Take(limit)
            .ToList();
        var arr = new JsonArray();
        foreach (var t in slice)
            arr.Add((JsonNode)ThreadToJson(t));

        return (new JsonObject
        {
            ["ok"] = true,
            ["count"] = arr.Count,
            ["threads"] = arr
        }, false);
    }

    static (string AccountId, string Label, string Filter) ResolveListThreadsScope(JsonObject args)
    {
        string scope = GetString(args, "scope", "unified:inbox").Trim();
        string accountId = GetString(args, "account_id").Trim();
        string label = GetString(args, "label").Trim();
        string filter = GetString(args, "filter", "all").Trim().ToLowerInvariant();

        if (scope.StartsWith("account:", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(accountId))
        {
            accountId = scope["account:".Length..].Trim();
        }
        else if (scope.StartsWith("mailbox:", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(label))
        {
            label = scope["mailbox:".Length..].Trim();
        }
        else if (string.IsNullOrEmpty(label))
        {
            string normalized = scope.ToLowerInvariant();
            if (normalized is "unified:inbox" or "inbox")
                label = "inbox";
            else if (normalized is "starred")
                filter = "starred";
            else if (normalized is "sent" or "drafts" or "trash" or "archive" or "spam" or "junk")
                label = normalized;
        }

        return (accountId, label, filter);
    }

    static string BuildListThreadsQuery(string label, string filter, string query)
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

        return string.Join(' ', parts);
    }

    static IEnumerable<ThreadRecord> FilterThreads(
        IReadOnlyList<ThreadRecord> threads,
        string accountId,
        string filter,
        string localQuery)
    {
        IEnumerable<ThreadRecord> filtered = threads;
        if (!string.IsNullOrEmpty(accountId))
            filtered = filtered.Where(t => t.AccountId == accountId);
        if (filter == "unread")
            filtered = filtered.Where(t => t.UnreadCount > 0);
        else if (filter == "starred")
            filtered = filtered.Where(t => t.IsStarred);
        if (!string.IsNullOrEmpty(localQuery))
        {
            filtered = filtered.Where(t =>
                t.Subject.Contains(localQuery, StringComparison.OrdinalIgnoreCase) ||
                t.Snippet.Contains(localQuery, StringComparison.OrdinalIgnoreCase));
        }

        return filtered;
    }

    async Task<(JsonObject, bool)> ToolSearchEmailsAsync(JsonObject args, CancellationToken ct)
    {
        string query = GetString(args, "query").Trim();
        string accountId = GetString(args, "account_id").Trim();
        string from = GetString(args, "from").Trim();
        string to = GetString(args, "to").Trim();
        string subject = GetString(args, "subject").Trim();
        string label = GetString(args, "label").Trim();
        bool hasAttachments = GetBool(args, "has_attachments");
        bool unreadOnly = GetBool(args, "unread_only");
        bool starredOnly = GetBool(args, "starred_only");
        bool includeTrashSpam = GetBool(args, "include_trash_spam");
        var afterDate = ParseIsoDate(GetString(args, "after_date"), endOfDayIfDateOnly: false);
        var beforeDate = ParseIsoDate(GetString(args, "before_date"), endOfDayIfDateOnly: true);
        int limit = Math.Clamp(GetInt(args, "limit", 25), 1, 200);
        int offset = Math.Max(0, GetInt(args, "offset", 0));

        IReadOnlyList<ThreadRecord> threads;
        if (options.QueryEngine is not null)
        {
            var parts = new List<string>();
            if (!string.IsNullOrEmpty(label)) parts.Add($"label:{label}");
            if (!string.IsNullOrEmpty(from)) parts.Add($"from:{from}");
            if (!string.IsNullOrEmpty(subject)) parts.Add($"subject:{subject}");
            if (hasAttachments) parts.Add("has:attachment");
            if (unreadOnly) parts.Add("unread:true");
            if (starredOnly) parts.Add("starred:true");
            if (!string.IsNullOrEmpty(query)) parts.Add(query);

            threads = await options.QueryEngine.QueryThreadsAsync(string.Join(' ', parts), 500, 0, ct).ConfigureAwait(false);
        }
        else
        {
            threads = await options.LocalStore.ListThreadsAsync(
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
            {
                continue;
            }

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

            if (!string.IsNullOrEmpty(to) || !string.IsNullOrEmpty(from) || (options.QueryEngine is null && !string.IsNullOrEmpty(query)))
            {
                var msgs = await options.LocalStore.GetMessagesByThreadAsync(t.Id, ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(from) && !msgs.Any(m =>
                        m.From.Email.Contains(from, StringComparison.OrdinalIgnoreCase) ||
                        m.From.Name.Contains(from, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(to) && !msgs.Any(m =>
                        m.To.Any(r => r.Email.Contains(to, StringComparison.OrdinalIgnoreCase) || r.Name.Contains(to, StringComparison.OrdinalIgnoreCase))))
                {
                    continue;
                }

                if (options.QueryEngine is null && !string.IsNullOrEmpty(query) &&
                    !t.Subject.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                    !t.Snippet.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                    !msgs.Any(m =>
                        m.BodyText.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        m.From.Formatted.Contains(query, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
            }

            results.Add(t);
        }

        var slice = results.Skip(offset).Take(limit).ToList();
        var arr = new JsonArray();
        foreach (var t in slice)
            arr.Add((JsonNode)ThreadToJson(t));

        return (new JsonObject
        {
            ["ok"] = true,
            ["count"] = arr.Count,
            ["total_matched"] = results.Count,
            ["threads"] = arr
        }, false);
    }

    async Task<(JsonObject, bool)> ToolGetThreadAsync(JsonObject args, CancellationToken ct)
    {
        string threadId = GetString(args, "thread_id").Trim();
        if (string.IsNullOrEmpty(threadId))
            return (MakeToolErrorPayload("Missing required 'thread_id' parameter."), true);

        string format = GetString(args, "format", "text");
        int maxBodyChars = GetInt(args, "max_body_chars", 50000);
        bool markAsRead = GetBool(args, "mark_as_read");

        var thread = await options.LocalStore.GetThreadAsync(threadId, ct).ConfigureAwait(false);
        if (thread is null)
            return (MakeToolErrorPayload($"Thread not found: {threadId}"), true);

        var msgs = (await options.LocalStore.GetMessagesByThreadAsync(threadId, ct).ConfigureAwait(false))
            .OrderBy(m => m.Date)
            .ToList();

        if (markAsRead && thread.UnreadCount > 0)
        {
            var unreadIds = msgs.Where(m => !m.IsRead).Select(m => m.Id).ToList();
            if (unreadIds.Count > 0)
            {
                await ApplyThreadMutationInternalAsync(thread, MailMutationKind.MarkRead, null, ct).ConfigureAwait(false);
                thread = await options.LocalStore.GetThreadAsync(threadId, ct).ConfigureAwait(false) ?? thread;
                msgs = [.. (await options.LocalStore.GetMessagesByThreadAsync(threadId, ct).ConfigureAwait(false)).OrderBy(m => m.Date)];
            }
        }

        var msgArr = new JsonArray();
        foreach (var m in msgs)
            msgArr.Add((JsonNode)MessageToJson(m, format, maxBodyChars));

        return (new JsonObject
        {
            ["ok"] = true,
            ["thread"] = ThreadToJson(thread),
            ["messages"] = msgArr
        }, false);
    }

    async Task<(JsonObject, bool)> ToolGetMessageAsync(JsonObject args, CancellationToken ct)
    {
        string messageId = GetString(args, "message_id").Trim();
        if (string.IsNullOrEmpty(messageId))
            return (MakeToolErrorPayload("Missing required 'message_id' parameter."), true);

        string format = GetString(args, "format", "text");
        int maxBodyChars = GetInt(args, "max_body_chars", 50000);

        var msg = await options.LocalStore.GetMessageAsync(messageId, ct).ConfigureAwait(false);
        if (msg is null)
            return (MakeToolErrorPayload($"Message not found: {messageId}"), true);

        return (new JsonObject
        {
            ["ok"] = true,
            ["message"] = MessageToJson(msg, format, maxBodyChars)
        }, false);
    }

    async Task<(JsonObject, bool)> ToolDownloadAttachmentAsync(JsonObject args, CancellationToken ct)
    {
        string attachmentId = GetString(args, "attachment_id").Trim();
        if (string.IsNullOrEmpty(attachmentId))
            return (MakeToolErrorPayload("Missing required 'attachment_id' parameter."), true);

        string messageId = GetString(args, "message_id").Trim();
        string destPath = GetString(args, "dest_path").Trim();
        bool includeText = GetBool(args, "include_text");

        MessageRecord? foundMsg = null;
        AttachmentRecord? foundAtt = null;

        if (!string.IsNullOrEmpty(messageId))
        {
            foundMsg = await options.LocalStore.GetMessageAsync(messageId, ct).ConfigureAwait(false);
            foundAtt = foundMsg?.Attachments.FirstOrDefault(a => a.Id == attachmentId);
        }
        else
        {
            var threads = await options.LocalStore.ListThreadsAsync(limit: 500, ct: ct).ConfigureAwait(false);
            foreach (var t in threads)
            {
                if (!t.HasAttachments)
                    continue;
                var msgs = await options.LocalStore.GetMessagesByThreadAsync(t.Id, ct).ConfigureAwait(false);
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

        var account = await options.LocalStore.GetAccountAsync(foundMsg.AccountId, ct).ConfigureAwait(false);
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
            string cacheDir = Path.GetFullPath(options.AttachmentCacheDirectory ?? Path.Combine(Path.GetTempPath(), "mailien-attachments"));
            _ = Directory.CreateDirectory(cacheDir);
            string safeFileName = Path.GetFileName(string.IsNullOrWhiteSpace(foundAtt.Filename) ? attachmentId : foundAtt.Filename);
            targetPath = Path.GetFullPath(Path.Combine(cacheDir, $"{attachmentId}_{safeFileName}"));
            if (!targetPath.StartsWith(cacheDir + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                return (MakeToolErrorPayload("Invalid attachment filename."), true);
        }

        string? parentDir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(parentDir))
            _ = Directory.CreateDirectory(parentDir);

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

    async Task<(JsonObject, bool)> ToolUpdateThreadAsync(JsonObject args, McpPolicy policy, CancellationToken ct)
    {
        string action = GetString(args, "action").Trim().ToLowerInvariant();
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

        string label = GetString(args, "label").Trim();
        bool needsLabel = action is "add_label" or "remove_label";
        if (needsLabel && string.IsNullOrEmpty(label))
            return (MakeToolErrorPayload($"Action '{action}' requires a 'label' parameter."), true);

        string mutationKind = action switch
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

        string? effectiveLabel = action switch
        {
            "untrash" => "Inbox",
            "spam" => "Spam",
            _ => string.IsNullOrEmpty(label) ? null : label
        };

        var results = new JsonArray();
        int succeeded = 0;
        int failed = 0;

        foreach (string tid in threadIds)
        {
            var thread = await options.LocalStore.GetThreadAsync(tid, ct).ConfigureAwait(false);
            if (thread is null)
            {
                failed++;
                results.Add((JsonNode)new JsonObject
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
            results.Add((JsonNode)new JsonObject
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

    async Task<(JsonObject, bool)> ToolDeleteThreadAsync(JsonObject args, McpPolicy policy, CancellationToken ct)
    {
        bool permanent = GetBool(args, "permanent");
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

    async Task ApplyThreadMutationInternalAsync(
        ThreadRecord thread,
        string mutationKind,
        string? label,
        CancellationToken ct)
    {
        var msgs = await options.LocalStore.GetMessagesByThreadAsync(thread.Id, ct).ConfigureAwait(false);
        var req = new MailMutationRequest(thread.AccountId, mutationKind, [.. msgs.Select(m => m.Id)], Label: label, ThreadId: thread.Id);
        await DispatchMutationAsync(thread.AccountId, req, ct).ConfigureAwait(false);

        if (mutationKind == MailMutationKind.PermanentDelete)
        {
            foreach (var m in msgs)
                await options.LocalStore.DeleteMessageAsync(m.Id, ct).ConfigureAwait(false);
            await options.LocalStore.DeleteThreadAsync(thread.Id, ct).ConfigureAwait(false);
            return;
        }

        var updatedMsgs = msgs.Select(m => ApplyMessageMutation(m, mutationKind, label)).ToList();
        if (updatedMsgs.Count > 0)
            await options.LocalStore.UpsertMessagesAsync(updatedMsgs, ct).ConfigureAwait(false);

        var updatedThread = BuildUpdatedThread(thread, updatedMsgs, mutationKind, label);
        await options.LocalStore.UpsertThreadsAsync([updatedThread], ct).ConfigureAwait(false);
    }

    async Task DispatchMutationAsync(string accountId, MailMutationRequest req, CancellationToken ct)
    {
        if (options.SyncEngine is not null)
        {
            await options.SyncEngine.EnqueueMutationAsync(req, ct).ConfigureAwait(false);
            return;
        }

        var provider = ResolveMailProvider(accountId);
        if (provider is null)
            return;

        var acc = await options.LocalStore.GetAccountAsync(accountId, ct).ConfigureAwait(false);
        if (acc is not null)
            await provider.ApplyMutationAsync(acc, req, ct).ConfigureAwait(false);
    }

    static MessageRecord ApplyMessageMutation(MessageRecord msg, string mutationKind, string? label)
    {
        var labels = ApplyLabelMutation(msg.Labels, mutationKind, label);
        bool isRead = mutationKind switch
        {
            MailMutationKind.MarkRead => true,
            MailMutationKind.MarkUnread => false,
            _ => msg.IsRead
        };
        bool isStarred = mutationKind switch
        {
            MailMutationKind.Star => true,
            MailMutationKind.Unstar => false,
            _ => msg.IsStarred
        };
        return msg with { IsRead = isRead, IsStarred = isStarred, Labels = labels };
    }

    static List<string> ApplyLabelMutation(IReadOnlyList<string> currentLabels, string mutationKind, string? label)
    {
        var labels = new List<string>(currentLabels);
        switch (mutationKind)
        {
            case MailMutationKind.Archive:
                _ = labels.RemoveAll(l => l.Equals("Inbox", StringComparison.OrdinalIgnoreCase));
                break;
            case MailMutationKind.Trash:
                _ = labels.RemoveAll(l => l.Equals("Inbox", StringComparison.OrdinalIgnoreCase));
                AddLabelIfMissing(labels, "Trash");
                break;
            case MailMutationKind.AddLabel when !string.IsNullOrWhiteSpace(label):
                AddLabelIfMissing(labels, label);
                break;
            case MailMutationKind.RemoveLabel when !string.IsNullOrWhiteSpace(label):
                _ = labels.RemoveAll(l => l.Equals(label, StringComparison.OrdinalIgnoreCase));
                break;
            default:
                break;
        }
        return labels;
    }

    static void AddLabelIfMissing(List<string> labels, string label)
    {
        if (!labels.Any(l => l.Equals(label, StringComparison.OrdinalIgnoreCase)))
            labels.Add(label);
    }

    static ThreadRecord BuildUpdatedThread(
        ThreadRecord thread,
        List<MessageRecord> updatedMsgs,
        string mutationKind,
        string? label) => thread with
        {
            UnreadCount = mutationKind switch
            {
                MailMutationKind.MarkRead => 0,
                MailMutationKind.MarkUnread => Math.Max(1, updatedMsgs.Count),
                _ => updatedMsgs.Count > 0 ? updatedMsgs.Count(m => !m.IsRead) : thread.UnreadCount
            },
            IsStarred = mutationKind == MailMutationKind.Star
                || (mutationKind != MailMutationKind.Unstar && (updatedMsgs.Count > 0 ? updatedMsgs.Any(m => m.IsStarred) : thread.IsStarred)),
            Labels = ApplyLabelMutation(thread.Labels, mutationKind, label)
        };

    async Task<(JsonObject, bool)> ToolSendEmailAsync(JsonObject args, McpPolicy policy, CancellationToken ct)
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

        string subject = GetString(args, "subject");
        string bodyText = GetString(args, "body_text");
        string bodyHtml = GetString(args, "body_html");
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

    async Task<(JsonObject, bool)> ToolReplyToMessageAsync(JsonObject args, McpPolicy policy, CancellationToken ct)
    {
        bool asDraft = GetBool(args, "as_draft");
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
        string subject = GetString(args, "subject").Trim();
        if (string.IsNullOrEmpty(subject))
        {
            subject = orig.Subject.StartsWith("Re:", StringComparison.OrdinalIgnoreCase)
                ? orig.Subject
                : $"Re: {orig.Subject}";
        }

        string bodyText = GetString(args, "body_text");
        if (GetBool(args, "quote_original", fallback: true))
            bodyText += QuotePlainReply(orig);
        string bodyHtml = GetString(args, "body_html");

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
            await options.LocalStore.UpsertDraftAsync(draft, ct).ConfigureAwait(false);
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

    async Task<(JsonObject, bool)> ToolForwardMessageAsync(JsonObject args, McpPolicy policy, CancellationToken ct)
    {
        bool asDraft = GetBool(args, "as_draft");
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

        string subject = GetString(args, "subject").Trim();
        if (string.IsNullOrEmpty(subject))
        {
            subject = orig.Subject.StartsWith("Fwd:", StringComparison.OrdinalIgnoreCase)
                ? orig.Subject
                : $"Fwd: {orig.Subject}";
        }

        string intro = GetString(args, "body_text");
        string bodyText = $"{intro}\n\n---------- Forwarded message ---------\n" +
                       $"From: {orig.From.Formatted}\nDate: {orig.Date:R}\nSubject: {orig.Subject}\n\n{orig.BodyText}";
        string bodyHtml = GetString(args, "body_html");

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
            await options.LocalStore.UpsertDraftAsync(draft, ct).ConfigureAwait(false);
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

    async Task<(MessageRecord? Message, string? Error)> ResolveTargetMessageAsync(JsonObject args, CancellationToken ct)
    {
        string messageId = GetString(args, "message_id").Trim();
        string threadId = GetString(args, "thread_id").Trim();
        if (string.IsNullOrEmpty(messageId) && string.IsNullOrEmpty(threadId))
            return (null, "Provide either 'message_id' or 'thread_id'.");

        if (!string.IsNullOrEmpty(messageId))
        {
            var msg = await options.LocalStore.GetMessageAsync(messageId, ct).ConfigureAwait(false);
            return msg is null ? (null, $"Message not found: {messageId}") : (msg, null);
        }

        var msgs = await options.LocalStore.GetMessagesByThreadAsync(threadId, ct).ConfigureAwait(false);
        var latest = msgs.OrderByDescending(m => m.Date).FirstOrDefault();
        return latest is null ? (null, $"No messages found for thread: {threadId}") : (latest, null);
    }

    async Task<(string? SentId, string? Error)> SendMessageInternalAsync(
        AccountRecord account,
        SendMessageRequest req,
        CancellationToken ct)
    {
        var provider = ResolveMailProvider(account.Id);
        if (provider is not null)
        {
            string sentId = await provider.SendMessageAsync(account, req, ct).ConfigureAwait(false);
            return (sentId, null);
        }

        if (options.DemoMode)
            return ($"demo-sent-{Guid.NewGuid():N}", null);

        return (null, "Mail provider is unavailable for sending.");
    }

    async Task<(JsonObject, bool)> ToolListDraftsAsync(JsonObject args, CancellationToken ct)
    {
        string accountId = GetString(args, "account_id").Trim();
        var drafts = await options.LocalStore.ListDraftsAsync(
            string.IsNullOrEmpty(accountId) ? null : accountId, ct).ConfigureAwait(false);
        var arr = new JsonArray();
        foreach (var d in drafts)
            arr.Add((JsonNode)DraftToJson(d));

        return (new JsonObject
        {
            ["ok"] = true,
            ["count"] = arr.Count,
            ["drafts"] = arr
        }, false);
    }

    async Task<(JsonObject, bool)> ToolSaveDraftAsync(JsonObject args, CancellationToken ct)
    {
        string draftId = GetString(args, "draft_id").Trim();
        var existing = string.IsNullOrEmpty(draftId)
            ? null
            : await options.LocalStore.GetDraftAsync(draftId, ct).ConfigureAwait(false);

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

        string? bodyHtml = args.ContainsKey("body_html") ? GetString(args, "body_html") : existing?.BodyHtml;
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

        await options.LocalStore.UpsertDraftAsync(draft, ct).ConfigureAwait(false);
        return (new JsonObject
        {
            ["ok"] = true,
            ["draft"] = DraftToJson(draft)
        }, false);
    }

    async Task<(JsonObject, bool)> ToolDeleteDraftAsync(JsonObject args, CancellationToken ct)
    {
        string draftId = GetString(args, "draft_id").Trim();
        if (string.IsNullOrEmpty(draftId))
            return (MakeToolErrorPayload("Missing required 'draft_id' parameter."), true);

        var existing = await options.LocalStore.GetDraftAsync(draftId, ct).ConfigureAwait(false);
        if (existing is null)
            return (MakeToolErrorPayload($"Draft not found: {draftId}"), true);

        await options.LocalStore.DeleteDraftAsync(draftId, ct).ConfigureAwait(false);
        return (new JsonObject
        {
            ["ok"] = true,
            ["deleted"] = true,
            ["draft_id"] = draftId
        }, false);
    }

    async Task<(JsonObject, bool)> ToolSendDraftAsync(JsonObject args, McpPolicy policy, CancellationToken ct)
    {
        // SECURITY INVARIANT: strictly enforce AllowSend policy.
        if (!policy.AllowSend)
            return (MakeToolErrorPayload("Sending email is disabled by MCP policy (AllowSend=false)."), true);

        string draftId = GetString(args, "draft_id").Trim();
        if (string.IsNullOrEmpty(draftId))
            return (MakeToolErrorPayload("Missing required 'draft_id' parameter."), true);

        var draft = await options.LocalStore.GetDraftAsync(draftId, ct).ConfigureAwait(false);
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

        await options.LocalStore.DeleteDraftAsync(draft.Id, ct).ConfigureAwait(false);
        return (new JsonObject
        {
            ["ok"] = true,
            ["sent"] = true,
            ["draft_id"] = draft.Id,
            ["message_id"] = sentId
        }, false);
    }

    async Task<(JsonObject, bool)> ToolListCalendarsAsync(JsonObject args, CancellationToken ct)
    {
        string accountId = GetString(args, "account_id").Trim();
        var calendars = await options.LocalStore.GetCalendarsAsync(
            string.IsNullOrEmpty(accountId) ? null : accountId, ct).ConfigureAwait(false);
        var arr = new JsonArray();
        foreach (var c in calendars)
            arr.Add((JsonNode)CalendarToJson(c));

        return (new JsonObject
        {
            ["ok"] = true,
            ["count"] = arr.Count,
            ["calendars"] = arr
        }, false);
    }

    async Task<(JsonObject, bool)> ToolListCalendarEventsAsync(JsonObject args, CancellationToken ct)
    {
        var start = ParseIsoDate(GetString(args, "start_date"), endOfDayIfDateOnly: false)
            ?? new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero);
        var end = ParseIsoDate(GetString(args, "end_date"), endOfDayIfDateOnly: true)
            ?? start.AddDays(7);
        string calendarId = GetString(args, "calendar_id").Trim();
        bool onlyVisible = GetBool(args, "only_visible");

        HashSet<string>? visibleIds = null;
        if (onlyVisible)
        {
            var cals = await options.LocalStore.GetCalendarsAsync(ct: ct).ConfigureAwait(false);
            visibleIds = cals.Where(c => c.IsVisible).Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        }

        var events = await options.LocalStore.GetCalendarEventsAsync(
            start, end, string.IsNullOrEmpty(calendarId) ? null : calendarId, ct).ConfigureAwait(false);
        var arr = new JsonArray();
        foreach (var ev in events)
        {
            if (visibleIds is not null && !visibleIds.Contains(ev.CalendarId))
                continue;
            arr.Add((JsonNode)EventToJson(ev));
        }

        return (new JsonObject
        {
            ["ok"] = true,
            ["count"] = arr.Count,
            ["events"] = arr
        }, false);
    }

    async Task<(JsonObject, bool)> ToolSaveCalendarEventAsync(JsonObject args, CancellationToken ct)
    {
        string title = GetString(args, "title").Trim();
        if (string.IsNullOrEmpty(title))
            return (MakeToolErrorPayload("Missing required 'title' parameter."), true);

        bool allDay = GetBool(args, "all_day");
        var start = CombineDateAndTime(GetString(args, "start_date"), GetString(args, "start_time"), allDay);
        if (start is null)
            return (MakeToolErrorPayload("Valid 'start_date' is required."), true);

        string endDateStr = GetString(args, "end_date");
        string endTimeStr = GetString(args, "end_time");
        var end = CombineDateAndTime(
            string.IsNullOrWhiteSpace(endDateStr) ? GetString(args, "start_date") : endDateStr,
            endTimeStr,
            allDay,
            fallback: allDay ? start.Value.AddDays(1) : start.Value.AddHours(1));
        if (end is null || (string.IsNullOrWhiteSpace(endDateStr) && string.IsNullOrWhiteSpace(endTimeStr)))
            end = allDay ? start.Value.AddDays(1) : start.Value.AddHours(1);

        string calendarId = GetString(args, "calendar_id").Trim();
        var calendars = await options.LocalStore.GetCalendarsAsync(ct: ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(calendarId))
        {
            var primary = calendars.FirstOrDefault(c => c.IsDefault && !c.IsReadOnly)
                ?? calendars.FirstOrDefault(c => !c.IsReadOnly)
                ?? (calendars.Count > 0 ? calendars[0] : null);
            calendarId = primary?.Id ?? "default";
        }

        var attendees = ParseRecipients(args, "attendees").Select(a => a.Email).ToList();
        string eventId = GetString(args, "event_id").Trim();
        var ev = new CalendarEventRecord(
            Id: string.IsNullOrEmpty(eventId) ? Guid.NewGuid().ToString("N") : eventId,
            CalendarId: calendarId,
            Title: title,
            Start: start.Value,
            End: end.Value,
            AttendeeEmails: attendees,
            IsAllDay: allDay);

        var cal = calendars.FirstOrDefault(c => c.Id == calendarId);
        if (options.CalendarProvider is not null && cal is not null)
        {
            var acc = await options.LocalStore.GetAccountAsync(cal.AccountId, ct).ConfigureAwait(false);
            if (acc is not null)
                ev = await options.CalendarProvider.UpsertEventAsync(acc, ev, ct).ConfigureAwait(false);
        }

        await options.LocalStore.UpsertCalendarEventsAsync([ev], ct).ConfigureAwait(false);
        return (new JsonObject
        {
            ["ok"] = true,
            ["event"] = EventToJson(ev)
        }, false);
    }

    async Task<(JsonObject, bool)> ToolDeleteCalendarEventAsync(JsonObject args, CancellationToken ct)
    {
        string eventId = GetString(args, "event_id").Trim();
        if (string.IsNullOrEmpty(eventId))
            return (MakeToolErrorPayload("Missing required 'event_id' parameter."), true);

        string calendarId = GetString(args, "calendar_id").Trim();
        if (options.CalendarProvider is not null && !string.IsNullOrEmpty(calendarId))
        {
            var cals = await options.LocalStore.GetCalendarsAsync(ct: ct).ConfigureAwait(false);
            var cal = cals.FirstOrDefault(c => c.Id == calendarId);
            if (cal is not null)
            {
                var acc = await options.LocalStore.GetAccountAsync(cal.AccountId, ct).ConfigureAwait(false);
                if (acc is not null)
                    await options.CalendarProvider.DeleteEventAsync(acc, calendarId, eventId, ct).ConfigureAwait(false);
            }
        }

        await options.LocalStore.DeleteCalendarEventAsync(eventId, ct).ConfigureAwait(false);
        return (new JsonObject
        {
            ["ok"] = true,
            ["deleted"] = true,
            ["event_id"] = eventId
        }, false);
    }

    async Task<(JsonObject, bool)> ToolRsvpInviteAsync(JsonObject args, McpPolicy policy, CancellationToken ct)
    {
        string messageId = GetString(args, "message_id").Trim();
        string status = GetString(args, "status").Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(messageId))
            return (MakeToolErrorPayload("Missing required 'message_id' parameter."), true);
        if (status is not ("ACCEPTED" or "TENTATIVE" or "DECLINED"))
            return (MakeToolErrorPayload("Invalid status. Expected ACCEPTED, TENTATIVE, or DECLINED."), true);

        var msg = await options.LocalStore.GetMessageAsync(messageId, ct).ConfigureAwait(false);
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
        await options.LocalStore.UpsertAnnotationAsync(annotation, ct).ConfigureAwait(false);

        bool replySent = false;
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

    async Task<(JsonObject, bool)> ToolListAddressBooksAsync(JsonObject args, CancellationToken ct)
    {
        string accountId = GetString(args, "account_id").Trim();
        var books = await options.LocalStore.GetAddressBooksAsync(
            string.IsNullOrEmpty(accountId) ? null : accountId, ct).ConfigureAwait(false);
        var arr = new JsonArray();
        foreach (var b in books)
            arr.Add((JsonNode)AddressBookToJson(b));

        return (new JsonObject
        {
            ["ok"] = true,
            ["count"] = arr.Count,
            ["address_books"] = arr
        }, false);
    }

    async Task<(JsonObject, bool)> ToolSearchContactsAsync(JsonObject args, CancellationToken ct)
    {
        string query = GetString(args, "query").Trim();
        string addressBookId = GetString(args, "address_book_id").Trim();
        int limit = Math.Clamp(GetInt(args, "limit", 50), 1, 200);

        var contacts = string.IsNullOrEmpty(query)
            ? await options.LocalStore.GetContactsAsync(
                string.IsNullOrEmpty(addressBookId) ? null : addressBookId, limit, 0, ct).ConfigureAwait(false)
            : await options.LocalStore.SearchContactsAsync(query, limit, ct).ConfigureAwait(false);

        var arr = new JsonArray();
        foreach (var c in contacts)
            arr.Add((JsonNode)ContactToJson(c));

        return (new JsonObject
        {
            ["ok"] = true,
            ["count"] = arr.Count,
            ["contacts"] = arr
        }, false);
    }

    async Task<(JsonObject, bool)> ToolSaveContactAsync(JsonObject args, CancellationToken ct)
    {
        string displayName = GetString(args, "display_name").Trim();
        string email = GetString(args, "email").Trim();
        string secondary = GetString(args, "secondary_email").Trim();
        var groups = GetStringList(args, "groups");

        var emails = new List<string>();
        if (!string.IsNullOrEmpty(email)) emails.Add(email);
        if (!string.IsNullOrEmpty(secondary) && !emails.Contains(secondary, StringComparer.OrdinalIgnoreCase)) emails.Add(secondary);

        if (string.IsNullOrEmpty(displayName) && emails.Count == 0)
            return (MakeToolErrorPayload("Provide at least 'display_name' or 'email'."), true);

        string contactId = GetString(args, "contact_id").Trim();
        var contact = new ContactRecord(
            Id: string.IsNullOrEmpty(contactId) ? Guid.NewGuid().ToString("N") : contactId,
            DisplayName: string.IsNullOrEmpty(displayName) ? emails[0] : displayName,
            Emails: emails,
            Groups: groups);

        string addressBookId = GetString(args, "address_book_id").Trim();
        if (options.ContactsProvider is not null && !string.IsNullOrEmpty(addressBookId))
        {
            var books = await options.LocalStore.GetAddressBooksAsync(ct: ct).ConfigureAwait(false);
            var ab = books.FirstOrDefault(b => b.Id == addressBookId);
            if (ab is not null)
            {
                var acc = await options.LocalStore.GetAccountAsync(ab.AccountId, ct).ConfigureAwait(false);
                if (acc is not null)
                    contact = await options.ContactsProvider.UpsertContactAsync(acc, addressBookId, contact, ct).ConfigureAwait(false);
            }
        }

        await options.LocalStore.UpsertContactsAsync([contact], ct).ConfigureAwait(false);
        return (new JsonObject
        {
            ["ok"] = true,
            ["contact"] = ContactToJson(contact)
        }, false);
    }

    async Task<(JsonObject, bool)> ToolDeleteContactAsync(JsonObject args, CancellationToken ct)
    {
        string contactId = GetString(args, "contact_id").Trim();
        if (string.IsNullOrEmpty(contactId))
            return (MakeToolErrorPayload("Missing required 'contact_id' parameter."), true);

        string addressBookId = GetString(args, "address_book_id").Trim();
        if (options.ContactsProvider is not null && !string.IsNullOrEmpty(addressBookId))
        {
            var books = await options.LocalStore.GetAddressBooksAsync(ct: ct).ConfigureAwait(false);
            var ab = books.FirstOrDefault(b => b.Id == addressBookId);
            if (ab is not null)
            {
                var acc = await options.LocalStore.GetAccountAsync(ab.AccountId, ct).ConfigureAwait(false);
                if (acc is not null)
                    await options.ContactsProvider.DeleteContactAsync(acc, addressBookId, contactId, ct).ConfigureAwait(false);
            }
        }

        await options.LocalStore.DeleteContactAsync(contactId, ct).ConfigureAwait(false);
        return (new JsonObject
        {
            ["ok"] = true,
            ["deleted"] = true,
            ["contact_id"] = contactId
        }, false);
    }

    async Task<(JsonObject, bool)> ToolCheckEmailScamAsync(JsonObject args, CancellationToken ct)
    {
        var (msg, err) = await ResolveTargetMessageAsync(args, ct).ConfigureAwait(false);
        if (msg is null)
            return (MakeToolErrorPayload(err ?? "Message not found."), true);

        bool useAi = GetBool(args, "use_ai");
        var assessment = options.ScamShield is not null
            ? await options.ScamShield.AssessMessageAsync(msg, context: null, allowRemoteAi: useAi, ct).ConfigureAwait(false)
            : await options.LocalStore.GetScamAssessmentAsync(msg.Id, ct).ConfigureAwait(false)
                ?? new ScamAssessmentRecord(
                    msg.Id, msg.ThreadId, msg.AccountId,
                    msg.LocalScamScore, [], null, null, DateTimeOffset.UtcNow);
        return (new JsonObject
        {
            ["ok"] = true,
            ["assessment"] = ScamAssessmentToJson(assessment)
        }, false);
    }

    async Task<(JsonObject, bool)> ToolListScamAlertsAsync(JsonObject args, CancellationToken ct)
    {
        int limit = Math.Clamp(GetInt(args, "limit", 50), 1, 200);
        var assessments = await options.LocalStore.ListScamAssessmentsAsync(limit, 0, ct).ConfigureAwait(false);
        var arr = new JsonArray();
        foreach (var a in assessments)
        {
            if (a.LocalScore > 0 || a.AiVerdict is not null || string.Equals(a.UserVerdict, "scam", StringComparison.OrdinalIgnoreCase))
                arr.Add((JsonNode)ScamAssessmentToJson(a));
        }

        return (new JsonObject
        {
            ["ok"] = true,
            ["count"] = arr.Count,
            ["alerts"] = arr
        }, false);
    }

    async Task<(JsonObject, bool)> ToolBlockScamSenderAsync(JsonObject args, CancellationToken ct)
    {
        string threadId = GetString(args, "thread_id").Trim();
        string senderEmail = GetString(args, "sender_email").Trim().ToLowerInvariant();
        string singleDomain = GetString(args, "domain").Trim().ToLowerInvariant();
        var domains = GetStringList(args, "domains").Select(d => d.ToLowerInvariant()).ToList();
        bool markAsSpam = GetBool(args, "mark_as_spam", fallback: true);
        string reason = GetString(args, "reason", "Blocked via MCP").Trim();

        if (!string.IsNullOrEmpty(singleDomain) && !domains.Contains(singleDomain, StringComparer.Ordinal))
            domains.Add(singleDomain);

        if (!string.IsNullOrEmpty(threadId) && string.IsNullOrEmpty(senderEmail))
        {
            var msgs = await options.LocalStore.GetMessagesByThreadAsync(threadId, ct).ConfigureAwait(false);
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
            await options.LocalStore.UpsertBlockedEntryAsync(entry, ct).ConfigureAwait(false);
            added.Add((JsonNode)BlockedEntryToJson(entry));
        }

        foreach (string? d in domains)
        {
            if (CommonWebmailDomains.Contains(d))
                continue;
            var entry = new ScamBlockedEntry("domain", d, reason, now);
            await options.LocalStore.UpsertBlockedEntryAsync(entry, ct).ConfigureAwait(false);
            added.Add((JsonNode)BlockedEntryToJson(entry));
        }

        if (markAsSpam && !string.IsNullOrEmpty(threadId))
        {
            var thread = await options.LocalStore.GetThreadAsync(threadId, ct).ConfigureAwait(false);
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

    async Task<(JsonObject, bool)> ToolUnblockScamSenderAsync(JsonObject args, CancellationToken ct)
    {
        string value = GetString(args, "value").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(value))
            return (MakeToolErrorPayload("Missing required 'value' parameter."), true);

        string kind = GetString(args, "kind").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(kind))
            kind = value.Contains('@') ? "sender" : "domain";

        if (kind is not ("sender" or "domain"))
            return (MakeToolErrorPayload("Invalid kind. Expected 'sender' or 'domain'."), true);

        await options.LocalStore.DeleteBlockedEntryAsync(kind, value, ct).ConfigureAwait(false);
        return (new JsonObject
        {
            ["ok"] = true,
            ["unblocked"] = true,
            ["kind"] = kind,
            ["value"] = value
        }, false);
    }

    async Task<(JsonObject, bool)> ToolListBlockedSendersAsync(CancellationToken ct)
    {
        var entries = await options.LocalStore.GetBlockedEntriesAsync(ct).ConfigureAwait(false);
        var arr = new JsonArray();
        foreach (var e in entries)
            arr.Add((JsonNode)BlockedEntryToJson(e));

        return (new JsonObject
        {
            ["ok"] = true,
            ["count"] = arr.Count,
            ["blocked"] = arr
        }, false);
    }

    static string? NullIfBlank(string value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
