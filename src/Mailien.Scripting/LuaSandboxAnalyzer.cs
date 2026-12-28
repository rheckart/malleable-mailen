using Lua.CodeAnalysis;
using Lua.CodeAnalysis.Syntax;
using Lua.CodeAnalysis.Syntax.Nodes;

namespace Mailien.Scripting;

enum LuaScriptKind
{
    Rule,
    Extractor
}

readonly record struct LuaAnalysisResult(
    IReadOnlyList<ScriptDiagnostic> Diagnostics,
    IReadOnlySet<string> Capabilities);

sealed class LuaSandboxAnalyzer : ISyntaxNodeVisitor<LuaSandboxAnalyzer.Scope, bool>
{
    static readonly HashSet<string> AllowedStdGlobals =
    [
        with(StringComparer.Ordinal),
        "string", "table", "math", "bit32",
        "assert", "error", "ipairs", "next", "pairs",
        "pcall", "select", "tonumber", "tostring", "type", "xpcall"
    ];

    static readonly Dictionary<string, string> HostRootCapabilities = new(StringComparer.Ordinal)
    {
        ["Message"] = "read:mail",
        ["Thread"] = "read:mail",
        ["Sender"] = "read:contacts",
        ["Domain"] = "read:domain_intel",
        ["Calendar"] = "read:calendar"
    };

    static readonly HashSet<string> RuleHostGlobals =
    [
        with(StringComparer.Ordinal),
        "Message", "Thread", "Sender", "Domain", "Calendar", "Me", "Now", "Actions", "Regex"
    ];

    static readonly HashSet<string> ExtractorHostGlobals =
    [
        with(StringComparer.Ordinal),
        "Message", "Thread", "Sender", "Domain", "Now", "Extract", "Regex"
    ];

    static readonly HashSet<string> MailStateActionMethods =
    [
        with(StringComparer.Ordinal),
        "AddLabel", "RemoveLabel", "ClassifyLabels", "Archive", "Trash",
        "Star", "MarkRead", "MarkUnread", "Snooze"
    ];

    static readonly HashSet<string> ScamActionMethods =
    [
        with(StringComparer.Ordinal),
        "AddScamScore", "EscalateToAi"
    ];

    static readonly HashSet<string> NotifyActionMethods =
    [
        with(StringComparer.Ordinal),
        "Notify", "NotifyUrgent", "SuppressNotification"
    ];

    readonly HashSet<string> allowedHostGlobals;
    readonly List<ScriptDiagnostic> diagnostics = [];
    readonly HashSet<string> capabilities = [with(StringComparer.Ordinal)];
    readonly HashSet<(int Line, int Column, string Message)> reported = [];

    LuaSandboxAnalyzer(LuaScriptKind kind) => this.allowedHostGlobals = kind == LuaScriptKind.Rule ? RuleHostGlobals : ExtractorHostGlobals;

    public static LuaAnalysisResult Analyze(LuaSyntaxTree tree, LuaScriptKind kind)
    {
        var analyzer = new LuaSandboxAnalyzer(kind);
        var rootScope = new Scope(parent: null);
        _ = tree.Accept(analyzer, rootScope);
        return new LuaAnalysisResult(analyzer.diagnostics, analyzer.capabilities);
    }

    void Report(SourcePosition pos, string message)
    {
        int line = Math.Max(1, pos.Line);
        int col = Math.Max(1, pos.Column);
        if (this.reported.Add((line, col, message)))
            this.diagnostics.Add(new("MLNSEC002", message, line, col));
    }

    bool IsAllowedGlobal(string name) =>
        this.allowedHostGlobals.Contains(name) || AllowedStdGlobals.Contains(name);

    string? ResolveAliasKind(ExpressionNode node, Scope scope) =>
        node switch
        {
            IdentifierNode id => ResolveIdentifierAlias(id.Name.ToString(), scope),
            TableMemberAccessExpressionNode member => ResolveMemberAlias(member, scope),
            CallFunctionExpressionNode call => ResolveCallAlias(call, scope),
            CallTableMethodExpressionNode methodCall => ResolveMethodCallAlias(methodCall, scope),
            GroupedExpressionNode grouped => ResolveAliasKind(grouped.Expression, scope),
            _ => null
        };

    string? ResolveIdentifierAlias(string name, Scope scope)
    {
        if (scope.TryGetAlias(name, out string? alias))
            return alias;
        if (!scope.IsLocal(name) && name is "Actions" or "Extract")
            return this.allowedHostGlobals.Contains(name) ? name : null;
        return null;
    }

    string? ResolveMemberAlias(TableMemberAccessExpressionNode node, Scope scope)
    {
        string? receiverAlias = ResolveAliasKind(node.TableNode, scope);
        if (receiverAlias is "Actions" or "Extract")
            return receiverAlias;
        return null;
    }

