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
            var document = context.Document.WithSyntaxRoot(root.ReplaceNode(node, updated));
            // One equivalence key lets fix-all replace every kind of bound in a single pass.
            context.RegisterCodeFix(CodeAction.Create(title, _ => Task.FromResult(document), DiagnosticIds.RawLexBoundSyntax), diagnostic);
        }
    }
}
