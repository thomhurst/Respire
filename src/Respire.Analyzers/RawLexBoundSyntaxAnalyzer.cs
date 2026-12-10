using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Respire.Analyzers;

/// <summary>Flags Redis range syntax in a string that becomes an inclusive lex boundary.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class RawLexBoundSyntaxAnalyzer : DiagnosticAnalyzer
{
    internal const string ReplacementProperty = "Replacement";
    internal const string MemberProperty = "Member";

    internal static readonly DiagnosticDescriptor Rule = new(
        DiagnosticIds.RawLexBoundSyntax, "Use RespireLexBound members for Redis range syntax",
        "The string \"{0}\" becomes an inclusive bound for that exact member, not {1}; use {2}",
        DiagnosticIds.Category, DiagnosticSeverity.Warning, isEnabledByDefault: true,
        description: "A string converts to an inclusive RespireLexBound for that exact member. Redis range syntax "
            + "such as \"(a\", \"[a\", \"-\" and \"+\" is not interpreted, so the query runs with a different range "
            + "and returns wrong results.",
        helpLinkUri: "https://respire.tomlonghurst.dev/docs/diagnostics/RESP014");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
    {
        get;
    } = ImmutableArray.Create(Rule);

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterOperationAction(AnalyzeConversion, OperationKind.Conversion);
        context.RegisterOperationAction(AnalyzeRange, OperationKind.ObjectCreation);
    }

    private static void AnalyzeConversion(OperationAnalysisContext context)
    {
        var conversion = (IConversionOperation)context.Operation;

        if (conversion.OperatorMethod is { MethodKind: MethodKind.Conversion } method && IsLexBound(method.ContainingType)
            && method.Parameters.Length == 1 && method.Parameters[0].Type.SpecialType == SpecialType.System_String)
        {
            Report(context, conversion.Operand);
        }
    }

    // RespireLexRange(string, string) converts both arguments to inclusive bounds.
    private static void AnalyzeRange(OperationAnalysisContext context)
    {
        var creation = (IObjectCreationOperation)context.Operation;

        if (creation.Constructor?.ContainingType is not { Name: "RespireLexRange" } type || !IsRespireType(type))
        {
            return;
        }

        foreach (var argument in creation.Arguments)
        {
            if (argument.Parameter?.Type.SpecialType == SpecialType.System_String)
            {
                Report(context, argument.Value);
            }
        }
    }

    private static void Report(OperationAnalysisContext context, IOperation value)
    {
        while (value is IConversionOperation { IsImplicit: true } implicitConversion)
        {
            value = implicitConversion.Operand;
        }

        if (value.ConstantValue is not { HasValue: true, Value: string text } || !TryClassify(text, out var meaning, out var replacement, out var member))
        {
            return;
        }

        var properties = ImmutableDictionary<string, string?>.Empty
            .Add(ReplacementProperty, replacement)
            .Add(MemberProperty, member);
        var suggestion = member is null ? $"RespireLexBound.{replacement}" : $"RespireLexBound.{replacement}(...)";
        context.ReportDiagnostic(Diagnostic.Create(Rule, value.Syntax.GetLocation(), properties, text, meaning, suggestion));
    }

    internal static bool TryClassify(string text, out string meaning, out string replacement, out string? member)
    {
        switch (text)
        {
            case "-":
                (meaning, replacement, member) = ("negative infinity", "Min", null);
                return true;
            case "+":
                (meaning, replacement, member) = ("positive infinity", "Max", null);
                return true;
        }

        if (text.Length > 0 && text[0] == '(')
        {
            (meaning, replacement, member) = ("an exclusive bound", "Exclusive", text.Substring(1));
            return true;
        }

        if (text.Length > 0 && text[0] == '[')
        {
            (meaning, replacement, member) = ("an explicit inclusive bound", "Inclusive", text.Substring(1));
            return true;
        }

        (meaning, replacement, member) = (string.Empty, string.Empty, null);
        return false;
    }

    private static bool IsLexBound(INamedTypeSymbol type) => type.Name == "RespireLexBound" && IsRespireType(type);

    private static bool IsRespireType(INamedTypeSymbol type)
        => type.ContainingType is null && type.ContainingNamespace is { Name: "Respire", ContainingNamespace.IsGlobalNamespace: true };
}
