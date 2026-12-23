using Respire.Internal;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests;

public class ServerErrorReplyTests
{
    [Test]
    // Redis 7 and later, and Valkey.
    [Arguments("ERR unknown command 'DELEX', with args beginning with: 'key' 'IFEQ' ")]
    // Redis 6.0 and earlier.
    [Arguments("ERR unknown command `DELEX`, with args beginning with: `key`, ")]
    // Azure Managed Redis, and Garnet 2.2.15.
    [Arguments("ERR unknown command 'DELEX'")]
    // Garnet 2.2.12 and earlier.
    [Arguments("ERR unknown command")]
    [Arguments("ERR unknown subcommand 'ID'. Try CLIENT HELP.")]
    // Redis 6.2 and earlier, and KeyDB.
    [Arguments("ERR Unknown subcommand or wrong number of arguments for 'ID'. Try CLIENT HELP.")]
    public async Task UnknownCommandIsRecognizedInEveryServerWording(string message)
        => await Assert.That(ServerErrorReply.IsUnknownCommand(message)).IsTrue();

    [Test]
    [Arguments("")]
    [Arguments("ERR syntax error")]
    [Arguments("ERR Unknown Redis command called from script")]
    [Arguments("ERR proxy failed after unknown command")]
    [Arguments("NOPERM this user has no permissions to run the 'delex' command")]
    public async Task OtherErrorsAreNotAnUnknownCommand(string message)
        => await Assert.That(ServerErrorReply.IsUnknownCommand(message)).IsFalse();

    [Test]
    [Arguments("ERR syntax error", true)]
    [Arguments("ERR syntax error, LIMIT is only supported in combination with either BYSCORE or BYLEX", false)]
    [Arguments("ERR proxy reported syntax error after forwarding", false)]
    public async Task SyntaxErrorMatchesOnlyTheExactReply(string message, bool expected)
        => await Assert.That(ServerErrorReply.IsSyntaxError(message)).IsEqualTo(expected);

    [Test]
    [Arguments("NOPERM this user has no permissions to run the 'role' command", true)]
    [Arguments("ERR NOPERM denied", false)]
    public async Task PermissionDeniedMatchesTheErrorCode(string message, bool expected)
        => await Assert.That(ServerErrorReply.IsPermissionDenied(message)).IsEqualTo(expected);
}
