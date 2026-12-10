namespace Respire.Analyzers;

/// <summary>Diagnostic ids shipped with the Respire package.</summary>
public static class DiagnosticIds
{
    /// <summary>A pooled <c>RespireResult</c>/<c>RespireLease</c> is never disposed.</summary>
    public const string UndisposedPooledResult = "RESP001";

    /// <summary>A <c>RespirePending{T}</c> is read before its batch/transaction is flushed.</summary>
    public const string PendingReadBeforeFlush = "RESP002";

    /// <summary>A <c>[RespireCommands]</c> interface or method cannot be generated.</summary>
    public const string InvalidGeneratedCommand = "RESP003";

    /// <summary>A <c>[RespireHash]</c> model cannot be generated.</summary>
    public const string InvalidGeneratedHash = "RESP004";

    /// <summary>A <c>[RespireJson]</c> model cannot be generated.</summary>
    public const string InvalidGeneratedJson = "RESP005";

    /// <summary>A generated Search schema has an incompatible model, field or option.</summary>
    public const string InvalidGeneratedSearch = "RESP006";

    /// <summary>A StackExchange.Redis method can be migrated to Respire.</summary>
    public const string StackExchangeMigration = "RESP007";

    /// <summary>A StackExchange.Redis call requires manual migration.</summary>
    public const string StackExchangeManualMigration = "RESP008";

    /// <summary>A Respire task is synchronously consumed instead of awaited.</summary>
    public const string SyncOverAsync = "RESP009";

    /// <summary>A client is created with a short operation-scoped lifetime.</summary>
    public const string ShortLivedClient = "RESP010";

    /// <summary>A collection read can return an unbounded number of items.</summary>
    public const string UnboundedRead = "RESP011";

    /// <summary>A subscription consumer blocks its processing thread.</summary>
    public const string BlockingSubscriptionHandler = "RESP012";

    /// <summary>A script's Lua source is built from run-time values.</summary>
    public const string DynamicScriptSource = "RESP013";

    /// <summary>A string with Redis range syntax becomes an inclusive lex boundary for that exact member.</summary>
    public const string RawLexBoundSyntax = "RESP014";

    internal const string Category = "Respire";
}
