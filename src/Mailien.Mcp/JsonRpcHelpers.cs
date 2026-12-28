using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mailien.Domain;

namespace Mailien.Mcp;

static class JsonRpcHelpers
{
    public const string DefaultProtocolVersion = "2025-03-26";

    public static JsonObject MakeErrorResponse(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["error"] = new JsonObject
        {
            ["code"] = code,
            ["message"] = message
        }
    };

    public static JsonObject MakeResultResponse(JsonNode? id, JsonNode result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["result"] = result
    };

    public static JsonObject MakeToolErrorPayload(string message) => new()
    {
        ["ok"] = false,
        ["error"] = message
    };

    public static JsonObject MakeToolCallResponse(JsonObject payload, bool isError)
    {
        var textContent = new JsonObject
        {
            ["type"] = "text",
            ["text"] = payload.ToJsonString(new JsonSerializerOptions { WriteIndented = true })
        };

        var result = new JsonObject
        {
            ["content"] = new JsonArray(textContent),
            ["structuredContent"] = payload.DeepClone()
        };
        if (isError)
            result["isError"] = true;
        return result;
    }

    public static JsonObject PropStr(string description, params string[] enumValues)
    {
        var o = new JsonObject
        {
            ["type"] = "string",
            ["description"] = description
        };
        if (enumValues.Length > 0)
        {
            var arr = new JsonArray();
            foreach (string v in enumValues)
                arr.Add((JsonNode?)v);
            o["enum"] = arr;
        }
        return o;
    }

    public static JsonObject PropBool(string description) => new()
    {
        ["type"] = "boolean",
        ["description"] = description
    };

    public static JsonObject PropInt(string description) => new()
    {
        ["type"] = "integer",
        ["description"] = description
    };

    public static JsonObject PropStrArray(string description) => new()
    {
        ["type"] = "array",
        ["items"] = new JsonObject { ["type"] = "string" },
        ["description"] = description
    };

