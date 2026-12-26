using System.Globalization;
using System.Text;
using Mailien.Data;

namespace Mailien.Query;

public sealed record CompiledSqlQuery(
    string Sql,
    IReadOnlyList<(string Name, object Value)> Parameters);

public static class SqliteQueryCompiler
{
    public static CompiledSqlQuery CompileThreads(string? rawQuery, int limit = 200, int offset = 0)
        => CompileThreads(MailienQueryParser.Parse(rawQuery), limit, offset);

    public static CompiledSqlQuery CompileThreads(ParsedQuery parsed, int limit = 200, int offset = 0)
    {
        ArgumentNullException.ThrowIfNull(parsed);
        var builder = new ParamBuilder();
        var where = new List<string>();

        if (parsed.ForceNoMatch)
            where.Add("1 = 0");

        foreach (string scope in parsed.Scopes)
        {
            if (scope == "all")
                continue;
            if (scope == "starred")
                where.Add("t.is_starred = 1");
            else if (scope == "unread")
                where.Add("t.unread_count > 0");
            else
                where.Add($"EXISTS (SELECT 1 FROM json_each(t.labels_json) AS je WHERE lower(je.value) = lower({builder.Add(scope)}))");
        }

        if (parsed.Unread is { } unread)
            where.Add(unread ? "t.unread_count > 0" : "t.unread_count = 0");

        if (parsed.Starred is { } starred)
            where.Add(starred ? "t.is_starred = 1" : "t.is_starred = 0");

        foreach (string from in parsed.FromTerms)
        {
            string pat = builder.Add($"%{LocalDbStore.EscapeLikePattern(from.ToLowerInvariant())}%");
            where.Add($"EXISTS (SELECT 1 FROM messages mf WHERE mf.thread_id = t.id AND (lower(mf.from_email) LIKE {pat} ESCAPE '\\' OR lower(mf.from_name) LIKE {pat} ESCAPE '\\'))");
        }

        foreach (string subj in parsed.SubjectTerms)
        {
            string pat = builder.Add($"%{LocalDbStore.EscapeLikePattern(subj.ToLowerInvariant())}%");
            where.Add($"lower(t.subject) LIKE {pat} ESCAPE '\\'");
        }

        foreach (string label in parsed.Labels)
            where.Add($"EXISTS (SELECT 1 FROM json_each(t.labels_json) AS je WHERE lower(je.value) = lower({builder.Add(label)}))");

        if (parsed.HasAttachment)
            where.Add("t.has_attachments = 1");

        if (parsed.HasUnsubscribe is { } hasUnsub)
        {
            string unsubExpr = "EXISTS (SELECT 1 FROM messages mu WHERE mu.thread_id = t.id AND mu.has_list_unsubscribe = 1)";
            where.Add(hasUnsub ? unsubExpr : $"NOT {unsubExpr}");
        }

        if (parsed.HasUserLabels is { } hasUserLabels)
        {
            string userLabelExpr = BuildUserLabelExistsSql("t.labels_json");
            where.Add(hasUserLabels ? userLabelExpr : $"NOT {userLabelExpr}");
        }

        if (parsed.SenderInContacts is { } inContacts)
        {
            string contactExpr = "EXISTS (SELECT 1 FROM messages mc INNER JOIN contacts c ON EXISTS (SELECT 1 FROM json_each(c.emails_json) AS ce WHERE lower(ce.value) = lower(mc.from_email)) WHERE mc.thread_id = t.id)";
            where.Add(inContacts ? contactExpr : $"NOT {contactExpr}");
        }

        foreach (var age in parsed.DomainAgeDays)
        {
            string opSql = OpToSql(age.Op);
            string pVal = builder.Add(age.Value);
            where.Add($"""
                EXISTS (
                    SELECT 1 FROM messages md
                    INNER JOIN domain_intel di
                        ON instr(md.from_email, '@') > 0
                       AND di.domain = lower(substr(md.from_email, instr(md.from_email, '@') + 1))
                    WHERE md.thread_id = t.id AND di.age_days {opSql} {pVal}
                )
                """);
        }

        foreach (var score in parsed.ScamScores)
        {
            string opSql = OpToSql(score.Op);
            string pVal = builder.Add(score.Value);
            where.Add($"""
                EXISTS (
                    SELECT 1 FROM messages ms
                    WHERE ms.thread_id = t.id
                      AND COALESCE((SELECT sa.local_score FROM scam_assessments sa WHERE sa.message_id = ms.id), ms.local_scam_score) {opSql} {pVal}
                )
                """);
        }

        foreach (string ns in parsed.HasAnnotationNamespaces)
        {
            AssertSafeIdentifier(ns, nameof(parsed.HasAnnotationNamespaces));
            string pNs = builder.Add(ns);
            where.Add($"""
                EXISTS (
                    SELECT 1 FROM annotations a
                    WHERE a.namespace = {pNs}
                      AND (
                          (a.entity_type = 'thread' AND a.entity_id = t.id)
                          OR (a.entity_type = 'message' AND a.entity_id IN (SELECT ma.id FROM messages ma WHERE ma.thread_id = t.id))
                      )
                )
                """);
        }

        foreach (var pred in parsed.AnnotationFields)
        {
            AssertSafeIdentifier(pred.Namespace, nameof(pred.Namespace));
            AssertSafeIdentifier(pred.Field, nameof(pred.Field));
            string pNs = builder.Add(pred.Namespace);
            string pPath = builder.Add($"$.{pred.Field}");
            string expr = BuildAnnotationFieldCondition("a", pPath, pred, builder);
            where.Add($"""
                EXISTS (
                    SELECT 1 FROM annotations a
                    WHERE a.namespace = {pNs}
                      AND (
                          (a.entity_type = 'thread' AND a.entity_id = t.id)
                          OR (a.entity_type = 'message' AND a.entity_id IN (SELECT ma.id FROM messages ma WHERE ma.thread_id = t.id))
                      )
                      AND {expr}
                )
                """);
        }

        if (parsed.FreeTextTerms.Count > 0)
        {
            string fts = LocalDbStore.BuildFtsPrefixQuery(string.Join(' ', parsed.FreeTextTerms));
            if (fts.Length > 0)
                where.Add($"t.id IN (SELECT thread_id FROM messages_fts WHERE messages_fts MATCH {builder.Add(fts)})");
        }

        string orderBy = parsed.Sort switch
        {
            QuerySortOrder.DateAsc => "t.last_message_at ASC, t.id ASC",
            _ => "t.last_message_at DESC, t.id ASC"
        };

        var sb = new StringBuilder("""
            SELECT t.id, t.account_id, t.subject, t.snippet, t.message_count, t.unread_count,
                   t.is_starred, t.has_attachments, t.last_message_at, t.labels_json
            FROM threads t
            """);
        if (where.Count > 0)
            _ = sb.Append(" WHERE ").Append(string.Join(" AND ", where));

        _ = sb.Append(CultureInfo.InvariantCulture, $" ORDER BY {orderBy} LIMIT {builder.Add(Math.Max(0, limit))} OFFSET {builder.Add(Math.Max(0, offset))};");
        return new CompiledSqlQuery(sb.ToString(), builder.Parameters);
    }

