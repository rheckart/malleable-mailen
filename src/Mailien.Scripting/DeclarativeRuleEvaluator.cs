using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Mailien.Domain;
using Mailien.Scripting.Api;
using Mailien.Specs;

namespace Mailien.Scripting;

public static class DeclarativeRuleEvaluator
{
    static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);

    static readonly FrozenDictionary<string, Func<MessageView, SenderView, bool>> StaticFlagPredicates =
        new Dictionary<string, Func<MessageView, SenderView, bool>>(StringComparer.OrdinalIgnoreCase)
        {
            ["unread:true"] = static (m, _) => !m.IsRead,
            ["unread:false"] = static (m, _) => m.IsRead,
            ["has:attachment"] = static (m, _) => m.HasAttachments,
            ["has:unsubscribe"] = static (m, _) => m.HasListUnsubscribe,
            ["has:unsubscribe:true"] = static (m, _) => m.HasListUnsubscribe,
            ["-has:unsubscribe"] = static (m, _) => !m.HasListUnsubscribe,
            ["has:unsubscribe:false"] = static (m, _) => !m.HasListUnsubscribe,
            ["has:userlabels"] = static (m, _) => UserLabelResolver.HasUserLabels(m.Labels),
            ["has:userlabels:true"] = static (m, _) => UserLabelResolver.HasUserLabels(m.Labels),
            ["-has:userlabels"] = static (m, _) => !UserLabelResolver.HasUserLabels(m.Labels),
            ["has:userlabels:false"] = static (m, _) => !UserLabelResolver.HasUserLabels(m.Labels),
            ["sender.in_contacts:true"] = static (_, s) => s.InContacts,
            ["sender.in_contacts:false"] = static (_, s) => !s.InContacts
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    public static bool EvaluateCondition(
        RuleConditionSpec condition,
        MessageView message,
        SenderView sender,
        DomainIntelView domain,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(condition);

        if (!string.IsNullOrWhiteSpace(condition.After) &&
            TimeOnly.TryParseExact(condition.After.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var after))
        {
            if (TimeOnly.FromDateTime(now.DateTime) < after)
                return false;
        }

        if (!string.IsNullOrWhiteSpace(condition.Before) &&
            TimeOnly.TryParseExact(condition.Before.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var before))
        {
            if (TimeOnly.FromDateTime(now.DateTime) >= before)
                return false;
        }

        if (condition.DaysOfWeek is { Count: > 0 })
        {
            string todayLong = now.DayOfWeek.ToString();
            string todayShort = todayLong[..3];
            if (!condition.DaysOfWeek.Any(d =>
                    string.Equals(d, todayLong, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(d, todayShort, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
        }

        if (condition.FromDomains is { Count: > 0 })
        {
            string fromDomain = message.FromDomain;
            if (!condition.FromDomains.Any(d =>
                    string.Equals(fromDomain, d, StringComparison.OrdinalIgnoreCase) ||
                    fromDomain.EndsWith("." + d.TrimStart('.'), StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
        }

        if (condition.SubjectContains is { Count: > 0 })
        {
            if (!condition.SubjectContains.Any(term =>
                    message.Subject.Contains(term, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
        }

        if (condition.HasAttachmentExts is { Count: > 0 })
        {
            if (!message.Attachments.Any(a =>
                    condition.HasAttachmentExts.Any(ext =>
                        string.Equals(a.Ext, ext.StartsWith('.') ? ext : "." + ext, StringComparison.OrdinalIgnoreCase))))
            {
                return false;
            }
        }

        if (condition.SenderInContacts is { } reqInContacts && sender.InContacts != reqInContacts)
            return false;

        if (condition.HasListUnsubscribe is { } reqUnsub && message.HasListUnsubscribe != reqUnsub)
            return false;

        if (condition.HasUserLabels is { } reqUserLabels && UserLabelResolver.HasUserLabels(message.Labels) != reqUserLabels)
            return false;

        if (condition.DomainAgeDaysLessThan is { } maxAge)
        {
            if (domain.AgeDays < 0 || domain.AgeDays >= maxAge)
                return false;
        }

        if (condition.ScamScoreAtLeast is { } minScore && message.LocalScamScore < minScore)
            return false;

        if (!string.IsNullOrWhiteSpace(condition.Query) && !MatchesSimpleQuery(condition.Query, message, sender))
            return false;

        if (condition.Not is not null && EvaluateCondition(condition.Not, message, sender, domain, now))
            return false;

        if (condition.All is { Count: > 0 } && !condition.All.All(c => EvaluateCondition(c, message, sender, domain, now)))
            return false;

        return condition.Any is not
        { Count: > 0 } || condition.Any.Any(c => EvaluateCondition(c, message, sender, domain, now));
    }

    public static IReadOnlyDictionary<string, object?> RunRegexExtractors(
        LensSpec lens,
        MessageView message)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var ex in lens.RegexExtractors)
        {
            string source = ex.Source switch
            {
                "subject" => message.Subject,
                "from" => $"{message.From.Name} <{message.From.Email}>",
                _ => message.BodyText
            };

            var match = Regex.Match(
                source ?? string.Empty,
                ex.Pattern,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                RegexTimeout);

            if (!match.Success || ex.Group < 0 || ex.Group >= match.Groups.Count)
                continue;

            string raw = match.Groups[ex.Group].Value.Trim();
            object parsed = ex.ValueType switch
            {
                "number" when decimal.TryParse(raw.Replace(",", "", StringComparison.Ordinal),
                    NumberStyles.Number, CultureInfo.InvariantCulture, out decimal num) => num,
                "date" when DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt) => dt,
                _ => raw
            };
            result[ex.Field] = parsed;
        }
        return result;
    }

    static bool MatchesSimpleQuery(string query, MessageView message, SenderView sender) =>
        TokenizeQuery(query).All(token => MatchesToken(token, message, sender));

    static bool MatchesToken(string token, MessageView message, SenderView sender)
    {
        if (StaticFlagPredicates.TryGetValue(token, out var predicate))
            return predicate(message, sender);

        int colon = token.IndexOf(':', StringComparison.Ordinal);
        if (colon < 0)
            return MatchesFreeText(message, Unquote(token));

        string key = token[..colon].ToLowerInvariant();
        string val = Unquote(token[(colon + 1)..]);
        return key switch
        {
            "in" => MatchesInScope(message, val),
            "from" => MatchesFrom(message, val),
            "subject" => message.Subject.Contains(val, StringComparison.OrdinalIgnoreCase),
            "label" => HasLabel(message, val),
            _ => true
        };
    }

    static bool MatchesInScope(MessageView message, string scope) =>
        scope.ToLowerInvariant() switch
        {
            "all" => true,
            "starred" => message.IsStarred,
            "unread" => !message.IsRead,
            _ => HasLabel(message, scope)
        };

    static bool MatchesFrom(MessageView message, string value) =>
        message.From.Email.Contains(value, StringComparison.OrdinalIgnoreCase)
        || message.From.Name.Contains(value, StringComparison.OrdinalIgnoreCase);

    static bool MatchesFreeText(MessageView message, string term) =>
        message.Subject.Contains(term, StringComparison.OrdinalIgnoreCase)
        || message.BodyText.Contains(term, StringComparison.OrdinalIgnoreCase)
        || message.From.Email.Contains(term, StringComparison.OrdinalIgnoreCase);

    static bool HasLabel(MessageView message, string label) =>
        message.Labels.Any(l => string.Equals(l, label, StringComparison.OrdinalIgnoreCase));

    static List<string> TokenizeQuery(string input)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < input.Length; i++)
        {
            char ch = input[i];
            if (ch == '"')
            {
                inQuotes = !inQuotes;
                _ = current.Append(ch);
                continue;
            }

            if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    _ = current.Clear();
                }
                continue;
            }

            _ = current.Append(ch);
        }

        if (current.Length > 0)
            tokens.Add(current.ToString());
        return tokens;
    }

    static string Unquote(string value) =>
        value.Length >= 2 && value[0] == '"' && value[^1] == '"' ? value[1..^1] : value;
}