    public static JsonObject PropRecipients(string description) => new()
    {
        ["description"] = description + " Accepts either a comma-separated string or an array of email strings/objects.",
        ["oneOf"] = new JsonArray(
            new JsonObject { ["type"] = "string" },
            new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject { ["type"] = "string" }
            })
    };

    public static JsonObject MakeToolDef(
        string name,
        string description,
        JsonObject properties,
        string[] required,
        bool readOnly,
        bool destructive,
        bool idempotent,
        bool openWorld)
    {
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties
        };
        if (required.Length > 0)
        {
            var reqArr = new JsonArray();
            foreach (string r in required)
                reqArr.Add((JsonNode?)r);
            schema["required"] = reqArr;
        }

        return new JsonObject
        {
            ["name"] = name,
            ["description"] = description,
            ["inputSchema"] = schema,
            ["annotations"] = new JsonObject
            {
                ["readOnlyHint"] = readOnly,
                ["destructiveHint"] = destructive,
                ["idempotentHint"] = idempotent,
                ["openWorldHint"] = openWorld
            }
        };
    }

    public static string GetString(JsonObject args, string key, string fallback = "")
    {
        if (!args.TryGetPropertyValue(key, out var node) || node is null)
            return fallback;
        return node is JsonValue val && val.TryGetValue<string>(out string? s) ? s : fallback;
    }

    public static bool GetBool(JsonObject args, string key, bool fallback = false)
    {
        if (!args.TryGetPropertyValue(key, out var node) || node is null)
            return fallback;
        if (node is JsonValue val)
        {
            if (val.TryGetValue<bool>(out bool b))
                return b;
            if (val.TryGetValue<string>(out string? s) && bool.TryParse(s, out bool parsed))
                return parsed;
        }
        return fallback;
    }

    public static int GetInt(JsonObject args, string key, int fallback = 0)
    {
        if (!args.TryGetPropertyValue(key, out var node) || node is null)
            return fallback;
        if (node is JsonValue val)
        {
            if (val.TryGetValue<int>(out int i))
                return i;
            if (val.TryGetValue<long>(out long l))
                return (int)Math.Clamp(l, int.MinValue, int.MaxValue);
            if (val.TryGetValue<double>(out double d))
                return (int)Math.Clamp(d, int.MinValue, int.MaxValue);
            if (val.TryGetValue<string>(out string? s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                return parsed;
        }
        return fallback;
    }

    public static List<string> GetStringList(JsonObject args, string key)
    {
        var result = new List<string>();
        if (!args.TryGetPropertyValue(key, out var node) || node is null)
            return result;

        if (node is JsonValue val && val.TryGetValue<string>(out string? single))
        {
            string trimmed = single.Trim();
            if (!string.IsNullOrEmpty(trimmed))
                result.Add(trimmed);
            return result;
        }

        if (node is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is JsonValue iv && iv.TryGetValue<string>(out string? s))
                {
                    string trimmed = s.Trim();
                    if (!string.IsNullOrEmpty(trimmed) && !result.Contains(trimmed, StringComparer.Ordinal))
                        result.Add(trimmed);
                }
            }
        }
        return result;
    }

    public static List<string> CollectThreadIds(JsonObject args)
    {
        var ids = GetStringList(args, "thread_ids");
        string single = GetString(args, "thread_id").Trim();
        if (!string.IsNullOrEmpty(single) && !ids.Contains(single, StringComparer.Ordinal))
            ids.Insert(0, single);
        return ids;
    }

    public static List<EmailAddress> ParseRecipients(JsonObject args, string key)
    {
        var list = new List<EmailAddress>();
        if (!args.TryGetPropertyValue(key, out var node) || node is null)
            return list;

        if (node is JsonValue val && val.TryGetValue<string>(out string? raw))
        {
            list.AddRange(ParseAddressListString(raw));
            return list;
        }

        if (node is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is JsonValue iv && iv.TryGetValue<string>(out string? s))
                {
                    list.AddRange(ParseAddressListString(s));
                }
                else if (item is JsonObject obj)
                {
                    string email = GetString(obj, "email").Trim();
                    string name = GetString(obj, "name").Trim();
                    if (!string.IsNullOrEmpty(email))
                        list.Add(new EmailAddress(name, email));
                }
            }
        }
        return list;
    }

    public static List<EmailAddress> ParseAddressListString(string raw)
    {
        var list = new List<EmailAddress>();
        if (string.IsNullOrWhiteSpace(raw))
            return list;

        var parts = SplitOutsideQuotes(raw, ',');
        foreach (string part in parts)
        {
            string trimmed = part.Trim();
            if (string.IsNullOrEmpty(trimmed))
                continue;

            int lt = trimmed.IndexOf('<');
            int gt = trimmed.LastIndexOf('>');
            if (lt >= 0 && gt > lt)
            {
                string name = trimmed[..lt].Trim().Trim('"');
                string email = trimmed[(lt + 1)..gt].Trim();
                if (!string.IsNullOrEmpty(email))
                    list.Add(new EmailAddress(name, email));
            }
            else if (trimmed.Contains('@'))
            {
                list.Add(new EmailAddress(string.Empty, trimmed));
            }
        }
        return list;
    }

    static List<string> SplitOutsideQuotes(string input, char delimiter)
    {
        var result = new List<string>();
        int start = 0;
        bool inQuotes = false;
        for (int i = 0; i < input.Length; i++)
        {
            char ch = input[i];
            if (ch == '"' && (i == 0 || input[i - 1] != '\\'))
            {
                inQuotes = !inQuotes;
            }
            else if (ch == delimiter && !inQuotes)
            {
                result.Add(input[start..i]);
                start = i + 1;
            }
        }
        result.Add(input[start..]);
        return result;
    }

    public static DateTimeOffset? ParseIsoDate(string raw, bool endOfDayIfDateOnly)
    {
        string s = raw.Trim();
        if (string.IsNullOrEmpty(s))
            return null;

        if (s.Length <= 10 && DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
        {
            var dt = endOfDayIfDateOnly
                ? d.ToDateTime(new TimeOnly(23, 59, 59, 999), DateTimeKind.Utc)
                : d.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            return new DateTimeOffset(dt, TimeSpan.Zero);
        }

        return DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto)
            ? dto
            : null;
    }

    public static DateTimeOffset? CombineDateAndTime(string dateRaw, string timeRaw, bool allDay, DateTimeOffset? fallback = null)
    {
        string d = dateRaw.Trim();
        if (string.IsNullOrEmpty(d))
            return fallback;

        if (!DateOnly.TryParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return ParseIsoDate(d, endOfDayIfDateOnly: false) ?? fallback;

        if (allDay || string.IsNullOrWhiteSpace(timeRaw))
            return new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), TimeSpan.Zero);

        return TimeOnly.TryParseExact(timeRaw.Trim(), ["HH:mm", "H:mm", "HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? new DateTimeOffset(date.ToDateTime(time, DateTimeKind.Utc), TimeSpan.Zero)
            : new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), TimeSpan.Zero);
    }

    public static string ExtractDomain(string email)
    {
        int at = email.LastIndexOf('@');
        return at < 0 || at >= email.Length - 1 ? string.Empty : email[(at + 1)..].Trim().TrimEnd('>').ToLowerInvariant();
    }

    public static string Truncate(string text, int maxChars, out bool truncated)
    {
        truncated = false;
        if (maxChars > 0 && text.Length > maxChars)
        {
            truncated = true;
            return string.Concat(text.AsSpan(0, maxChars), "\n...[truncated]");
        }
        return text;
    }

    public static string QuotePlainReply(MessageRecord msg)
    {
        string[] lines = msg.BodyText.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        string quoted = string.Join('\n', lines.Select(l => "> " + l));
        return $"\n\nOn {msg.Date:R}, {msg.From.Formatted} wrote:\n{quoted}";
    }

    public static JsonObject EmailAddrToJson(EmailAddress a) => new()
    {
        ["name"] = a.Name,
        ["email"] = a.Email,
        ["formatted"] = a.Formatted
    };

    public static JsonArray EmailListToJson(IEnumerable<EmailAddress> list)
    {
        var arr = new JsonArray();
        foreach (var a in list)
            arr.Add((JsonNode)EmailAddrToJson(a));
        return arr;
    }

    public static JsonArray StringListToJson(IEnumerable<string> list)
    {
        var arr = new JsonArray();
        foreach (string s in list)
            arr.Add((JsonNode?)s);
        return arr;
    }

    public static JsonObject MailboxToJson(MailboxRecord mb) => new()
    {
        ["id"] = mb.Id,
        ["account_id"] = mb.AccountId,
        ["name"] = mb.Name,
        ["parent_id"] = mb.ParentId,
        ["role"] = mb.Role,
        ["total_count"] = mb.TotalCount,
        ["unread_count"] = mb.UnreadCount,
        ["sort_order"] = mb.SortOrder,
        ["is_subscribed"] = mb.IsSubscribed
    };

    public static JsonObject ThreadToJson(ThreadRecord tr) => new()
    {
        ["id"] = tr.Id,
        ["account_id"] = tr.AccountId,
        ["subject"] = tr.Subject,
        ["snippet"] = tr.Snippet,
        ["message_count"] = tr.MessageCount,
        ["unread_count"] = tr.UnreadCount,
        ["is_unread"] = tr.UnreadCount > 0,
        ["is_starred"] = tr.IsStarred,
        ["has_attachments"] = tr.HasAttachments,
        ["last_message_at"] = tr.LastMessageAt.ToUniversalTime().ToString("O"),
        ["labels"] = StringListToJson(tr.Labels)
    };

    public static JsonObject MessageToJson(MessageRecord msg, string format = "text", int maxBodyChars = 50000)
    {
        var atts = new JsonArray();
        foreach (var att in msg.Attachments)
        {
            atts.Add((JsonNode)new JsonObject
            {
                ["id"] = att.Id,
                ["filename"] = att.Filename,
                ["mime_type"] = att.MimeType,
                ["size_bytes"] = att.SizeBytes,
                ["is_inline"] = att.IsInline
            });
        }

        var o = new JsonObject
        {
            ["id"] = msg.Id,
            ["account_id"] = msg.AccountId,
            ["thread_id"] = msg.ThreadId,
            ["from"] = EmailAddrToJson(msg.From),
            ["to"] = EmailListToJson(msg.To),
            ["cc"] = EmailListToJson(msg.Cc),
            ["subject"] = msg.Subject,
            ["snippet"] = msg.Snippet,
            ["date"] = msg.Date.ToUniversalTime().ToString("O"),
            ["is_read"] = msg.IsRead,
            ["is_starred"] = msg.IsStarred,
            ["has_list_unsubscribe"] = msg.HasListUnsubscribe,
            ["auth_results"] = msg.AuthResults,
            ["labels"] = StringListToJson(msg.Labels),
            ["attachments"] = atts,
            ["link_hosts"] = StringListToJson(msg.LinkHosts),
            ["local_scam_score"] = msg.LocalScamScore
        };

        string fmt = format.Trim().ToLowerInvariant();
        string body = Truncate(msg.BodyText, maxBodyChars, out bool truncated);
        if (fmt == "html")
        {
            o["body_html"] = $"<pre>{System.Net.WebUtility.HtmlEncode(body)}</pre>";
        }
        else if (fmt == "both")
        {
            o["body_text"] = body;
            o["body_html"] = $"<pre>{System.Net.WebUtility.HtmlEncode(body)}</pre>";
        }
        else
        {
            o["body_text"] = body;
        }
        if (truncated)
            o["body_truncated"] = true;

        return o;
    }

    public static JsonObject DraftToJson(DraftRecord d)
    {
        var atts = new JsonArray();
        foreach (var att in d.Attachments)
        {
            atts.Add((JsonNode)new JsonObject
            {
                ["id"] = att.Id,
                ["filename"] = att.Filename,
                ["mime_type"] = att.MimeType,
                ["size_bytes"] = att.SizeBytes,
                ["is_inline"] = att.IsInline
            });
        }

        return new JsonObject
        {
            ["id"] = d.Id,
            ["account_id"] = d.AccountId,
            ["identity_id"] = d.IdentityId,
            ["reply_to_message_id"] = d.ReplyToMessageId,
            ["thread_id"] = d.ThreadId,
            ["to"] = EmailListToJson(d.To),
            ["cc"] = EmailListToJson(d.Cc),
            ["bcc"] = EmailListToJson(d.Bcc),
            ["subject"] = d.Subject,
            ["body_text"] = d.BodyText,
            ["body_html"] = d.BodyHtml,
            ["attachments"] = atts,
            ["updated_at"] = d.UpdatedAt.ToUniversalTime().ToString("O"),
            ["scheduled_send_at"] = d.ScheduledSendAt?.ToUniversalTime().ToString("O")
        };
    }

    public static JsonObject CalendarToJson(CalendarRecord c) => new()
    {
        ["id"] = c.Id,
        ["account_id"] = c.AccountId,
        ["name"] = c.Name,
        ["color"] = c.Color,
        ["is_default"] = c.IsDefault,
        ["is_read_only"] = c.IsReadOnly,
        ["is_visible"] = c.IsVisible,
        ["description"] = c.Description
    };

    public static JsonObject EventToJson(CalendarEventRecord ev) => new()
    {
        ["id"] = ev.Id,
        ["calendar_id"] = ev.CalendarId,
        ["title"] = ev.Title,
        ["start"] = ev.Start.ToUniversalTime().ToString("O"),
        ["end"] = ev.End.ToUniversalTime().ToString("O"),
        ["attendees"] = StringListToJson(ev.AttendeeEmails),
        ["is_all_day"] = ev.IsAllDay
    };

    public static JsonObject AddressBookToJson(AddressBookRecord ab) => new()
    {
        ["id"] = ab.Id,
        ["account_id"] = ab.AccountId,
        ["name"] = ab.Name,
        ["is_default"] = ab.IsDefault,
        ["is_read_only"] = ab.IsReadOnly,
        ["description"] = ab.Description
    };

    public static JsonObject ContactToJson(ContactRecord c) => new()
    {
        ["id"] = c.Id,
        ["display_name"] = c.DisplayName,
        ["emails"] = StringListToJson(c.Emails),
        ["primary_email"] = c.Emails.Count > 0 ? c.Emails[0] : string.Empty,
        ["groups"] = StringListToJson(c.Groups)
    };

    public static JsonObject ScamAssessmentToJson(ScamAssessmentRecord a)
    {
        var o = new JsonObject
        {
            ["message_id"] = a.MessageId,
            ["thread_id"] = a.ThreadId,
            ["account_id"] = a.AccountId,
            ["local_score"] = a.LocalScore,
            ["local_flags"] = StringListToJson(a.LocalFlags),
            ["user_verdict"] = a.UserVerdict,
            ["checked_at"] = a.CheckedAt.ToUniversalTime().ToString("O")
        };
        if (a.AiVerdict is { } v)
        {
            o["ai_verdict"] = new JsonObject
            {
                ["verdict"] = v.Verdict,
                ["confidence"] = v.Confidence,
                ["red_flags"] = StringListToJson(v.RedFlags),
                ["summary"] = v.Summary,
                ["model"] = v.Model
            };
        }
        if (a.DomainIntel is { } di)
        {
            o["domain_intel"] = new JsonObject
            {
                ["domain"] = di.Domain,
                ["age_days"] = di.AgeDays,
                ["registrar"] = di.Registrar,
                ["has_mx_record"] = di.HasMxRecord,
                ["has_web_record"] = di.HasWebRecord,
                ["esp_hint"] = di.EspHint
            };
        }
        return o;
    }

    public static JsonObject BlockedEntryToJson(ScamBlockedEntry e) => new()
    {
        ["kind"] = e.Kind,
        ["value"] = e.Value,
        ["reason"] = e.Reason,
        ["created_at"] = e.CreatedAt.ToUniversalTime().ToString("O")
    };

    public static JsonObject AnnotationToJson(AnnotationRecord a)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(a.JsonPayload);
        }
        catch (JsonException)
        {
            parsed = a.JsonPayload;
        }
        return new JsonObject
        {
            ["entity_type"] = a.EntityType,
            ["entity_id"] = a.EntityId,
            ["namespace"] = a.Namespace,
            ["payload"] = parsed,
            ["updated_at"] = a.UpdatedAt.ToUniversalTime().ToString("O")
        };
    }

    public static JsonObject AccountToJson(AccountRecord acc, IReadOnlyList<IdentityRecord> identities)
    {
        var idsArr = new JsonArray();
        foreach (var id in identities)
        {
            idsArr.Add((JsonNode)new JsonObject
            {
                ["id"] = id.Id,
                ["name"] = id.Name,
                ["email"] = id.Email,
                ["reply_to"] = id.ReplyTo,
                ["is_default"] = id.IsDefault,
                ["may_send"] = id.MaySend
            });
        }

        return new JsonObject
        {
            ["id"] = acc.Id,
            ["email"] = acc.Email,
            ["display_name"] = acc.DisplayName,
            ["provider"] = acc.Provider,
            ["enabled"] = acc.Enabled,
            ["last_synced_at"] = acc.LastSyncedAt?.ToUniversalTime().ToString("O"),
            ["last_error"] = acc.LastError,
            ["supports_jmap"] = acc.SupportsJmap,
            ["supports_caldav"] = acc.SupportsCalDav,
            ["supports_carddav"] = acc.SupportsCardDav,
            ["identities"] = idsArr
        };
    }
}