    string? ResolveCallAlias(CallFunctionExpressionNode call, Scope scope)
    {
        if (call.FunctionNode is TableMemberAccessExpressionNode member)
        {
            string? receiverAlias = ResolveAliasKind(member.TableNode, scope);
            if (receiverAlias is "Actions" or "Extract")
                return receiverAlias;
        }
        return null;
    }

    string? ResolveMethodCallAlias(CallTableMethodExpressionNode call, Scope scope)
    {
        string? receiverAlias = ResolveAliasKind(call.TableNode, scope);
        if (receiverAlias is "Actions" or "Extract")
            return receiverAlias;
        return null;
    }

    void RecordBuilderMethod(string builderKind, string memberName)
    {
        if (builderKind == "Extract" && memberName == "Set")
        {
            _ = this.capabilities.Add("write:annotations");
            return;
        }

        if (builderKind != "Actions")
            return;

        if (MailStateActionMethods.Contains(memberName))
            _ = this.capabilities.Add("write:mail_state");
        else if (ScamActionMethods.Contains(memberName))
            _ = this.capabilities.Add("write:scam_shield");
        else if (NotifyActionMethods.Contains(memberName))
            _ = this.capabilities.Add("action:notify");
        else if (memberName == "EmitWebhook")
            _ = this.capabilities.Add("action:webhook");
    }

    void CheckMemberAccess(ExpressionNode tableNode, string memberName, SourcePosition pos, Scope scope)
    {
        if (tableNode is IdentifierNode rootId)
        {
            string rootName = rootId.Name.ToString();
            if (!scope.IsLocal(rootName) && rootName == "string" && memberName == "dump")
            {
                Report(pos, "Member 'string.dump' is not allowed in Mailien sandbox scripts.");
                return;
            }
        }

        string? builderAlias = ResolveAliasKind(tableNode, scope);
        if (builderAlias is "Actions" or "Extract")
        {
            RecordBuilderMethod(builderAlias, memberName);
        }
    }

    void VisitStatements(IEnumerable<SyntaxNode> nodes, Scope scope)
    {
        foreach (var node in nodes)
            _ = node.Accept(this, scope);
    }

    void VisitFunctionBody(IdentifierNode[] parameters, IEnumerable<SyntaxNode> bodyNodes, Scope parentScope)
    {
        var fnScope = new Scope(parentScope);
        foreach (var p in parameters)
            fnScope.DeclareLocal(p.Name.ToString(), aliasKind: null);
        VisitStatements(bodyNodes, fnScope);
    }

    public bool VisitSyntaxTree(LuaSyntaxTree node, Scope context)
    {
        VisitStatements(node.Nodes, context);
        return true;
    }

    public bool VisitIdentifierNode(IdentifierNode node, Scope context)
    {
        string name = node.Name.ToString();
        if (context.IsLocal(name))
            return true;

        if (!IsAllowedGlobal(name))
        {
            Report(node.Position, $"Global '{name}' is not allowed in Mailien sandbox scripts.");
            return false;
        }

        if (HostRootCapabilities.TryGetValue(name, out string? cap))
            _ = this.capabilities.Add(cap);

        return true;
    }

    public bool VisitAssignmentStatementNode(AssignmentStatementNode node, Scope context)
    {
        foreach (var right in node.RightNodes)
            _ = right.Accept(this, context);

        for (int i = 0; i < node.LeftNodes.Length; i++)
        {
            var left = node.LeftNodes[i];
            if (left is IdentifierNode id)
            {
                string name = id.Name.ToString();
                if (!context.IsLocal(name))
                {
                    Report(id.Position, $"Assigning to global '{name}' is not allowed in Mailien sandbox scripts.");
                    continue;
                }

                string? alias = i < node.RightNodes.Length ? ResolveAliasKind(node.RightNodes[i], context) : null;
                context.UpdateLocalAlias(name, alias);
            }
            else if (left is TableMemberAccessExpressionNode member)
            {
                CheckMutationTarget(member.TableNode, member.MemberName, member.Position, context);
                _ = member.TableNode.Accept(this, context);
            }
            else if (left is TableIndexerAccessExpressionNode indexer)
            {
                CheckMutationTarget(indexer.TableNode, memberName: null, indexer.Position, context);
                _ = indexer.TableNode.Accept(this, context);
                _ = indexer.KeyNode.Accept(this, context);
            }
            else
            {
                _ = left.Accept(this, context);
            }
        }

        return true;
    }

