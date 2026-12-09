using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Respire.Analyzers;

/// <summary>Identifies scripts whose Lua source is built from run-time values.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class DynamicScriptSourceAnalyzer : DiagnosticAnalyzer
{
    internal static readonly DiagnosticDescriptor Rule = new(
        DiagnosticIds.DynamicScriptSource, "Create scripts from constant source",
        "Script source is built from run-time values; pass changing values through KEYS and ARGV and create the script once",
        DiagnosticIds.Category, DiagnosticSeverity.Warning, isEnabledByDefault: true,
        description: "The server compiles and caches each distinct script source. Building the source per call, "
            + "for example with interpolation or concatenation, loads and compiles a new script every time. Before Redis 7.4 "
            + "this grows server memory until SCRIPT FLUSH; later versions evict least recently used scripts, including reused ones.",
        helpLinkUri: "https://respire.tomlonghurst.dev/docs/diagnostics/RESP013");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
    {
        get;
    } = ImmutableArray.Create(Rule);

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterOperationAction(Analyze, OperationKind.Invocation);
    }

    private static void Analyze(OperationAnalysisContext context)
    {
        var call = (IInvocationOperation)context.Operation;
        var method = call.TargetMethod;

        if (method.Name != "Create" || !method.IsStatic
            || method.ContainingType is not { Name: "RespireScript" } type
            || type.ContainingNamespace.ToDisplayString() != "Respire")
        {
            return;
        }

        var source = call.Arguments.FirstOrDefault(argument => argument.Parameter?.Name == "source")?.Value;

        if (source is null || !IsBuiltAtRunTime(source) || RunsOnce(context.ContainingSymbol, call))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(Rule, source.Syntax.GetLocation()));
    }

    private static bool IsBuiltAtRunTime(IOperation value)
    {
        while (value is IConversionOperation conversion)
        {
            value = conversion.Operand;
        }

        if (value.ConstantValue.HasValue)
        {
            return false;
        }

        return value switch
        {
            IInterpolatedStringOperation => true,
            IBinaryOperation { OperatorKind: BinaryOperatorKind.Add } => true,
            IInvocationOperation { TargetMethod: { ContainingType.SpecialType: SpecialType.System_String } target }
                => target.Name is "Format" or "Concat" or "Join" or "Replace",
            _ => false,
        };
    }

    // Static initializers run once per type, so the source cannot vary between calls.
    private static bool RunsOnce(ISymbol owner, IOperation call)
    {
        var isStaticInitializer = owner switch
        {
            IFieldSymbol field => field.IsStatic,
            IPropertySymbol property => property.IsStatic,
            IMethodSymbol { MethodKind: MethodKind.StaticConstructor } => true,
            _ => false,
        };

        if (!isStaticInitializer)
        {
            return false;
        }

        for (var parent = call.Parent; parent is not null; parent = parent.Parent)
        {
            if (parent is IAnonymousFunctionOperation or ILocalFunctionOperation)
            {
                return false;
            }
        }

        return true;
    }
}
