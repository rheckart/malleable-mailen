using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Mailien.Scripting;

public sealed record ScriptDiagnostic(string Code, string Message, int Line = 0, int Column = 0);

internal sealed class SandboxSyntaxWalker : CSharpSyntaxWalker
{
    private readonly List<ScriptDiagnostic> _diagnostics = [];
    private readonly int _lineOffset;

    public IReadOnlyList<ScriptDiagnostic> Diagnostics => _diagnostics;

    public SandboxSyntaxWalker(int lineOffset = 0)
    {
        _lineOffset = lineOffset;
    }

    private void Reject(SyntaxNode node, string message)
    {
        var span = node.GetLocation().GetLineSpan().StartLinePosition;
        var line = Math.Max(1, span.Line + 1 - _lineOffset);
        _diagnostics.Add(new("MLNSEC001", message, line, span.Character + 1));
    }

    public override void VisitUnsafeStatement(UnsafeStatementSyntax node)
    {
        Reject(node, "unsafe code is not allowed in Mailien sandbox scripts.");
        base.VisitUnsafeStatement(node);
    }

    public override void VisitFixedStatement(FixedStatementSyntax node)
    {
        Reject(node, "fixed statements are not allowed in Mailien sandbox scripts.");
        base.VisitFixedStatement(node);
    }

    public override void VisitPointerType(PointerTypeSyntax node)
    {
        Reject(node, "pointer types are not allowed in Mailien sandbox scripts.");
        base.VisitPointerType(node);
    }

    public override void VisitStackAllocArrayCreationExpression(StackAllocArrayCreationExpressionSyntax node)
    {
        Reject(node, "stackalloc is not allowed in Mailien sandbox scripts.");
        base.VisitStackAllocArrayCreationExpression(node);
    }

    public override void VisitImplicitStackAllocArrayCreationExpression(ImplicitStackAllocArrayCreationExpressionSyntax node)
    {
        Reject(node, "stackalloc is not allowed in Mailien sandbox scripts.");
        base.VisitImplicitStackAllocArrayCreationExpression(node);
    }

    public override void VisitGotoStatement(GotoStatementSyntax node)
    {
        Reject(node, "goto statements are not allowed in Mailien sandbox scripts.");
        base.VisitGotoStatement(node);
    }

    public override void VisitAwaitExpression(AwaitExpressionSyntax node)
    {
        Reject(node, "await / async execution is not allowed in Mailien sandbox scripts.");
        base.VisitAwaitExpression(node);
    }

    public override void VisitTypeOfExpression(TypeOfExpressionSyntax node)
    {
        Reject(node, "typeof is not allowed in Mailien sandbox scripts.");
        base.VisitTypeOfExpression(node);
    }

    public override void VisitAttributeList(AttributeListSyntax node)
    {
        Reject(node, "attributes are not allowed in Mailien sandbox scripts.");
        base.VisitAttributeList(node);
    }

    public override void VisitClassDeclaration(ClassDeclarationSyntax node) =>
        Reject(node, "class declarations are not allowed in Mailien sandbox scripts.");

    public override void VisitStructDeclaration(StructDeclarationSyntax node) =>
        Reject(node, "struct declarations are not allowed in Mailien sandbox scripts.");

    public override void VisitRecordDeclaration(RecordDeclarationSyntax node) =>
        Reject(node, "record declarations are not allowed in Mailien sandbox scripts.");

    public override void VisitInterfaceDeclaration(InterfaceDeclarationSyntax node) =>
        Reject(node, "interface declarations are not allowed in Mailien sandbox scripts.");

    public override void VisitEnumDeclaration(EnumDeclarationSyntax node) =>
        Reject(node, "enum declarations are not allowed in Mailien sandbox scripts.");

    public override void VisitDelegateDeclaration(DelegateDeclarationSyntax node) =>
        Reject(node, "delegate declarations are not allowed in Mailien sandbox scripts.");

    public override void VisitNamespaceDeclaration(NamespaceDeclarationSyntax node) =>
        Reject(node, "namespace declarations are not allowed in Mailien sandbox scripts.");

    public override void VisitFileScopedNamespaceDeclaration(FileScopedNamespaceDeclarationSyntax node) =>
        Reject(node, "namespace declarations are not allowed in Mailien sandbox scripts.");

    public override void VisitUsingDirective(UsingDirectiveSyntax node) =>
        Reject(node, "using directives are not allowed in Mailien sandbox scripts.");

    public override void VisitExternAliasDirective(ExternAliasDirectiveSyntax node) =>
        Reject(node, "extern alias directives are not allowed in Mailien sandbox scripts.");

    public override void VisitIdentifierName(IdentifierNameSyntax node)
    {
        if (node.Identifier.Text == "dynamic")
        {
            // Check whether used as a type position (variable decl, cast, generic arg, param, return type)
            if (node.Parent is VariableDeclarationSyntax
                or ParameterSyntax
                or TypeArgumentListSyntax
                or CastExpressionSyntax
                or ArrayTypeSyntax
                or NullableTypeSyntax
                or LocalFunctionStatementSyntax
                or BinaryExpressionSyntax)
            {
                Reject(node, "'dynamic' is not allowed in Mailien sandbox scripts.");
            }
        }
        base.VisitIdentifierName(node);
    }
}
