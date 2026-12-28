using System.Globalization;
using Lua;
using Mailien.Scripting.Api;

namespace Mailien.Scripting;

static class LuaHostObjects
{
    static readonly LuaFunction ReadOnlyNewIndex = new("readonly_newindex", (ctx, _) =>
        throw new LuaRuntimeException(ctx.State, "Host objects are read-only in Mailien sandbox scripts."));

    public static LuaTable BuildEmailAddress(EmailAddressView view) =>
        MakeReadOnly(new LuaTable(0, 3)
        {
            ["Name"] = view.Name,
            ["Email"] = view.Email,
            ["Domain"] = view.Domain
        });

    public static LuaTable BuildAttachment(AttachmentView view) =>
        MakeReadOnly(new LuaTable(0, 4)
        {
            ["Filename"] = view.Filename,
            ["MimeType"] = view.MimeType,
            ["SizeBytes"] = view.SizeBytes,
            ["Ext"] = view.Ext
        });

    public static LuaTable BuildMessage(MessageView view)
    {
        var backing = new LuaTable(0, 22)
        {
            ["Id"] = view.Id,
            ["ThreadId"] = view.ThreadId,
            ["Subject"] = view.Subject,
            ["BodyText"] = view.BodyText,
            ["Text"] = view.Text,
            ["Snippet"] = view.Snippet,
            ["From"] = BuildEmailAddress(view.From),
            ["FromDomain"] = view.FromDomain,
            ["IsRead"] = view.IsRead,
            ["IsStarred"] = view.IsStarred,
            ["HasListUnsubscribe"] = view.HasListUnsubscribe,
            ["AuthResults"] = view.AuthResults,
            ["HasAttachments"] = view.HasAttachments,
            ["HasUserLabels"] = view.HasUserLabels,
            ["LocalScamScore"] = view.LocalScamScore,
            ["Labels"] = LuaValueConverter.ToStringArrayTable(view.Labels),
            ["Attachments"] = LuaValueConverter.ToAttachmentArrayTable(view.Attachments),
            ["To"] = LuaValueConverter.ToAddressArrayTable(view.To),
            ["Cc"] = LuaValueConverter.ToAddressArrayTable(view.Cc),
            ["LinkHosts"] = LuaValueConverter.ToStringArrayTable(view.LinkHosts),
            ["SubjectContains"] = new LuaFunction("Message.SubjectContains", (ctx, _) =>
            {
                string text = ctx.HasArgument(0) ? ctx.GetArgument<string>(0) : string.Empty;
                bool matched = !string.IsNullOrEmpty(text) && view.Subject.Contains(text, StringComparison.OrdinalIgnoreCase);
                return new(ctx.Return(matched));
            }),
            ["BodyContains"] = new LuaFunction("Message.BodyContains", (ctx, _) =>
            {
                string text = ctx.HasArgument(0) ? ctx.GetArgument<string>(0) : string.Empty;
                bool matched = !string.IsNullOrEmpty(text) && view.BodyText.Contains(text, StringComparison.OrdinalIgnoreCase);
                return new(ctx.Return(matched));
            }),
            ["HasLabel"] = new LuaFunction("Message.HasLabel", (ctx, _) =>
            {
                string label = ctx.HasArgument(0) ? ctx.GetArgument<string>(0) : string.Empty;
                bool matched = !string.IsNullOrEmpty(label) && view.Labels.Any(l => string.Equals(l, label, StringComparison.OrdinalIgnoreCase));
                return new(ctx.Return(matched));
            }),
            ["HasAttachmentExt"] = new LuaFunction("Message.HasAttachmentExt", (ctx, _) =>
            {
                string ext = ctx.HasArgument(0) ? ctx.GetArgument<string>(0) : string.Empty;
                if (string.IsNullOrWhiteSpace(ext))
                    return new(ctx.Return(false));
                string normalized = ext.StartsWith('.') ? ext : "." + ext;
                bool matched = view.Attachments.Any(a => string.Equals(a.Ext, normalized, StringComparison.OrdinalIgnoreCase));
                return new(ctx.Return(matched));
            })
        };

        return MakeReadOnly(backing);
    }

