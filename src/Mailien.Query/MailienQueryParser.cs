using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Mailien.Query;

public static partial class MailienQueryParser
{
    [GeneratedRegex(@"^[a-zA-Z0-9_.-]+$", RegexOptions.CultureInvariant)]
    public static partial Regex SafeIdentifierRegex();

    public static bool IsSafeIdentifier(string? identifier) =>
        !string.IsNullOrEmpty(identifier)
        && identifier.Length <= 128
        && SafeIdentifierRegex().IsMatch(identifier)
        && !identifier.Contains("..", StringComparison.Ordinal)
        && !identifier.StartsWith('.')
        && !identifier.EndsWith('.');

    public static ParsedQuery Parse(string? rawQuery)
    {
        var parsed = new ParsedQuery();
        if (string.IsNullOrWhiteSpace(rawQuery))
            return parsed;

        foreach (var token in Tokenize(rawQuery))
        {
            if (token.Length == 0)
                continue;

            var colonIdx = token.IndexOf(':');
            if (colonIdx <= 0)
            {
                parsed.FreeTextTerms.Add(token);
                continue;
            }

            var rawKey = token[..colonIdx];
            var key = rawKey.ToLowerInvariant();
            var value = Unquote(token[(colonIdx + 1)..]);

            if (key == "in")
            {
                if (value.Length > 0)
                    parsed.Scopes.Add(value.ToLowerInvariant());
                continue;
            }

            if (key == "unread")
            {
                if (TryParseBool(value, out var b)) parsed.Unread = b;
                else parsed.ForceNoMatch = true;
                continue;
            }

            if (key == "starred")
            {
                if (TryParseBool(value, out var b)) parsed.Starred = b;
                else parsed.ForceNoMatch = true;
                continue;
            }

            if (key == "from")
            {
                if (value.Length > 0)
                    parsed.FromTerms.Add(value);
                continue;
            }

            if (key == "subject")
            {
                if (value.Length > 0)
                    parsed.SubjectTerms.Add(value);
                continue;
            }

            if (key == "label")
            {
                if (value.Length > 0)
                    parsed.Labels.Add(value);
                continue;
            }

            if (key == "has" || key == "-has")
            {
                var negated = key == "-has";
                var lowerVal = value.ToLowerInvariant();
                if (lowerVal is "attachment" or "attachments")
                {
                    if (!negated)
                        parsed.HasAttachment = true;
                }
                else if (lowerVal == "unsubscribe")
                {
                    parsed.HasUnsubscribe = !negated;
                }
                else if (lowerVal.StartsWith("unsubscribe:", StringComparison.Ordinal))
                {
                    if (TryParseBool(lowerVal["unsubscribe:".Length..], out var b))
                        parsed.HasUnsubscribe = negated ? !b : b;
                    else
                        parsed.ForceNoMatch = true;
                }
                else if (lowerVal is "userlabels" or "user_labels")
                {
                    parsed.HasUserLabels = !negated;
                }
                else if (lowerVal.StartsWith("userlabels:", StringComparison.Ordinal) ||
                         lowerVal.StartsWith("user_labels:", StringComparison.Ordinal))
                {
                    var boolPart = lowerVal.Substring(lowerVal.IndexOf(':') + 1);
                    if (TryParseBool(boolPart, out var b))
                        parsed.HasUserLabels = negated ? !b : b;
                    else
                        parsed.ForceNoMatch = true;
                }
                else if (!negated && lowerVal.StartsWith("annotation.", StringComparison.Ordinal))
                {
                    var ns = value["annotation.".Length..];
                    if (IsSafeIdentifier(ns))
                        parsed.HasAnnotationNamespaces.Add(ns);
                    else
                        parsed.ForceNoMatch = true;
                }
                else
                {
                    parsed.FreeTextTerms.Add(token);
                }
                continue;
            }

            if (key == "sender.in_contacts")
            {
                if (TryParseBool(value, out var b)) parsed.SenderInContacts = b;
                else parsed.ForceNoMatch = true;
                continue;
            }

            if (key == "domain.age_days")
            {
                if (TryParseNumericComparison(value, out var cmp))
                    parsed.DomainAgeDays.Add(cmp);
                else
                    parsed.ForceNoMatch = true;
                continue;
            }

            if (key == "scam.score")
            {
                if (TryParseNumericComparison(value, out var cmp))
                    parsed.ScamScores.Add(cmp);
                else
                    parsed.ForceNoMatch = true;
                continue;
            }

            if (key == "sort")
            {
                var lowerVal = value.ToLowerInvariant();
                if (lowerVal == "date_asc")
                    parsed.Sort = QuerySortOrder.DateAsc;
                else if (lowerVal == "date_desc")
                    parsed.Sort = QuerySortOrder.DateDesc;
                else
                    parsed.ForceNoMatch = true;
                continue;
            }

            if (rawKey.StartsWith("annotation.", StringComparison.OrdinalIgnoreCase))
            {
                var rest = rawKey["annotation.".Length..];
                var lastDot = rest.LastIndexOf('.');
                if (lastDot <= 0 || lastDot >= rest.Length - 1)
                {
                    parsed.ForceNoMatch = true;
                    continue;
                }

                var ns = rest[..lastDot];
                var field = rest[(lastDot + 1)..];
                if (!IsSafeIdentifier(ns) || !IsSafeIdentifier(field))
                {
                    parsed.ForceNoMatch = true;
                    continue;
                }

                var (op, opVal) = ParseComparisonOperator(value);
                parsed.AnnotationFields.Add(new AnnotationFieldPredicate(ns, field, op, opVal));
                continue;
            }

            // Unknown key: treat safely as literal free-text search term.
            parsed.FreeTextTerms.Add(token);
        }

        return parsed;
    }

    public static (CompareOp Op, string Value) ParseComparisonOperator(string raw)
    {
        if (raw.StartsWith("<=", StringComparison.Ordinal))
            return (CompareOp.Lte, raw[2..]);
        if (raw.StartsWith(">=", StringComparison.Ordinal))
            return (CompareOp.Gte, raw[2..]);
        if (raw.StartsWith("!=", StringComparison.Ordinal))
            return (CompareOp.Neq, raw[2..]);
        if (raw.StartsWith('<'))
            return (CompareOp.Lt, raw[1..]);
        if (raw.StartsWith('>'))
            return (CompareOp.Gt, raw[1..]);
        if (raw.StartsWith('='))
            return (CompareOp.Eq, raw[1..]);
        return (CompareOp.Eq, raw);
    }

    private static bool TryParseNumericComparison(string raw, out NumericComparison result)
    {
        var (op, numText) = ParseComparisonOperator(raw.Trim());
        if (double.TryParse(numText, NumberStyles.Float, CultureInfo.InvariantCulture, out var num) &&
            double.IsFinite(num))
        {
            result = new NumericComparison(op, num);
            return true;
        }
        result = default!;
        return false;
    }

    private static bool TryParseBool(string raw, out bool value)
    {
        if (string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase) || raw == "1")
        {
            value = true;
            return true;
        }
        if (string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase) || raw == "0")
        {
            value = false;
            return true;
        }
        value = false;
        return false;
    }

    private static List<string> Tokenize(string input)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < input.Length; i++)
        {
            var ch = input[i];
            if (ch == '\0')
                continue;

            if (ch == '"')
            {
                inQuotes = !inQuotes;
                current.Append(ch);
                continue;
            }

            if (ch == '\\' && inQuotes && i + 1 < input.Length && input[i + 1] == '"')
            {
                current.Append('"');
                i++;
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

    private static string Unquote(string value)
    {
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            return value[1..^1];
        return value;
    }
}
