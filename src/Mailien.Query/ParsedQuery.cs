namespace Mailien.Query;

public enum QuerySortOrder
{
    DateDesc,
    DateAsc
}

public enum CompareOp
{
    Eq,
    Neq,
    Lt,
    Lte,
    Gt,
    Gte
}

public sealed record NumericComparison(CompareOp Op, double Value);

public sealed record AnnotationFieldPredicate(
    string Namespace,
    string Field,
    CompareOp Op,
    string RawValue);

public sealed class ParsedQuery
{
    public List<string> Scopes { get; } = [];
    public bool? Unread { get; set; }
    public bool? Starred { get; set; }
    public List<string> FromTerms { get; } = [];
    public List<string> SubjectTerms { get; } = [];
    public List<string> Labels { get; } = [];
    public bool HasAttachment { get; set; }
    public bool? HasUnsubscribe { get; set; }
    public bool? HasUserLabels { get; set; }
    public bool? SenderInContacts { get; set; }
    public List<NumericComparison> DomainAgeDays { get; } = [];
    public List<NumericComparison> ScamScores { get; } = [];
    public List<string> HasAnnotationNamespaces { get; } = [];
    public List<AnnotationFieldPredicate> AnnotationFields { get; } = [];
    public List<string> FreeTextTerms { get; } = [];
    public QuerySortOrder Sort { get; set; } = QuerySortOrder.DateDesc;
    public bool ForceNoMatch { get; set; }
}