    public static CompiledSqlQuery CompileMessages(string? rawQuery, int limit = 200, int offset = 0)
        => CompileMessages(MailienQueryParser.Parse(rawQuery), limit, offset);

    public static CompiledSqlQuery CompileMessages(ParsedQuery parsed, int limit = 200, int offset = 0)
    {
        ArgumentNullException.ThrowIfNull(parsed);
        var builder = new ParamBuilder();
        var where = new List<string>();

        if (parsed.ForceNoMatch)
            where.Add("1 = 0");

        foreach (string scope in parsed.Scopes)
        {
            if (scope == "all")
                continue;
            if (scope == "starred")
                where.Add("m.is_starred = 1");
            else if (scope == "unread")
                where.Add("m.is_read = 0");
            else
                where.Add($"EXISTS (SELECT 1 FROM json_each(m.labels_json) AS je WHERE lower(je.value) = lower({builder.Add(scope)}))");
        }

        if (parsed.Unread is { } unread)
            where.Add(unread ? "m.is_read = 0" : "m.is_read = 1");

        if (parsed.Starred is { } starred)
            where.Add(starred ? "m.is_starred = 1" : "m.is_starred = 0");

        foreach (string from in parsed.FromTerms)
        {
            string pat = builder.Add($"%{LocalDbStore.EscapeLikePattern(from.ToLowerInvariant())}%");
            where.Add($"(lower(m.from_email) LIKE {pat} ESCAPE '\\' OR lower(m.from_name) LIKE {pat} ESCAPE '\\')");
        }

        foreach (string subj in parsed.SubjectTerms)
        {
            string pat = builder.Add($"%{LocalDbStore.EscapeLikePattern(subj.ToLowerInvariant())}%");
            where.Add($"lower(m.subject) LIKE {pat} ESCAPE '\\'");
        }

        foreach (string label in parsed.Labels)
            where.Add($"EXISTS (SELECT 1 FROM json_each(m.labels_json) AS je WHERE lower(je.value) = lower({builder.Add(label)}))");

        if (parsed.HasAttachment)
            where.Add("m.has_attachments = 1");

        if (parsed.HasUnsubscribe is { } hasUnsub)
            where.Add(hasUnsub ? "m.has_list_unsubscribe = 1" : "m.has_list_unsubscribe = 0");

        if (parsed.HasUserLabels is { } hasUserLabels)
        {
            string userLabelExpr = BuildUserLabelExistsSql("m.labels_json");
            where.Add(hasUserLabels ? userLabelExpr : $"NOT {userLabelExpr}");
        }

        if (parsed.SenderInContacts is { } inContacts)
        {
            string contactExpr = "EXISTS (SELECT 1 FROM contacts c INNER JOIN json_each(c.emails_json) AS ce WHERE lower(ce.value) = lower(m.from_email))";
            where.Add(inContacts ? contactExpr : $"NOT {contactExpr}");
        }

        foreach (var age in parsed.DomainAgeDays)
        {
            string opSql = OpToSql(age.Op);
            string pVal = builder.Add(age.Value);
            where.Add($"""
                EXISTS (
                    SELECT 1 FROM domain_intel di
                    WHERE instr(m.from_email, '@') > 0
                      AND di.domain = lower(substr(m.from_email, instr(m.from_email, '@') + 1))
                      AND di.age_days {opSql} {pVal}
                )
                """);
        }

        foreach (var score in parsed.ScamScores)
        {
            string opSql = OpToSql(score.Op);
            string pVal = builder.Add(score.Value);
            where.Add($"COALESCE((SELECT sa.local_score FROM scam_assessments sa WHERE sa.message_id = m.id), m.local_scam_score) {opSql} {pVal}");
        }

        foreach (string ns in parsed.HasAnnotationNamespaces)
        {
            AssertSafeIdentifier(ns, nameof(parsed.HasAnnotationNamespaces));
            string pNs = builder.Add(ns);
            where.Add($"""
                EXISTS (
                    SELECT 1 FROM annotations a
                    WHERE a.namespace = {pNs}
                      AND ((a.entity_type = 'message' AND a.entity_id = m.id) OR (a.entity_type = 'thread' AND a.entity_id = m.thread_id))
                )
                """);
        }

        foreach (var pred in parsed.AnnotationFields)
        {
            AssertSafeIdentifier(pred.Namespace, nameof(pred.Namespace));
            AssertSafeIdentifier(pred.Field, nameof(pred.Field));
            string pNs = builder.Add(pred.Namespace);
            string pPath = builder.Add($"$.{pred.Field}");
            string expr = BuildAnnotationFieldCondition("a", pPath, pred, builder);
            where.Add($"""
                EXISTS (
                    SELECT 1 FROM annotations a
                    WHERE a.namespace = {pNs}
                      AND ((a.entity_type = 'message' AND a.entity_id = m.id) OR (a.entity_type = 'thread' AND a.entity_id = m.thread_id))
                      AND {expr}
                )
                """);
        }

        if (parsed.FreeTextTerms.Count > 0)
        {
            string fts = LocalDbStore.BuildFtsPrefixQuery(string.Join(' ', parsed.FreeTextTerms));
            if (fts.Length > 0)
                where.Add($"m.id IN (SELECT message_id FROM messages_fts WHERE messages_fts MATCH {builder.Add(fts)})");
        }

        string orderBy = parsed.Sort switch
        {
            QuerySortOrder.DateAsc => "m.date_ms ASC, m.id ASC",
            _ => "m.date_ms DESC, m.id ASC"
        };

        var sb = new StringBuilder("""
            SELECT m.id, m.account_id, m.thread_id, m.from_name, m.from_email, m.to_json, m.cc_json,
                   m.subject, m.snippet, m.body_text, m.date_ms, m.is_read, m.is_starred,
                   m.has_list_unsubscribe, m.auth_results, m.labels_json, m.attachments_json,
                   m.link_hosts_json, m.local_scam_score
            FROM messages m
            """);
        if (where.Count > 0)
            _ = sb.Append(" WHERE ").Append(string.Join(" AND ", where));

        _ = sb.Append(CultureInfo.InvariantCulture, $" ORDER BY {orderBy} LIMIT {builder.Add(Math.Max(0, limit))} OFFSET {builder.Add(Math.Max(0, offset))};");
        return new CompiledSqlQuery(sb.ToString(), builder.Parameters);
    }

