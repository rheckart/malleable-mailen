using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Mailien.Scripting;

internal sealed class SandboxSemanticAnalyzer
{
    private static readonly Dictionary<string, HashSet<string>> AllowedTypes = new(StringComparer.Ordinal)
    {
        ["System"] = new(StringComparer.Ordinal)
        {
            "Boolean", "Byte", "SByte", "Int16", "UInt16", "Int32", "UInt32", "Int64", "UInt64",
            "Single", "Double", "Decimal", "Char", "String", "StringComparison", "StringSplitOptions",
            "DateTime", "DateTimeOffset", "TimeSpan", "DayOfWeek", "Guid", "Math", "Nullable",
            "Index", "Range", "Object", "ValueTuple", "Func", "Action", "Predicate", "Comparison",
            "Array", "Convert", "Enum", "IComparable", "IEquatable", "Void", "IDisposable"
        },
        ["System.Collections.Generic"] = new(StringComparer.Ordinal)
        {
            "IEnumerable", "IEnumerator", "IReadOnlyList", "IReadOnlyCollection", "IReadOnlyDictionary",
            "IList", "ICollection", "IDictionary", "List", "Dictionary", "HashSet",
            "KeyValuePair", "StringComparer", "EqualityComparer"
        },
        ["System.Linq"] = new(StringComparer.Ordinal)
        {
            "Enumerable", "IOrderedEnumerable", "IGrouping"
        },
        ["System.Text.RegularExpressions"] = new(StringComparer.Ordinal)
        {
            "RegexOptions", "Match", "MatchCollection", "Group", "GroupCollection",
            "Capture", "CaptureCollection", "RegexMatchTimeoutException"
        }
    };

    private static readonly HashSet<string> AllowedObjectMethods = new(StringComparer.Ordinal)
    {
        "Equals", "ReferenceEquals", "ToString", "GetHashCode"
    };

    private static readonly HashSet<string> MailStateActionMethods = new(StringComparer.Ordinal)
    {
        "AddLabel", "RemoveLabel", "ClassifyLabels", "Archive", "Trash", "Star", "MarkRead", "MarkUnread", "Snooze"
    };

    private static readonly HashSet<string> ScamActionMethods = new(StringComparer.Ordinal)
    {
        "AddScamScore", "EscalateToAi"
    };

    private static readonly HashSet<string> NotifyActionMethods = new(StringComparer.Ordinal)
    {
        "Notify", "NotifyUrgent", "SuppressNotification"
    };

    public (IReadOnlyList<ScriptDiagnostic> Diagnostics, IReadOnlySet<string> Capabilities) Analyze(
        SemanticModel model,
        IEnumerable<SyntaxNode> userNodes,
        int lineOffset)
    {
        var diagnostics = new List<ScriptDiagnostic>();
        var capabilities = new HashSet<string>(StringComparer.Ordinal);
        var reportedSpans = new HashSet<Microsoft.CodeAnalysis.Text.TextSpan>();

        void Report(SyntaxNode node, string symbolText)
        {
            if (!reportedSpans.Add(node.Span))
                return;

            var pos = node.GetLocation().GetLineSpan().StartLinePosition;
            var line = Math.Max(1, pos.Line + 1 - lineOffset);
            diagnostics.Add(new("MLNSEC002", $"Type or member '{symbolText}' is not allowed in Mailien sandbox scripts.", line, pos.Character + 1));
        }

        foreach (var root in userNodes)
        {
            foreach (var node in root.DescendantNodesAndSelf())
            {
                if (node is MemberAccessExpressionSyntax or IdentifierNameSyntax or QualifiedNameSyntax
                    or GenericNameSyntax or ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax
                    or CastExpressionSyntax or BinaryExpressionSyntax)
                {
                    var symInfo = model.GetSymbolInfo(node);
                    var symbol = symInfo.Symbol;

                    if (symbol is not null)
                    {
                        CheckSymbol(node, symbol, Report, capabilities);
                    }
                }

                // Also verify expression result type isn't a forbidden type (e.g. from chained calls or var inference).
                if (node is ExpressionSyntax expr && node is not TypeSyntax)
                {
                    var typeInfo = model.GetTypeInfo(expr);
                    if (typeInfo.Type is not null && !IsTypeAllowed(typeInfo.Type))
                    {
                        Report(node, typeInfo.Type.ToDisplayString());
                    }
                }
            }
        }

        return (diagnostics, capabilities);
    }

