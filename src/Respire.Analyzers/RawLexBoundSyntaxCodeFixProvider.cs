using System.Collections.Immutable;
using System.Composition;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Simplification;

namespace Respire.Analyzers;

/// <summary>Replaces Redis range syntax in a string with the matching <c>RespireLexBound</c> member.</summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(RawLexBoundSyntaxCodeFixProvider)), Shared]
public sealed class RawLexBoundSyntaxCodeFixProvider : CodeFixProvider
{
    public override ImmutableArray<string> FixableDiagnosticIds
    {
        get;
    } = ImmutableArray.Create(DiagnosticIds.RawLexBoundSyntax);

    public override FixAllProvider GetFixAllProvider() => WellKnownFixAllProviders.BatchFixer;

    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);

        if (root is null)
        {
            return;
        }

        foreach (var diagnostic in context.Diagnostics)
        {
            if (!diagnostic.Properties.TryGetValue(RawLexBoundSyntaxAnalyzer.ReplacementProperty, out var replacement)
                || replacement is null
                || root.FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true) is not ExpressionSyntax node)
            {
                continue;
            }

            diagnostic.Properties.TryGetValue(RawLexBoundSyntaxAnalyzer.MemberProperty, out var member);
            var title = $"Use RespireLexBound.{replacement}";
            var bound = SyntaxFactory.MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression,
                SyntaxFactory.ParseExpression("global::Respire.RespireLexBound"), SyntaxFactory.IdentifierName(replacement))
                .WithAdditionalAnnotations(Simplifier.Annotation);
            ExpressionSyntax updated = member is null
                ? bound
                : SyntaxFactory.InvocationExpression(bound, SyntaxFactory.ArgumentList(SyntaxFactory.SingletonSeparatedList(
                    SyntaxFactory.Argument(SyntaxFactory.LiteralExpression(SyntaxKind.StringLiteralExpression,
                        SyntaxFactory.Literal(member))))));
            updated = updated.WithTriviaFrom(node);
            var document = context.Document.WithSyntaxRoot(
                await ReplaceAsync(context.Document, root, node, updated, context.CancellationToken).ConfigureAwait(false));
            // One equivalence key lets fix-all replace every kind of bound in a single pass.
            context.RegisterCodeFix(CodeAction.Create(title, _ => Task.FromResult(document), DiagnosticIds.RawLexBoundSyntax), diagnostic);
        }
    }

    // A named argument of RespireLexRange(string, string) keeps compiling only when its name matches the
    // bound constructor's parameter at the same position, because the fixed call binds to that constructor.
    // A parenthesized, null-forgiving, checked or unchecked string such as minimum: ("-"), minimum: "-"! or
    // minimum: checked("-") still sits in that argument, so walk out of those wrappers.
    private static async Task<SyntaxNode> ReplaceAsync(
        Document document, SyntaxNode root, ExpressionSyntax node, ExpressionSyntax updated, CancellationToken cancellationToken)
    {
        SyntaxNode outer = node;

        while (outer.Parent is ParenthesizedExpressionSyntax
            or CheckedExpressionSyntax
            or PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression })
        {
            outer = outer.Parent;
        }

        if (outer.Parent is not ArgumentSyntax { Parent: ArgumentListSyntax { Parent: BaseObjectCreationExpressionSyntax creation } arguments }
            || !arguments.Arguments.Any(static argument => argument.NameColon is not null))
        {
            return root.ReplaceNode(node, updated);
        }

        var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);

        if (model?.GetSymbolInfo(creation, cancellationToken).Symbol is not IMethodSymbol constructor
            || FindBoundConstructor(constructor) is not { } target)
        {
            return root.ReplaceNode(node, updated);
        }

        var renamed = creation.ReplaceNodes(
            arguments.Arguments.Where(static argument => argument.NameColon is not null).Concat<SyntaxNode>([node]),
            (original, rewritten) =>
            {
                if (original == node)
                {
                    return updated;
                }

                var argument = (ArgumentSyntax)rewritten;
                var parameter = constructor.Parameters.FirstOrDefault(
                    candidate => candidate.Name == ((ArgumentSyntax)original).NameColon!.Name.Identifier.ValueText);

                if (parameter is null)
                {
                    return argument;
                }

                var name = target.Parameters[parameter.Ordinal].Name;

                return argument.WithNameColon(argument.NameColon!.WithName(
                    SyntaxFactory.IdentifierName(name).WithTriviaFrom(argument.NameColon.Name)));
            });

        return root.ReplaceNode(creation, renamed);
    }

    // Only Respire.RespireLexRange(string, string) switches to its bound constructor. A user type with a
    // similar constructor pair keeps its argument names, because renaming them would bind a different overload.
    private static IMethodSymbol? FindBoundConstructor(IMethodSymbol constructor)
    {
        if (!IsRespireType(constructor.ContainingType, "RespireLexRange")
            || constructor.Parameters.Length == 0
            || !constructor.Parameters.All(static parameter => parameter.Type.SpecialType == SpecialType.System_String))
        {
            return null;
        }

        return constructor.ContainingType.InstanceConstructors.FirstOrDefault(candidate =>
            candidate.Parameters.Length == constructor.Parameters.Length
            && candidate.Parameters.All(static parameter =>
                parameter.Type is INamedTypeSymbol type && IsRespireType(type, "RespireLexBound")));
    }

    private static bool IsRespireType(INamedTypeSymbol type, string name)
        => type.Name == name
            && type.ContainingType is null
            && type.ContainingNamespace is { Name: "Respire", ContainingNamespace.IsGlobalNamespace: true };
}