    public static CompiledSqlQuery CompileAnnotations(string @namespace, string? rawQuery = null, int limit = 200)
    {
        AssertSafeIdentifier(@namespace, nameof(@namespace));
        var builder = new ParamBuilder();
        var where = new List<string> { $"a.namespace = {builder.Add(@namespace)}" };

        if (!string.IsNullOrWhiteSpace(rawQuery))
        {
            var parsed = MailienQueryParser.Parse(rawQuery);
            if (parsed.ForceNoMatch)
                where.Add("1 = 0");

            foreach (var pred in parsed.AnnotationFields)
            {
                AssertSafeIdentifier(pred.Field, nameof(pred.Field));
                string pPath = builder.Add($"$.{pred.Field}");
                where.Add(BuildAnnotationFieldCondition("a", pPath, pred, builder));
            }

            foreach (string term in parsed.FreeTextTerms)
            {
                int colon = term.IndexOf(':');
                if (colon > 0 && colon < term.Length - 1)
                {
                    string field = term[..colon];
                    if (MailienQueryParser.IsSafeIdentifier(field))
                    {
                        var (op, val) = MailienQueryParser.ParseComparisonOperator(term[(colon + 1)..]);
                        var pred = new AnnotationFieldPredicate(@namespace, field, op, val);
                        string pPath = builder.Add($"$.{field}");
                        where.Add(BuildAnnotationFieldCondition("a", pPath, pred, builder));
                        continue;
                    }
                }

                string pat = builder.Add($"%{LocalDbStore.EscapeLikePattern(term.ToLowerInvariant())}%");
                where.Add($"lower(a.json_payload) LIKE {pat} ESCAPE '\\'");
            }
        }

        string sql = $"""
            SELECT a.entity_type, a.entity_id, a.namespace, a.json_payload, a.updated_at
            FROM annotations a
            WHERE {string.Join(" AND ", where)}
            ORDER BY a.updated_at DESC, a.entity_id ASC
            LIMIT {builder.Add(Math.Max(0, limit))};
            """;
        return new CompiledSqlQuery(sql, builder.Parameters);
    }

