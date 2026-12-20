using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Mailien.Scripting;

internal sealed class BudgetAndRegexRewriter : CSharpSyntaxRewriter
{
    private static readonly StatementSyntax TickStatement =
        SyntaxFactory.ParseStatement("budget.Tick();\n");

    private readonly SemanticModel _semanticModel;
    private readonly SyntaxNode _userMethodBody;

    public BudgetAndRegexRewriter(SemanticModel semanticModel, SyntaxNode userMethodBody)
    {
        _semanticModel = semanticModel;
        _userMethodBody = userMethodBody;
    }

    private bool IsInUserRegion(SyntaxNode node) =>
        _userMethodBody.Span.Contains(node.Span);

    private static BlockSyntax PrependTick(StatementSyntax statement)
    {
        if (statement is BlockSyntax block)
            return block.WithStatements(block.Statements.Insert(0, TickStatement));

        return SyntaxFactory.Block(TickStatement, statement);
    }

    public override SyntaxNode? VisitForStatement(ForStatementSyntax node)
    {
        var visited = (ForStatementSyntax)base.VisitForStatement(node)!;
        return IsInUserRegion(node) ? visited.WithStatement(PrependTick(visited.Statement)) : visited;
    }

    public override SyntaxNode? VisitForEachStatement(ForEachStatementSyntax node)
    {
        var visited = (ForEachStatementSyntax)base.VisitForEachStatement(node)!;
        return IsInUserRegion(node) ? visited.WithStatement(PrependTick(visited.Statement)) : visited;
    }

    public override SyntaxNode? VisitWhileStatement(WhileStatementSyntax node)
    {
        var visited = (WhileStatementSyntax)base.VisitWhileStatement(node)!;
        return IsInUserRegion(node) ? visited.WithStatement(PrependTick(visited.Statement)) : visited;
    }

    public override SyntaxNode? VisitDoStatement(DoStatementSyntax node)
    {
        var visited = (DoStatementSyntax)base.VisitDoStatement(node)!;
        return IsInUserRegion(node) ? visited.WithStatement(PrependTick(visited.Statement)) : visited;
    }

    public override SyntaxNode? VisitLocalFunctionStatement(LocalFunctionStatementSyntax node)
    {
        var isVoid = _semanticModel.GetDeclaredSymbol(node) is IMethodSymbol { ReturnsVoid: true };
        var visited = (LocalFunctionStatementSyntax)base.VisitLocalFunctionStatement(node)!;
        if (!IsInUserRegion(node))
            return visited;

        if (visited.Body is not null)
        {
            return visited.WithBody(visited.Body.WithStatements(visited.Body.Statements.Insert(0, TickStatement)));
        }

        if (visited.ExpressionBody is not null)
        {
            var bodyStmt = isVoid
                ? (StatementSyntax)SyntaxFactory.ExpressionStatement(visited.ExpressionBody.Expression)
                : SyntaxFactory.ReturnStatement(visited.ExpressionBody.Expression);
            return visited
                .WithExpressionBody(null)
                .WithSemicolonToken(default)
                .WithBody(SyntaxFactory.Block(TickStatement, bodyStmt));
        }

        return visited;
    }

    public override SyntaxNode? VisitSimpleLambdaExpression(SimpleLambdaExpressionSyntax node)
    {
        var isVoid = _semanticModel.GetSymbolInfo(node).Symbol is IMethodSymbol { ReturnsVoid: true };
        var visited = (SimpleLambdaExpressionSyntax)base.VisitSimpleLambdaExpression(node)!;
        if (!IsInUserRegion(node))
            return visited;

        return RewriteLambda(visited, visited.Block, visited.ExpressionBody, isVoid,
            b => visited.WithBody(b));
    }

    public override SyntaxNode? VisitParenthesizedLambdaExpression(ParenthesizedLambdaExpressionSyntax node)
    {
        var isVoid = _semanticModel.GetSymbolInfo(node).Symbol is IMethodSymbol { ReturnsVoid: true };
        var visited = (ParenthesizedLambdaExpressionSyntax)base.VisitParenthesizedLambdaExpression(node)!;
        if (!IsInUserRegion(node))
            return visited;

        return RewriteLambda(visited, visited.Block, visited.ExpressionBody, isVoid,
            b => visited.WithBody(b));
    }

    private static TNode RewriteLambda<TNode>(
        TNode node,
        BlockSyntax? block,
        ExpressionSyntax? exprBody,
        bool isVoid,
        Func<BlockSyntax, TNode> withBlock)
    {
        if (block is not null)
            return withBlock(block.WithStatements(block.Statements.Insert(0, TickStatement)));

        if (exprBody is not null)
        {
            var stmt = isVoid
                ? (StatementSyntax)SyntaxFactory.ExpressionStatement(exprBody)
                : SyntaxFactory.ReturnStatement(exprBody);
            return withBlock(SyntaxFactory.Block(TickStatement, stmt));
        }

        return node;
    }
}
