using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Mailien.Domain;
using Mailien.Scripting.Api;
using Mailien.Specs;

namespace Mailien.Scripting;

public static class DeclarativeRuleEvaluator
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);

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
            var todayLong = now.DayOfWeek.ToString();
            var todayShort = todayLong[..3];
            if (!condition.DaysOfWeek.Any(d =>
                    string.Equals(d, todayLong, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(d, todayShort, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
        }

        if (condition.FromDomains is { Count: > 0 })
        {
            var fromDomain = message.FromDomain;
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

        if (condition.Any is { Count: > 0 } && !condition.Any.Any(c => EvaluateCondition(c, message, sender, domain, now)))
            return false;

        return true;
    }

    public static IReadOnlyDictionary<string, object?> RunRegexExtractors(
        LensSpec lens,
        MessageView message)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var ex in lens.RegexExtractors)
        {
            var source = ex.Source switch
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

            var raw = match.Groups[ex.Group].Value.Trim();
            object parsed = ex.ValueType switch
            {
                "number" when decimal.TryParse(raw.Replace(",", "", StringComparison.Ordinal),
                    NumberStyles.Number, CultureInfo.InvariantCulture, out var num) => num,
                "date" when DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt) => dt,
                _ => raw
            };
            result[ex.Field] = parsed;
        }
        return result;
    }

    private static bool MatchesSimpleQuery(string query, MessageView message, SenderView sender)
    {
        foreach (var rawToken in TokenizeQuery(query))
        {
            var token = rawToken;
            if (token.StartsWith("in:", StringComparison.OrdinalIgnoreCase))
            {
                var scope = Unquote(token[3..]);
                if (string.Equals(scope, "all", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (string.Equals(scope, "starred", StringComparison.OrdinalIgnoreCase))
                {
                    if (!message.IsStarred) return false;
                }
                else if (string.Equals(scope, "unread", StringComparison.OrdinalIgnoreCase))
                {
                    if (message.IsRead) return false;
                }
                else if (!message.Labels.Any(l => string.Equals(l, scope, StringComparison.OrdinalIgnoreCase)))
                {
                    return false;
                }
            }
            else if (token.StartsWith("from:", StringComparison.OrdinalIgnoreCase))
            {
                var val = Unquote(token[5..]);
                if (!message.From.Email.Contains(val, StringComparison.OrdinalIgnoreCase) &&
                    !message.From.Name.Contains(val, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            else if (token.StartsWith("subject:", StringComparison.OrdinalIgnoreCase))
            {
                if (!message.Subject.Contains(Unquote(token[8..]), StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            else if (token.StartsWith("label:", StringComparison.OrdinalIgnoreCase))
            {
                var lbl = Unquote(token[6..]);
                if (!message.Labels.Any(l => string.Equals(l, lbl, StringComparison.OrdinalIgnoreCase)))
                    return false;
            }
            else if (token.Equals("unread:true", StringComparison.OrdinalIgnoreCase) && message.IsRead)
            {
                return false;
            }
            else if (token.Equals("unread:false", StringComparison.OrdinalIgnoreCase) && !message.IsRead)
            {
                return false;
            }
            else if (token.Equals("has:attachment", StringComparison.OrdinalIgnoreCase) && !message.HasAttachments)
            {
                return false;
            }
            else if ((token.Equals("has:unsubscribe", StringComparison.OrdinalIgnoreCase) ||
                      token.Equals("has:unsubscribe:true", StringComparison.OrdinalIgnoreCase)) && !message.HasListUnsubscribe)
            {
                return false;
            }
            else if ((token.Equals("-has:unsubscribe", StringComparison.OrdinalIgnoreCase) ||
                      token.Equals("has:unsubscribe:false", StringComparison.OrdinalIgnoreCase)) && message.HasListUnsubscribe)
            {
                return false;
            }
            else if ((token.Equals("has:userlabels", StringComparison.OrdinalIgnoreCase) ||
                      token.Equals("has:userlabels:true", StringComparison.OrdinalIgnoreCase)) && !UserLabelResolver.HasUserLabels(message.Labels))
            {
                return false;
            }
            else if ((token.Equals("-has:userlabels", StringComparison.OrdinalIgnoreCase) ||
                      token.Equals("has:userlabels:false", StringComparison.OrdinalIgnoreCase)) && UserLabelResolver.HasUserLabels(message.Labels))
            {
                return false;
            }
            else if (token.Equals("sender.in_contacts:true", StringComparison.OrdinalIgnoreCase) && !sender.InContacts)
            {
                return false;
            }
            else if (token.Equals("sender.in_contacts:false", StringComparison.OrdinalIgnoreCase) && sender.InContacts)
            {
                return false;
            }
            else if (!token.Contains(':', StringComparison.Ordinal))
            {
                var term = Unquote(token);
                if (!message.Subject.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                    !message.BodyText.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                    !message.From.Email.Contains(term, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
        }
        return true;
    }

    private static List<string> TokenizeQuery(string input)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < input.Length; i++)
        {
            var ch = input[i];
            if (ch == '"')
            {
                inQuotes = !inQuotes;
                current.Append(ch);
                continue;
            }

            if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }
                continue;
            }

            current.Append(ch);
        }

        if (current.Length > 0)
            tokens.Add(current.ToString());
        return tokens;
    }

    private static string Unquote(string value) =>
        value.Length >= 2 && value[0] == '"' && value[^1] == '"' ? value[1..^1] : value;
}