    static string BuildAnnotationFieldCondition(
        string alias,
        string pathParam,
        AnnotationFieldPredicate pred,
        ParamBuilder builder)
    {
        string opSql = OpToSql(pred.Op);
        if (pred.Op is CompareOp.Lt or CompareOp.Lte or CompareOp.Gt or CompareOp.Gte)
        {
            if (double.TryParse(pred.RawValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double num) &&
                double.IsFinite(num))
            {
                string pNum = builder.Add(num);
                return $"(json_type({alias}.json_payload, {pathParam}) IN ('integer', 'real') AND CAST(json_extract({alias}.json_payload, {pathParam}) AS REAL) {opSql} {pNum})";
            }
            return "1 = 0";
        }

        if (string.Equals(pred.RawValue, "true", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(pred.RawValue, "false", StringComparison.OrdinalIgnoreCase))
        {
            string pBool = builder.Add(pred.RawValue.ToLowerInvariant());
            return pred.Op == CompareOp.Eq
                ? $"json_type({alias}.json_payload, {pathParam}) = {pBool}"
                : $"(json_type({alias}.json_payload, {pathParam}) IS NOT NULL AND json_type({alias}.json_payload, {pathParam}) != {pBool})";
        }

        if (double.TryParse(pred.RawValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double eqNum) &&
            double.IsFinite(eqNum))
        {
            string pNum = builder.Add(eqNum);
            return $"(json_type({alias}.json_payload, {pathParam}) IN ('integer', 'real') AND CAST(json_extract({alias}.json_payload, {pathParam}) AS REAL) {opSql} {pNum})";
        }

        string pText = builder.Add(pred.RawValue);
        return $"(json_type({alias}.json_payload, {pathParam}) IS NOT NULL AND lower(CAST(json_extract({alias}.json_payload, {pathParam}) AS TEXT)) {opSql} lower({pText}))";
    }

    static string BuildUserLabelExistsSql(string labelsJsonColumn) =>
        $"EXISTS (SELECT 1 FROM json_each({labelsJsonColumn}) AS je WHERE length(trim(je.value)) > 0 AND lower(trim(je.value)) NOT IN ('inbox','sent','draft','drafts','archive','trash','junk','spam','starred','important','unread','chat','snoozed','scheduled','all','notes','outbox','\\inbox','\\sent','\\draft','\\drafts','\\trash','\\junk','\\spam','\\starred','\\important','\\all','\\flagged') AND lower(trim(je.value)) NOT LIKE 'category\\_%' ESCAPE '\\' AND lower(trim(je.value)) NOT LIKE 'category:%')";

    static string OpToSql(CompareOp op) => op switch
    {
        CompareOp.Eq => "=",
        CompareOp.Neq => "!=",
        CompareOp.Lt => "<",
        CompareOp.Lte => "<=",
        CompareOp.Gt => ">",
        CompareOp.Gte => ">=",
        _ => throw new ArgumentOutOfRangeException(nameof(op), op, "Unsupported comparison operator.")
    };

    static void AssertSafeIdentifier(string identifier, string paramName)
    {
        if (!MailienQueryParser.IsSafeIdentifier(identifier))
            throw new ArgumentException($"Invalid identifier '{identifier}'. Only [a-zA-Z0-9_.-] without '..' is permitted.", paramName);
    }

    sealed class ParamBuilder
    {
        public List<(string Name, object Value)> Parameters { get; } = [];

        public string Add(object value)
        {
            string name = $"@p{Parameters.Count}";
            Parameters.Add((name, value));
            return name;
        }
    }
}