    private static void CheckSymbol(
        SyntaxNode node,
        ISymbol symbol,
        Action<SyntaxNode, string> report,
        HashSet<string> capabilities)
    {
        switch (symbol)
        {
            case ILocalSymbol or IParameterSymbol or IRangeVariableSymbol or ILabelSymbol:
                if (symbol is ILocalSymbol local && !IsTypeAllowed(local.Type))
                    report(node, local.Type.ToDisplayString());
                else if (symbol is IParameterSymbol param && !IsTypeAllowed(param.Type))
                    report(node, param.Type.ToDisplayString());
                return;

            case INamespaceSymbol ns:
                var nsName = ns.ToDisplayString();
                if (!ns.IsGlobalNamespace &&
                    nsName is not ("System" or "System.Collections" or "System.Collections.Generic"
                        or "System.Linq" or "System.Text" or "System.Text.RegularExpressions"
                        or "Mailien" or "Mailien.Scripting" or "Mailien.Scripting.Api"))
                {
                    report(node, nsName);
                }
                return;

            case ITypeSymbol typeSym:
                if (!IsTypeAllowed(typeSym))
                    report(node, typeSym.ToDisplayString());
                return;

            case IPropertySymbol prop:
                if (!IsTypeAllowed(prop.ContainingType))
                {
                    report(node, $"{prop.ContainingType.ToDisplayString()}.{prop.Name}");
                    return;
                }
                RecordPropertyCapability(prop, capabilities);
                return;

            case IMethodSymbol method:
                // Allow local functions declared inside the user script itself (guarded by budget.Tick()).
                if (method.MethodKind == MethodKind.LocalFunction &&
                    method.ContainingType is { } containing &&
                    containing.ContainingNamespace?.ToDisplayString() == "Mailien.Scripting.Generated")
                {
                    foreach (var typeArg in method.TypeArguments)
                    {
                        if (!IsTypeAllowed(typeArg))
                        {
                            report(node, typeArg.ToDisplayString());
                            return;
                        }
                    }
                    return;
                }

                // Check containing type
                if (method.ContainingType is null || !IsTypeAllowed(method.ContainingType))
                {
                    report(node, $"{method.ContainingType?.ToDisplayString()}.{method.Name}");
                    return;
                }

                // Restrict System.Object members strictly (forbid GetType, MemberwiseClone, etc.)
                if (method.ContainingType.SpecialType == SpecialType.System_Object &&
                    !AllowedObjectMethods.Contains(method.Name))
                {
                    report(node, $"object.{method.Name}");
                    return;
                }

                // Check generic type arguments on method calls (e.g. Enumerable.Cast<FileInfo>)
                foreach (var typeArg in method.TypeArguments)
                {
                    if (!IsTypeAllowed(typeArg))
                    {
                        report(node, typeArg.ToDisplayString());
                        return;
                    }
                }

                // Check extension method receiver/original definition
                if (method.ReducedFrom is { } reduced && !IsTypeAllowed(reduced.ContainingType))
                {
                    report(node, $"{reduced.ContainingType.ToDisplayString()}.{reduced.Name}");
                    return;
                }

                // Explicitly forbid calling ScriptBudget from user code directly
                if (method.ContainingType.ContainingNamespace?.ToDisplayString() == "Mailien.Scripting.Api" &&
                    method.ContainingType.Name == "ScriptBudget")
                {
                    report(node, "ScriptBudget");
                    return;
                }

                RecordMethodCapability(method, capabilities);
                return;

            case IFieldSymbol field:
                if (!IsTypeAllowed(field.ContainingType))
                    report(node, $"{field.ContainingType.ToDisplayString()}.{field.Name}");
                return;

            default:
                if (symbol.ContainingType is not null && !IsTypeAllowed(symbol.ContainingType))
                    report(node, symbol.ToDisplayString());
                return;
        }
    }