    void CheckMutationTarget(ExpressionNode tableNode, string? memberName, SourcePosition pos, Scope scope)
    {
        string? builderAlias = ResolveAliasKind(tableNode, scope);
        if (builderAlias is "Actions" or "Extract")
        {
            Report(pos, $"Mutating '{builderAlias}' directly is not allowed in Mailien sandbox scripts.");
            return;
        }

        if (tableNode is IdentifierNode id)
        {
            string name = id.Name.ToString();
            if (!scope.IsLocal(name) && IsAllowedGlobal(name))
            {
                string target = memberName is null ? name : $"{name}.{memberName}";
                Report(pos, $"Mutating host or library global '{target}' is not allowed in Mailien sandbox scripts.");
            }
        }
    }

    public bool VisitLocalAssignmentStatementNode(LocalAssignmentStatementNode node, Scope context)
    {
        foreach (var right in node.RightNodes)
            _ = right.Accept(this, context);

        for (int i = 0; i < node.Identifiers.Length; i++)
        {
            string name = node.Identifiers[i].Name.ToString();
            string? alias = i < node.RightNodes.Length ? ResolveAliasKind(node.RightNodes[i], context) : null;
            context.DeclareLocal(name, alias);
        }

        return true;
    }

    public bool VisitFunctionDeclarationStatementNode(FunctionDeclarationStatementNode node, Scope context)
    {
        string name = node.Name.ToString();
        Report(node.Position, $"Declaring global function '{name}' is not allowed in Mailien sandbox scripts. Use 'local function'.");
        VisitFunctionBody(node.ParameterNodes, node.Nodes, context);
        return false;
    }

    public bool VisitLocalFunctionDeclarationStatementNode(LocalFunctionDeclarationStatementNode node, Scope context)
    {
        context.DeclareLocal(node.Name.ToString(), aliasKind: null);
        VisitFunctionBody(node.ParameterNodes, node.Nodes, context);
        return true;
    }

    public bool VisitTableMethodDeclarationStatementNode(TableMethodDeclarationStatementNode node, Scope context)
    {
        string target = string.Join('.', node.MemberPath.Select(m => m.Name.ToString()));
        Report(node.Position, $"Declaring table method '{target}' is not allowed in Mailien sandbox scripts.");
        var scope = new Scope(context);
        if (node.HasSelfParameter)
            scope.DeclareLocal("self", aliasKind: null);
        VisitFunctionBody(node.ParameterNodes, node.Nodes, scope);
        return false;
    }

    public bool VisitFunctionDeclarationExpressionNode(FunctionDeclarationExpressionNode node, Scope context)
    {
        VisitFunctionBody(node.ParameterNodes, node.Nodes, context);
        return true;
    }

    public bool VisitTableMemberAccessExpressionNode(TableMemberAccessExpressionNode node, Scope context)
    {
        _ = node.TableNode.Accept(this, context);
        CheckMemberAccess(node.TableNode, node.MemberName, node.Position, context);
        return true;
    }

    public bool VisitTableIndexerAccessExpressionNode(TableIndexerAccessExpressionNode node, Scope context)
    {
        _ = node.TableNode.Accept(this, context);
        _ = node.KeyNode.Accept(this, context);

        string? builderAlias = ResolveAliasKind(node.TableNode, context);
        if (builderAlias is "Actions" or "Extract")
        {
            Report(node.Position, $"Dynamic indexing on '{builderAlias}' is not allowed in Mailien sandbox scripts.");
            return false;
        }

        if (node.TableNode is IdentifierNode rootId &&
            !context.IsLocal(rootId.Name.ToString()) &&
            rootId.Name.ToString() == "string" &&
            node.KeyNode is StringLiteralNode keyLit &&
            keyLit.Text.Span.SequenceEqual("dump"))
        {
            Report(node.Position, "Member 'string.dump' is not allowed in Mailien sandbox scripts.");
            return false;
        }

        return true;
    }

    public bool VisitCallFunctionExpressionNode(CallFunctionExpressionNode node, Scope context)
    {
        _ = node.FunctionNode.Accept(this, context);
        foreach (var arg in node.ArgumentNodes)
            _ = arg.Accept(this, context);
        return true;
    }

    public bool VisitCallFunctionStatementNode(CallFunctionStatementNode node, Scope context) =>
        VisitCallFunctionExpressionNode(node.Expression, context);

    public bool VisitCallTableMethodExpressionNode(CallTableMethodExpressionNode node, Scope context)
    {
        _ = node.TableNode.Accept(this, context);
        CheckMemberAccess(node.TableNode, node.MethodName, node.Position, context);
        foreach (var arg in node.ArgumentNodes)
            _ = arg.Accept(this, context);
        return true;
    }

    public bool VisitCallTableMethodStatementNode(CallTableMethodStatementNode node, Scope context) =>
        VisitCallTableMethodExpressionNode(node.Expression, context);

    public bool VisitBinaryExpressionNode(BinaryExpressionNode node, Scope context)
    {
        _ = node.LeftNode.Accept(this, context);
        _ = node.RightNode.Accept(this, context);
        return true;
    }