    public static LuaTable BuildThread(ThreadView view) =>
        MakeReadOnly(new LuaTable(0, 7)
        {
            ["Id"] = view.Id,
            ["Subject"] = view.Subject,
            ["MessageCount"] = view.MessageCount,
            ["UnreadCount"] = view.UnreadCount,
            ["IsStarred"] = view.IsStarred,
            ["HasUserLabels"] = view.HasUserLabels,
            ["Labels"] = LuaValueConverter.ToStringArrayTable(view.Labels)
        });

    public static LuaTable BuildSender(SenderView view) =>
        MakeReadOnly(new LuaTable(0, 7)
        {
            ["Email"] = view.Email,
            ["DisplayName"] = view.DisplayName,
            ["Domain"] = view.Domain,
            ["InContacts"] = view.InContacts,
            ["HasSentReplyTo"] = view.HasSentReplyTo,
            ["Groups"] = LuaValueConverter.ToStringArrayTable(view.Groups),
            ["InGroup"] = new LuaFunction("Sender.InGroup", (ctx, _) =>
            {
                string group = ctx.HasArgument(0) ? ctx.GetArgument<string>(0) : string.Empty;
                return new(ctx.Return(view.InGroup(group)));
            })
        });

    public static LuaTable BuildDomainIntel(DomainIntelView view) =>
        MakeReadOnly(new LuaTable(0, 6)
        {
            ["Domain"] = view.Domain,
            ["AgeDays"] = view.AgeDays,
            ["Registrar"] = view.Registrar,
            ["HasMxRecord"] = view.HasMxRecord,
            ["HasWebRecord"] = view.HasWebRecord,
            ["EspHint"] = view.EspHint
        });

    public static LuaTable BuildCalendar(CalendarView view) =>
        MakeReadOnly(new LuaTable(0, 3)
        {
            ["HasMeetingWith"] = new LuaFunction("Calendar.HasMeetingWith", (ctx, _) =>
            {
                string email = ctx.GetArgument<string>(0);
                double days = ctx.GetArgument<double>(1);
                bool matched = double.IsFinite(days) && days > 0 && view.HasMeetingWith(email, TimeSpan.FromDays(days));
                return new(ctx.Return(matched));
            }),
            ["HasMeetingWithinHours"] = new LuaFunction("Calendar.HasMeetingWithinHours", (ctx, _) =>
            {
                string email = ctx.GetArgument<string>(0);
                double hours = ctx.GetArgument<double>(1);
                bool matched = double.IsFinite(hours) && hours > 0 && view.HasMeetingWith(email, TimeSpan.FromHours(hours));
                return new(ctx.Return(matched));
            }),
            ["UpcomingCount"] = new LuaFunction("Calendar.UpcomingCount", (ctx, _) =>
            {
                double days = ctx.GetArgument<double>(0);
                int count = double.IsFinite(days) && days > 0 ? view.UpcomingCount(TimeSpan.FromDays(days)) : 0;
                return new(ctx.Return(count));
            })
        });

    public static LuaTable BuildUser(UserView view) =>
        MakeReadOnly(new LuaTable(0, 2)
        {
            ["Email"] = view.Email,
            ["DisplayName"] = view.DisplayName
        });

    public static LuaTable BuildDateTime(DateTimeOffset value) =>
        MakeReadOnly(new LuaTable(0, 11)
        {
            ["Year"] = value.Year,
            ["Month"] = value.Month,
            ["Day"] = value.Day,
            ["Hour"] = value.Hour,
            ["Minute"] = value.Minute,
            ["Second"] = value.Second,
            ["DayOfWeek"] = value.DayOfWeek.ToString(),
            ["UnixSeconds"] = value.ToUnixTimeSeconds(),
            ["IsoString"] = value.ToString("O", CultureInfo.InvariantCulture),
            ["AddDays"] = new LuaFunction("DateTime.AddDays", (ctx, _) =>
                new(ctx.Return(BuildDateTime(value.AddDays(ctx.GetArgument<double>(0)))))),
            ["AddHours"] = new LuaFunction("DateTime.AddHours", (ctx, _) =>
                new(ctx.Return(BuildDateTime(value.AddHours(ctx.GetArgument<double>(0))))))
        });