    private static bool IsTypeAllowed(ITypeSymbol type)
    {
        if (type is IErrorTypeSymbol)
            return true; // Reported by C# compiler diagnostics

        if (type is ITypeParameterSymbol)
            return true;

        if (type is IArrayTypeSymbol arr)
            return IsTypeAllowed(arr.ElementType);

        if (type is IPointerTypeSymbol or IFunctionPointerTypeSymbol)
            return false;

        if (type.TypeKind == TypeKind.Dynamic)
            return false;

        if (type is INamedTypeSymbol named)
        {
            // Anonymous types created inside the script are fine as long as their properties are allowed.
            if (named.IsAnonymousType)
                return true;

            // Tuple types (System.ValueTuple<...>)
            if (named.IsTupleType)
                return named.TupleElements.All(e => IsTypeAllowed(e.Type));

            var ns = named.ContainingNamespace?.ToDisplayString() ?? string.Empty;
            var name = named.Name;

            if (ns == "Mailien.Scripting.Api")
            {
                if (name is "ScriptBudget" or "ScriptBudgetExceededException" or "IMailienCompiledRule" or "IMailienCompiledExtractor")
                    return false;
                return true;
            }

            if (AllowedTypes.TryGetValue(ns, out var allowedNames) && allowedNames.Contains(name))
            {
                foreach (var arg in named.TypeArguments)
                {
                    if (!IsTypeAllowed(arg))
                        return false;
                }
                return true;
            }

            return false;
        }

        return false;
    }

    private static void RecordPropertyCapability(IPropertySymbol prop, HashSet<string> capabilities)
    {
        var ns = prop.ContainingType.ContainingNamespace?.ToDisplayString();
        if (ns != "Mailien.Scripting.Api")
            return;

        if (prop.ContainingType.Name is "RuleContext" or "ExtractorContext")
        {
            switch (prop.Name)
            {
                case "Message":
                case "Thread":
                    capabilities.Add("read:mail");
                    break;
                case "Sender":
                    capabilities.Add("read:contacts");
                    break;
                case "Domain":
                    capabilities.Add("read:domain_intel");
                    break;
                case "Calendar":
                    capabilities.Add("read:calendar");
                    break;
            }
        }
        else if (prop.ContainingType.Name is "MessageView" or "ThreadView" or "AttachmentView")
        {
            capabilities.Add("read:mail");
        }
        else if (prop.ContainingType.Name is "SenderView")
        {
            capabilities.Add("read:contacts");
        }
        else if (prop.ContainingType.Name is "DomainIntelView")
        {
            capabilities.Add("read:domain_intel");
        }
    }

    private static void RecordMethodCapability(IMethodSymbol method, HashSet<string> capabilities)
    {
        var ns = method.ContainingType.ContainingNamespace?.ToDisplayString();
        if (ns != "Mailien.Scripting.Api")
            return;

        switch (method.ContainingType.Name)
        {
            case "CalendarView":
                capabilities.Add("read:calendar");
                break;
            case "SenderView":
                capabilities.Add("read:contacts");
                break;
            case "ExtractBuilder" when method.Name == "Set":
                capabilities.Add("write:annotations");
                break;
            case "ActionBuilder":
                if (MailStateActionMethods.Contains(method.Name))
                    capabilities.Add("write:mail_state");
                else if (ScamActionMethods.Contains(method.Name))
                    capabilities.Add("write:scam_shield");
                else if (NotifyActionMethods.Contains(method.Name))
                    capabilities.Add("action:notify");
                else if (method.Name == "EmitWebhook")
                    capabilities.Add("action:webhook");
                break;
        }
    }
}