    public bool VisitUnaryExpressionNode(UnaryExpressionNode node, Scope context) =>
        node.Node.Accept(this, context);

    public bool VisitGroupedExpressionNode(GroupedExpressionNode node, Scope context) =>
        node.Expression.Accept(this, context);

    public bool VisitDoStatementNode(DoStatementNode node, Scope context)
    {
        VisitStatements(node.StatementNodes, new Scope(context));
        return true;
    }

    public bool VisitWhileStatementNode(WhileStatementNode node, Scope context)
    {
        _ = node.ConditionNode.Accept(this, context);
        VisitStatements(node.Nodes, new Scope(context));
        return true;
    }

    public bool VisitRepeatStatementNode(RepeatStatementNode node, Scope context)
    {
        var loopScope = new Scope(context);
        VisitStatements(node.Nodes, loopScope);
        _ = node.ConditionNode.Accept(this, loopScope);
        return true;
    }

    public bool VisitIfStatementNode(IfStatementNode node, Scope context)
    {
        _ = node.IfNode.ConditionNode.Accept(this, context);
        VisitStatements(node.IfNode.ThenNodes, new Scope(context));

        foreach (var elseif in node.ElseIfNodes)
        {
            _ = elseif.ConditionNode.Accept(this, context);
            VisitStatements(elseif.ThenNodes, new Scope(context));
        }

        if (node.ElseNodes.Length > 0)
            VisitStatements(node.ElseNodes, new Scope(context));

        return true;
    }

    public bool VisitNumericForStatementNode(NumericForStatementNode node, Scope context)
    {
        _ = node.InitNode.Accept(this, context);
        _ = node.LimitNode.Accept(this, context);
        if (node.StepNode is not null)
            _ = node.StepNode.Accept(this, context);

        var loopScope = new Scope(context);
        loopScope.DeclareLocal(node.VariableName.ToString(), aliasKind: null);
        VisitStatements(node.StatementNodes, loopScope);
        return true;
    }

    public bool VisitGenericForStatementNode(GenericForStatementNode node, Scope context)
    {
        foreach (var expr in node.ExpressionNodes)
            _ = expr.Accept(this, context);

        var loopScope = new Scope(context);
        foreach (var name in node.Names)
            loopScope.DeclareLocal(name.Name.ToString(), aliasKind: null);
        VisitStatements(node.StatementNodes, loopScope);
        return true;
    }

    public bool VisitReturnStatementNode(ReturnStatementNode node, Scope context)
    {
        foreach (var expr in node.Nodes)
            _ = expr.Accept(this, context);
        return true;
    }

    public bool VisitTableConstructorExpressionNode(TableConstructorExpressionNode node, Scope context)
    {
        foreach (var field in node.Fields)
        {
            switch (field)
            {
                case GeneralTableConstructorField gen:
                    _ = gen.KeyExpression.Accept(this, context);
                    _ = gen.ValueExpression.Accept(this, context);
                    break;
                case RecordTableConstructorField rec:
                    _ = rec.ValueExpression.Accept(this, context);
                    break;
                case ListTableConstructorField list:
                    _ = list.Expression.Accept(this, context);
                    break;
                default:
                    break;
            }
        }
        return true;
    }

    public bool VisitNumericLiteralNode(NumericLiteralNode node, Scope context) => true;
    public bool VisitBooleanLiteralNode(BooleanLiteralNode node, Scope context) => true;
    public bool VisitNilLiteralNode(NilLiteralNode node, Scope context) => true;
    public bool VisitStringLiteralNode(StringLiteralNode node, Scope context) => true;
    public bool VisitLabelStatementNode(LabelStatementNode node, Scope context) => true;
    public bool VisitGotoStatementNode(GotoStatementNode node, Scope context) => true;
    public bool VisitBreakStatementNode(BreakStatementNode node, Scope context) => true;
    public bool VisitVariableArgumentsExpressionNode(VariableArgumentsExpressionNode node, Scope context) => true;

    internal sealed class Scope(Scope? parent)
    {
        readonly Dictionary<string, string?> locals = [with(StringComparer.Ordinal)];

        public void DeclareLocal(string name, string? aliasKind) => this.locals[name] = aliasKind;

        public void UpdateLocalAlias(string name, string? aliasKind)
        {
            if (this.locals.ContainsKey(name))
                this.locals[name] = aliasKind;
            else
                parent?.UpdateLocalAlias(name, aliasKind);
        }

        public bool IsLocal(string name) =>
            this.locals.ContainsKey(name) || (parent?.IsLocal(name) ?? false);

        public bool TryGetAlias(string name, out string? aliasKind)
        {
            if (this.locals.TryGetValue(name, out aliasKind))
                return true;
            if (parent is not null)
                return parent.TryGetAlias(name, out aliasKind);
            aliasKind = null;
            return false;
        }
    }
}