    public static LuaTable BuildRegex() =>
        MakeReadOnly(new LuaTable(0, 4)
        {
            ["IsMatch"] = new LuaFunction("Regex.IsMatch", (ctx, _) =>
            {
                string input = ctx.GetArgument<string>(0);
                string pattern = ctx.GetArgument<string>(1);
                return new(ctx.Return(SafeRegexHelper.Instance.IsMatch(input, pattern)));
            }),
            ["MatchGroup"] = new LuaFunction("Regex.MatchGroup", (ctx, _) =>
            {
                string input = ctx.GetArgument<string>(0);
                string pattern = ctx.GetArgument<string>(1);
                int group = ctx.HasArgument(2) && ctx.GetArgument(2).Type == LuaValueType.Number
                    ? (int)Math.Truncate(ctx.GetArgument<double>(2))
                    : 1;
                return new(ctx.Return(SafeRegexHelper.Instance.MatchGroup(input, pattern, group)));
            }),
            ["Matches"] = new LuaFunction("Regex.Matches", (ctx, _) =>
            {
                string input = ctx.GetArgument<string>(0);
                string pattern = ctx.GetArgument<string>(1);
                return new(ctx.Return(LuaValueConverter.ToStringArrayTable(SafeRegexHelper.Instance.Matches(input, pattern))));
            }),
            ["Replace"] = new LuaFunction("Regex.Replace", (ctx, _) =>
            {
                string input = ctx.GetArgument<string>(0);
                string pattern = ctx.GetArgument<string>(1);
                string replacement = ctx.GetArgument<string>(2);
                return new(ctx.Return(SafeRegexHelper.Instance.Replace(input, pattern, replacement)));
            })
        });

    public static LuaTable BuildActionBuilder(ActionBuilder builder)
    {
        LuaTable? self = null;
        LuaTable Chain() => self!;

        self = MakeReadOnly(new LuaTable(0, 15)
        {
            ["AddLabel"] = new LuaFunction("Actions.AddLabel", (ctx, ct) =>
            {
                _ = builder.AddLabel(ctx.GetArgument<string>(0));
                return new(ctx.Return(Chain()));
            }),
            ["RemoveLabel"] = new LuaFunction("Actions.RemoveLabel", (ctx, ct) =>
            {
                _ = builder.RemoveLabel(ctx.GetArgument<string>(0));
                return new(ctx.Return(Chain()));
            }),
            ["ClassifyLabels"] = new LuaFunction("Actions.ClassifyLabels", (ctx, ct) =>
            {
                string? model = ctx.HasArgument(0) && ctx.GetArgument(0).Type == LuaValueType.String ? ctx.GetArgument<string>(0) : null;
                double? threshold = ctx.HasArgument(1) && ctx.GetArgument(1).Type == LuaValueType.Number ? ctx.GetArgument<double>(1) : null;
                bool fallback = !ctx.HasArgument(2) || ctx.GetArgument(2).Type == LuaValueType.Nil || ctx.GetArgument(2).ToBoolean();
                bool onlyExisting = !ctx.HasArgument(3) || ctx.GetArgument(3).Type == LuaValueType.Nil || ctx.GetArgument(3).ToBoolean();
                bool keep = !ctx.HasArgument(4) || ctx.GetArgument(4).Type == LuaValueType.Nil || ctx.GetArgument(4).ToBoolean();
                _ = builder.ClassifyLabels(model, threshold, fallback, onlyExisting, keep);
                return new(ctx.Return(Chain()));
            }),
            ["Archive"] = new LuaFunction("Actions.Archive", (ctx, ct) =>
            {
                _ = builder.Archive();
                return new(ctx.Return(Chain()));
            }),
            ["Trash"] = new LuaFunction("Actions.Trash", (ctx, ct) =>
            {
                _ = builder.Trash();
                return new(ctx.Return(Chain()));
            }),
            ["Star"] = new LuaFunction("Actions.Star", (ctx, ct) =>
            {
                _ = builder.Star();
                return new(ctx.Return(Chain()));
            }),
            ["MarkRead"] = new LuaFunction("Actions.MarkRead", (ctx, ct) =>
            {
                _ = builder.MarkRead();
                return new(ctx.Return(Chain()));
            }),
            ["MarkUnread"] = new LuaFunction("Actions.MarkUnread", (ctx, ct) =>
            {
                _ = builder.MarkUnread();
                return new(ctx.Return(Chain()));
            }),
            ["Snooze"] = new LuaFunction("Actions.Snooze", (ctx, ct) =>
            {
                var arg = ctx.GetArgument(0);
                string? iso = null;
                if (arg.Type == LuaValueType.String)
                {
                    iso = arg.Read<string>();
                }
                else if (arg.TryRead<LuaTable>(out var dtTable) && LuaValueConverter.TryGetIsoString(dtTable, out string? foundIso))
                {
                    iso = foundIso;
                }

                if (string.IsNullOrWhiteSpace(iso) ||
                    !DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
                {
                    throw new LuaRuntimeException(ctx.State, "Snooze expects a Now/DateTime object or an ISO-8601 date string.");
                }

                _ = builder.Snooze(dto);
                return new(ctx.Return(Chain()));
            }),
            ["Notify"] = new LuaFunction("Actions.Notify", (ctx, ct) =>
            {
                string? title = ctx.HasArgument(0) ? LuaValueConverter.ToOptionalString(ctx.GetArgument(0)) : null;
                string? body = ctx.HasArgument(1) ? LuaValueConverter.ToOptionalString(ctx.GetArgument(1)) : null;
                _ = builder.Notify(title, body);
                return new(ctx.Return(Chain()));
            }),
            ["NotifyUrgent"] = new LuaFunction("Actions.NotifyUrgent", (ctx, ct) =>
            {
                string? title = ctx.HasArgument(0) ? LuaValueConverter.ToOptionalString(ctx.GetArgument(0)) : null;
                string? body = ctx.HasArgument(1) ? LuaValueConverter.ToOptionalString(ctx.GetArgument(1)) : null;
                _ = builder.NotifyUrgent(title, body);
                return new(ctx.Return(Chain()));
            }),
            ["SuppressNotification"] = new LuaFunction("Actions.SuppressNotification", (ctx, ct) =>
            {
                _ = builder.SuppressNotification();
                return new(ctx.Return(Chain()));
            }),
            ["AddScamScore"] = new LuaFunction("Actions.AddScamScore", (ctx, ct) =>
            {
                int points = (int)Math.Truncate(ctx.GetArgument<double>(0));
                string reason = ctx.GetArgument<string>(1);
                _ = builder.AddScamScore(points, reason);
                return new(ctx.Return(Chain()));
            }),
            ["EscalateToAi"] = new LuaFunction("Actions.EscalateToAi", (ctx, ct) =>
            {
                _ = builder.EscalateToAi();
                return new(ctx.Return(Chain()));
            }),
            ["EmitWebhook"] = new LuaFunction("Actions.EmitWebhook", (ctx, ct) =>
            {
                string name = ctx.GetArgument<string>(0);
                object? payload = ctx.HasArgument(1) ? LuaValueConverter.ToClrObject(ctx.GetArgument(1)) : null;
                _ = builder.EmitWebhook(name, payload);
                return new(ctx.Return(Chain()));
            })
        });

        return self;
    }

    public static LuaTable BuildExtractBuilder(ExtractBuilder builder)
    {
        LuaTable? self = null;
        LuaTable Chain() => self!;

        self = MakeReadOnly(new LuaTable(0, 1)
        {
            ["Set"] = new LuaFunction("Extract.Set", (ctx, ct) =>
            {
                string key = ctx.GetArgument<string>(0);
                object? val = ctx.HasArgument(1) ? LuaValueConverter.ToClrObject(ctx.GetArgument(1)) : null;
                _ = builder.Set(key, val);
                return new(ctx.Return(Chain()));
            })
        });

        return self;
    }

    static LuaTable MakeReadOnly(LuaTable backing)
    {
        var proxy = new LuaTable(0, 0)
        {
            Metatable = new LuaTable(0, 3)
            {
                ["__index"] = backing,
                ["__newindex"] = ReadOnlyNewIndex,
                ["__metatable"] = false
            }
        };
        return proxy;
    }
}

static class LuaValueConverter
{
    const int MaxConversionDepth = 16;

    public static LuaTable ToStringArrayTable(IReadOnlyList<string> items)
    {
        var table = new LuaTable(items.Count, 0);
        for (int i = 0; i < items.Count; i++)
            table[i + 1] = items[i];
        return table;
    }

    public static LuaTable ToAttachmentArrayTable(IReadOnlyList<AttachmentView> items)
    {
        var table = new LuaTable(items.Count, 0);
        for (int i = 0; i < items.Count; i++)
            table[i + 1] = LuaHostObjects.BuildAttachment(items[i]);
        return table;
    }

    public static LuaTable ToAddressArrayTable(IReadOnlyList<EmailAddressView> items)
    {
        var table = new LuaTable(items.Count, 0);
        for (int i = 0; i < items.Count; i++)
            table[i + 1] = LuaHostObjects.BuildEmailAddress(items[i]);
        return table;
    }

    public static string? ToOptionalString(LuaValue value) =>
        value.Type switch
        {
            LuaValueType.Nil => null,
            LuaValueType.String => value.Read<string>(),
            _ => value.ToString()
        };

    public static object? ToClrObject(LuaValue value, int depth = 0)
    {
        if (depth > MaxConversionDepth)
            return null;

        switch (value.Type)
        {
            case LuaValueType.Nil:
                return null;
            case LuaValueType.Boolean:
                return value.Read<bool>();
            case LuaValueType.String:
                return value.Read<string>();
            case LuaValueType.Number:
                double n = value.Read<double>();
                if (double.IsFinite(n) && n == Math.Truncate(n) && n is >= int.MinValue and <= int.MaxValue)
                    return (int)n;
                return n;
            case LuaValueType.Table:
                return ConvertTable(value.Read<LuaTable>(), depth + 1);
            case LuaValueType.Function:
            case LuaValueType.Thread:
            case LuaValueType.UserData:
            case LuaValueType.LightUserData:
            default:
                return value.ToString();
        }
    }

    public static bool TryGetIsoString(LuaTable table, out string? iso)
    {
        if (table.TryGetValue("IsoString", out var val) && val.Type == LuaValueType.String)
        {
            iso = val.Read<string>();
            return true;
        }
        if (table.Metatable is { } mt &&
            mt.TryGetValue("__index", out var indexVal) &&
            indexVal.TryRead<LuaTable>(out var backing) &&
            backing.TryGetValue("IsoString", out var bVal) &&
            bVal.Type == LuaValueType.String)
        {
            iso = bVal.Read<string>();
            return true;
        }
        iso = null;
        return false;
    }

    static object ConvertTable(LuaTable table, int depth)
    {
        if (TryGetIsoString(table, out string? isoVal) &&
            DateTimeOffset.TryParse(isoVal, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
        {
            return dto;
        }

        if (table.ArrayLength == 0 &&
            table.HashMapCount == 0 &&
            table.Metatable is { } mt &&
            mt.TryGetValue("__index", out var indexVal) &&
            indexVal.TryRead<LuaTable>(out var backing))
        {
            table = backing;
        }

        int arrayLen = table.ArrayLength;
        int hashCount = table.HashMapCount;

        if (hashCount == 0 && arrayLen > 0)
        {
            var list = new List<object?>(arrayLen);
            for (int i = 1; i <= arrayLen; i++)
                list.Add(ToClrObject(table[i], depth));
            return list;
        }

        var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var kv in table)
        {
            string key = kv.Key.Type switch
            {
                LuaValueType.String => kv.Key.Read<string>(),
                LuaValueType.Number => ToIntOrDoubleString(kv.Key.Read<double>()),
                _ => kv.Key.ToString()
            };
            dict[key] = ToClrObject(kv.Value, depth);
        }
        return dict;
    }

    static string ToIntOrDoubleString(double number) =>
        double.IsFinite(number) && number == Math.Truncate(number) && number is >= int.MinValue and <= int.MaxValue
            ? ((int)number).ToString(CultureInfo.InvariantCulture)
            : number.ToString(CultureInfo.InvariantCulture);
}
