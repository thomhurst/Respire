// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections;
using System.Reflection;
using System.Text;
using System.Threading.Channels;
using MessagePack.SignalR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.SignalR.Protocol;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Respire.DependencyInjection;
using StackExchange.Redis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.SignalR.Tests;

// Scenarios adapted from Microsoft's MIT-licensed backplane functional tests.
// dotnet/aspnetcore v8.0.31: src/SignalR/server/Specification.Tests/src/ScaleoutHubLifetimeManagerTests.cs.
// Each case runs two real SignalR servers and multiple clients over an owned Redis server.
[ClassDataSource<RedisTestContainer>(Shared = SharedType.PerTestSession)]
public class BackplaneIntegrationTests(RedisTestContainer fixture)
{
    [Test]
    [Arguments(false, false, false)]
    [Arguments(true, false, false)]
    [Arguments(false, true, false)]
    [Arguments(true, true, false)]
    [Arguments(false, false, true)]
    [Arguments(true, false, true)]
    [Arguments(false, true, true)]
    [Arguments(true, true, true)]
    public async Task ManagerShutdownHasConsistentFailureAcrossWriteBoundary(bool duringWrite, bool cancelCaller, bool disconnect)
    {
        await using var host = await BackplaneHost.StartAsync(fixture.ConnectionString, Guid.NewGuid().ToString("N"), false, false);
        using var caller = new CancellationTokenSource();
        using var disconnected = new CancellationTokenSource();

        async Task StopAsync()
        {
            if (cancelCaller)
            {
                caller.Cancel();
            }

            var disposing = ((IAsyncDisposable)host.Manager).DisposeAsync().AsTask();

            if (disconnect)
            {
                disconnected.Cancel();
            }

            await disposing;
        }

        var connection = new ShutdownBoundaryConnection(disconnected.Token, duringWrite, StopAsync);
        await host.Manager.OnConnectedAsync(connection);
        var pending = host.Manager.InvokeConnectionAsync<int>(connection.ConnectionId, "answer", [], caller.Token);

        if (!duringWrite)
        {
            await StopAsync();
        }

        if (cancelCaller)
        {
            var error = await Assert.That(async () => await pending.WaitAsync(TimeSpan.FromSeconds(10))).Throws<OperationCanceledException>();
            await Assert.That(error!.CancellationToken).IsEqualTo(caller.Token);
            await Assert.That(pending.IsCanceled).IsTrue();
        }
        else
        {
            var error = await Assert.That(async () => await pending.WaitAsync(TimeSpan.FromSeconds(10))).ThrowsExactly<HubException>();
            await Assert.That(error!.Message).IsEqualTo("SignalR backplane disposed.");
            await Assert.That(pending.IsFaulted).IsTrue();
        }

        await Assert.That(connection.InvocationId).IsNotEmpty();
        await Assert.That(host.Manager.TryGetReturnType(connection.InvocationId, out _)).IsFalse();
        await Assert.That(PendingClientResults(host.Manager)).IsEqualTo(0);
        var client = host.Application.Services.GetRequiredService<RespireClient>();
        await Assert.That(await client.PingAsync()).IsGreaterThanOrEqualTo(TimeSpan.Zero);
    }

    private sealed class ShutdownBoundaryConnection(CancellationToken disconnected, bool duringWrite, Func<Task> stop)
        : HubConnectionContext(new DefaultConnectionContext(Guid.NewGuid().ToString("N")), new(), NullLoggerFactory.Instance)
    {
        public override CancellationToken ConnectionAborted => disconnected;

        internal string InvocationId
        {
            get; private set;
        } = "";

        public override async ValueTask WriteAsync(HubMessage message, CancellationToken cancellationToken = default)
        {
            InvocationId = ((InvocationMessage)message).InvocationId!;

            if (!duringWrite)
            {
                return;
            }
            // Join real manager shutdown inside the virtual write, before the initial-send catch executes.
            await stop();
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task LocalDisconnectHasConsistentFailureAcrossWriteBoundary(bool duringWrite, bool cancelCaller)
    {
        await using var host = await BackplaneHost.StartAsync(fixture.ConnectionString, Guid.NewGuid().ToString("N"), false, false);
        await using var positive = await host.ConnectAsync("positive", false);
        using var answer = positive.Connection.On("answer", [], static (_, _) => Task.FromResult<object?>(7), null!);
        using var caller = new CancellationTokenSource();
        using var disconnected = new CancellationTokenSource();

        void Cancel()
        {
            if (cancelCaller)
            {
                caller.Cancel();
            }

            disconnected.Cancel();
        }

        var connection = new WriteBoundaryConnection(disconnected.Token, duringWrite, Cancel);
        await host.Manager.OnConnectedAsync(connection);

        try
        {
            var pending = host.Manager.InvokeConnectionAsync<int>(connection.ConnectionId, "answer", [], caller.Token);

            if (!duringWrite)
            {
                Cancel();
            }

            if (cancelCaller)
            {
                var error = await Assert.That(async () => await pending).Throws<OperationCanceledException>();
                await Assert.That(error!.CancellationToken).IsEqualTo(caller.Token);
                await Assert.That(pending.IsCanceled).IsTrue();
            }
            else
            {
                var error = await Assert.That(async () => await pending).ThrowsExactly<IOException>();
                await Assert.That(error!.Message).Contains("disconnected");
                await Assert.That(pending.IsFaulted).IsTrue();
            }

            await Assert.That(connection.InvocationId).IsNotEmpty();
            await Assert.That(host.Manager.TryGetReturnType(connection.InvocationId, out _)).IsFalse();
        }
        finally { Cancel(); await host.Manager.OnDisconnectedAsync(connection); }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Assert.That(await host.Manager.InvokeConnectionAsync<int>(positive.Id, "answer", [], deadline.Token)).IsEqualTo(7);
    }

    private sealed class WriteBoundaryConnection(CancellationToken disconnected, bool duringWrite, Action cancel)
        : HubConnectionContext(new DefaultConnectionContext(Guid.NewGuid().ToString("N")), new(), NullLoggerFactory.Instance)
    {
        public override CancellationToken ConnectionAborted => disconnected;

        internal string InvocationId
        {
            get; private set;
        } = "";

        public override ValueTask WriteAsync(HubMessage message, CancellationToken cancellationToken = default)
        {
            InvocationId = ((InvocationMessage)message).InvocationId!;

            if (!duringWrite)
            {
                return ValueTask.CompletedTask;
            }
            // Deterministically cancel after the manager's lookup, inside the actual virtual write boundary.
            cancel();
            return ValueTask.FromCanceled(cancellationToken);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AlreadyCancelledClientResultRetainsCallerToken(bool local)
    {
        var prefix = Guid.NewGuid().ToString("N");
        await using var first = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        await using var second = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        await using var client = await (local ? first : second).ConnectAsync("client", false);
        using var answer = client.Connection.On("answer", [], static (_, _) => Task.FromResult<object?>(7), null!);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var pending = first.Manager.InvokeConnectionAsync<int>(client.Id, "answer", [], cancellation.Token);
        var error = await Assert.That(async () => await pending).Throws<OperationCanceledException>();
        await Assert.That(error!.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(pending.IsCanceled).IsTrue();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Assert.That(await first.Manager.InvokeConnectionAsync<int>(client.Id, "answer", [], deadline.Token)).IsEqualTo(7);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CallerCancellationCannotRetainRemoteResultState(bool microsoftCaller)
    {
        var prefix = Guid.NewGuid().ToString("N");
        await using var first = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, microsoftCaller, false);
        await using var second = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false,
            remoteResultTimeout: TimeSpan.FromMilliseconds(500));
        await using var remote = await second.ConnectAsync("remote", false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = remote.Connection.On(
            "never",
            [],
            (_, _) =>
            {
                entered.TrySetResult();
                return release.Task;
            },
            null!
        );
        using var cancellation = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pending = first.Manager.InvokeConnectionAsync<int>(remote.Id, "never", [], cancellation.Token);

        try
        {
            await entered.Task.WaitAsync(deadline.Token);
            await Assert.That(PendingClientResults(second.Manager)).IsEqualTo(1);
            cancellation.Cancel();

            if (microsoftCaller)
            {
                await Assert.That(async () => await pending).ThrowsExactly<HubException>();
            }
            else
            {
                var error = await Assert.That(async () => await pending).Throws<OperationCanceledException>();
                await Assert.That(error!.CancellationToken).IsEqualTo(cancellation.Token);
                await Assert.That(pending.IsCanceled).IsTrue();
            }
            // The client handler remains blocked and connected. Only receiver expiry can retire this owner.
            while (PendingClientResults(second.Manager) != 0)
            {
                await Task.Delay(10, deadline.Token);
            }

            await second.Manager.SendConnectionAsync(remote.Id, "message", ["still-connected"]);
            await remote.ExpectAsync("still-connected");
        }
        finally { cancellation.Cancel(); release.TrySetResult(1); }
    }

    private static int PendingClientResults(HubLifetimeManager<BackplaneTestHub> manager)
    {
        var field = manager.GetType().GetField("_clientResultsManager", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Client results owner not found.");
        var results = field.GetValue(manager) ?? throw new InvalidOperationException("Client results owner is null.");
        var pending = results.GetType().GetField("_pendingInvocations", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Pending invocation index not found.");
        return pending.GetValue(results) is ICollection entries ? entries.Count
            : throw new InvalidOperationException("Pending invocation index is not a collection.");
    }

    [Test]
    public async Task LocalConnectionSendBypassesRedis()
    {
        var prefix = Guid.NewGuid().ToString("N");
        await using var host = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        await using var local = await host.ConnectAsync("local", false);
        await using var observer = await RespireClient.ConnectAsync(fixture.ConnectionString);
        var channel = prefix + typeof(BackplaneTestHub).FullName + ":connection:" + local.Id;
        await using var subscription = await observer.SubscribeAsync(channel);
        await host.Manager.SendConnectionAsync(local.Id, "message", ["local"]);
        await local.ExpectAsync("local");
        await observer.PublishAsync(channel, new byte[] { 42 });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var enumerator = subscription.GetAsyncEnumerator(deadline.Token);
        await Assert.That(await enumerator.MoveNextAsync()).IsTrue();
        await Assert.That(enumerator.Current.Payload.Span[0]).IsEqualTo((byte)42);
    }

    [Test]
    public async Task RemoteGroupRejoinRestoresDeliveryAfterUnsubscribeIsRejected()
    {
        string prefix = Guid.NewGuid().ToString("N");
        await using var sender = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        await using var owner = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false,
            commandHook: new RejectSubscriptionCommands());
        await using var peer = await owner.ConnectAsync("user", false);
        const string group = "group";

        await sender.Manager.AddToGroupAsync(peer.Id, group);
        await sender.Manager.SendGroupAsync(group, "message", ["before"]);
        await peer.ExpectAsync("before");

        await Assert.That(() => owner.Manager.RemoveFromGroupAsync(peer.Id, group))
            .ThrowsExactly<InvalidOperationException>();

        await sender.Manager.AddToGroupAsync(peer.Id, group);
        await sender.Manager.SendGroupAsync(group, "message", ["after"]);
        await peer.ExpectAsync("after");

        await sender.Manager.RemoveFromGroupAsync(peer.Id, group);
        var client = sender.Application.Services.GetRequiredService<RespireClient>();
        string channel = prefix + typeof(BackplaneTestHub).FullName + ":group:" + group;
        await Assert.That(await client.PublishAsync(channel, ReadOnlyMemory<byte>.Empty)).IsEqualTo(0);
    }

    [Test]
    public async Task IdleGroupUnsubscribesAfterTransientRejections()
    {
        string prefix = Guid.NewGuid().ToString("N");
        await using var host = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false,
            commandHook: new RejectSubscriptionCommands(rejectedUnsubscribes: 2));
        await using var peer = await host.ConnectAsync("user", false);
        await using var observer = await RespireClient.ConnectAsync(fixture.ConnectionString);
        const string group = "group";
        string channel = prefix + typeof(BackplaneTestHub).FullName + ":group:" + group;
        await host.Manager.AddToGroupAsync(peer.Id, group);
        var subscribers = await observer.Server.PubSubSubscriberCountsAsync([channel]);
        await Assert.That(subscribers[0].Subscribers).IsEqualTo(1L);

        await Assert.That(() => host.Manager.RemoveFromGroupAsync(peer.Id, group))
            .ThrowsExactly<InvalidOperationException>();

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        while (true)
        {
            subscribers = await observer.Server.PubSubSubscriberCountsAsync([channel], cancellationToken: deadline.Token);

            if (subscribers[0].Subscribers == 0)
            {
                break;
            }

            await Task.Delay(20, deadline.Token);
        }
    }

    [Test]
    public async Task BackplaneStartupRecoversWhenCleanupUnsubscribeIsRejected()
    {
        string prefix = Guid.NewGuid().ToString("N");
        var hook = new RejectSubscriptionCommands(rejectedSubscribeNumber: 4);
        await using var host = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false,
            commandHook: hook);
        var failedConnection = new HubConnectionContext(new DefaultConnectionContext("failed"), new(),
            NullLoggerFactory.Instance);

        await Assert.That(() => host.Manager.OnConnectedAsync(failedConnection)).ThrowsExactly<IOException>();
        await Assert.That(hook.UnsubscribeAttempts).IsGreaterThanOrEqualTo(3);

        await using var peer = await host.ConnectAsync("user", false);
        await host.Manager.SendAllAsync("message", ["after startup retry"]);
        await peer.ExpectAsync("after startup retry");
    }

    [Test]
    public async Task GroupNamesRemainCaseSensitiveAndRemovingMissingMembershipDoesNothing()
    {
        var prefix = Guid.NewGuid().ToString("N");
        await using var first = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        await using var second = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        await using var remote = await second.ConnectAsync("remote", false);
        await first.Manager.RemoveFromGroupAsync(remote.Id, "missing");
        await first.Manager.AddToGroupAsync(remote.Id, "Case");
        await first.Manager.AddToGroupAsync(remote.Id, "case");
        await first.Manager.SendGroupsAsync(["Case", "case"], "message", ["both"]);
        await remote.ExpectAsync("both");
        await remote.ExpectAsync("both");
        await first.Manager.RemoveFromGroupAsync(remote.Id, "Case");
        await first.Manager.SendGroupAsync("case", "message", ["remaining"]);
        await remote.ExpectAsync("remaining");
    }

    [Test]
    public async Task ClientResultsFromDifferentServersHaveDistinctOwners()
    {
        var prefix = Guid.NewGuid().ToString("N");
        await using var first = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        await using var second = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        await using var remote = await second.ConnectAsync("remote", false);
        using var handler = remote.Connection.On("answer", [typeof(int)], static (args, _) => Task.FromResult(args[0]), null!);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var outside = first.Manager.InvokeConnectionAsync<int>(remote.Id, "answer", [1], deadline.Token);
        var inside = second.Manager.InvokeConnectionAsync<int>(remote.Id, "answer", [2], deadline.Token);
        await Assert.That(await outside).IsEqualTo(1);
        await Assert.That(await inside).IsEqualTo(2);
    }

    [Test]
    public async Task DisconnectForwardsPendingClientResultError()
    {
        var prefix = Guid.NewGuid().ToString("N");
        await using var first = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        await using var second = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        await using var remote = await second.ConnectAsync("remote", false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = remote.Connection.On(
            "pending",
            [],
            (_, _) =>
            {
                entered.TrySetResult();
                return release.Task;
            },
            null!
        );
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pending = first.Manager.InvokeConnectionAsync<int>(remote.Id, "pending", [], deadline.Token);

        try
        {
            await entered.Task.WaitAsync(deadline.Token);
            await remote.Connection.SendAsync("Disconnect", deadline.Token);
            await Assert.That(async () => await pending).ThrowsExactly<HubException>();
        }
        finally { release.TrySetResult(1); }
    }

    [Test]
    public async Task GroupSendExcludesConnectionAddedDuringFirstWrite()
    {
        await using var host = await BackplaneHost.StartAsync(fixture.ConnectionString, Guid.NewGuid().ToString("N"), false, false);
        var manager = host.Manager;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateMessages = Channel.CreateUnbounded<SerializedHubMessage>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var first = new GroupWriteConnection("connection-1", _ =>
        {
            if (!started.TrySetResult())
            {
                return;
            }

            // Hold the virtual write call itself so fan-out cannot advance its enumeration.
            resume.Task.WaitAsync(deadline.Token).GetAwaiter().GetResult();
        });
        var late = new GroupWriteConnection("connection-2", message => lateMessages.Writer.TryWrite(message));

        var timings = new StepTimings();

        try
        {
            await timings.RunAsync("connect first", () => manager.OnConnectedAsync(first));
            await timings.RunAsync("connect late", () => manager.OnConnectedAsync(late));
            await timings.RunAsync("add first to group", () => manager.AddToGroupAsync(first.ConnectionId, "group", deadline.Token));

            try
            {
                await timings.RunAsync("send before join",
                    () => manager.SendGroupAsync("group", "message", ["before-join"], deadline.Token));
                await timings.RunAsync("wait for first write", () => started.Task.WaitAsync(deadline.Token));
                await timings.RunAsync("add late to group", () => manager.AddToGroupAsync(late.ConnectionId, "group", deadline.Token));
            }
            finally
            {
                resume.TrySetResult();
            }

            // The next message is processed on the same group subscription.
            await timings.RunAsync("send after join",
                () => manager.SendGroupAsync("group", "message", ["after-join"], deadline.Token));
            var received = await timings.RunAsync("receive after join",
                () => lateMessages.Reader.ReadAsync(deadline.Token).AsTask());
            var payload = Encoding.UTF8.GetString(received.GetSerializedMessage(new JsonHubProtocol()).Span);
            await Assert.That(payload).Contains("after-join");
        }
        catch (OperationCanceledException error) when (deadline.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Group send passed its deadline.{Environment.NewLine}{await timings.DescribeAsync(fixture.ConnectionString)}", error);
        }
    }

    private sealed class GroupWriteConnection(string id, Action<SerializedHubMessage> receive)
        : HubConnectionContext(new DefaultConnectionContext(id), new(), NullLoggerFactory.Instance)
    {
        public override ValueTask WriteAsync(SerializedHubMessage message, CancellationToken cancellationToken = default)
        {
            receive(message);
            return ValueTask.CompletedTask;
        }
    }

    [Test]
    [Arguments(false, false, false, false)]
    [Arguments(false, false, false, true)]
    [Arguments(false, true, false, false)]
    [Arguments(false, true, false, true)]
    [Arguments(true, false, false, false)]
    [Arguments(true, false, false, true)]
    [Arguments(false, false, true, false)]
    [Arguments(false, false, true, true)]
    public async Task BroadcastConnectionGroupAndUserRouting(bool firstMicrosoft, bool secondMicrosoft,
        bool sharded, bool messagePack)
    {
        var prefix = Guid.NewGuid().ToString("N") + ":";
        await using var first = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, firstMicrosoft, sharded);
        await using var second = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, secondMicrosoft, sharded);
        await using var local = await first.ConnectAsync("alice", messagePack);
        await using var remote = await second.ConnectAsync("alice", messagePack);
        await using var other = await second.ConnectAsync("bob", messagePack);
        var sender = first.Manager;

        await sender.SendAllAsync("message", ["all"]);
        await local.ExpectAsync("all");
        await remote.ExpectAsync("all");
        await other.ExpectAsync("all");
        await sender.SendAllExceptAsync("message", ["except"], [local.Id]);
        await remote.ExpectAsync("except");
        await other.ExpectAsync("except");
        await sender.SendConnectionAsync(remote.Id, "message", ["connection"]);
        await remote.ExpectAsync("connection");
        await sender.SendUserAsync("alice", "message", ["user"]);
        await local.ExpectAsync("user");
        await remote.ExpectAsync("user");
        await sender.SendConnectionsAsync([local.Id, other.Id], "message", ["connections"]);
        await local.ExpectAsync("connections");
        await other.ExpectAsync("connections");

        // Remote membership completion acknowledges a live subscription before the next publish.
        // Join both connections before sending because Microsoft's backplane enumerates live membership during writes.
        await sender.AddToGroupAsync(remote.Id, "group");
        await sender.AddToGroupAsync(remote.Id, "group");
        await sender.AddToGroupAsync(other.Id, "group");
        await sender.SendGroupAsync("group", "message", ["group"]);
        await remote.ExpectAsync("group");
        await other.ExpectAsync("group");
        await sender.SendGroupExceptAsync("group", "message", ["group-except"], [remote.Id]);
        await other.ExpectAsync("group-except");
        await sender.RemoveFromGroupAsync(other.Id, "group");
        await sender.SendGroupsAsync(["group", ""], "message", ["groups"]);
        await remote.ExpectAsync("groups");
        await sender.SendUsersAsync(["alice", "bob"], "message", ["users"]);
        await local.ExpectAsync("users");
        await remote.ExpectAsync("users");
        await other.ExpectAsync("users");
        await sender.SendAllAsync("message", ["end"]);
        await local.ExpectAsync("end");
        await remote.ExpectAsync("end");
        await other.ExpectAsync("end");
        await Assert.That(local.Messages.Reader.TryRead(out _)).IsFalse();
        await Assert.That(remote.Messages.Reader.TryRead(out _)).IsFalse();
        await Assert.That(other.Messages.Reader.TryRead(out _)).IsFalse();
    }

    [Test]
    [Arguments(false, false, false, false)]
    [Arguments(false, false, false, true)]
    [Arguments(false, true, false, false)]
    [Arguments(false, true, false, true)]
    [Arguments(true, false, false, false)]
    [Arguments(true, false, false, true)]
    [Arguments(false, false, true, false)]
    [Arguments(false, false, true, true)]
    public async Task RemoteClientResultsRoundTrip(bool firstMicrosoft, bool secondMicrosoft,
        bool sharded, bool messagePack)
    {
        var prefix = Guid.NewGuid().ToString("N") + ":";
        await using var first = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, firstMicrosoft, sharded);
        await using var second = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, secondMicrosoft, sharded);
        await using var local = await first.ConnectAsync("local", messagePack);
        await using var remote = await second.ConnectAsync("remote", messagePack);
        using var handler = remote.Connection.On("answer", [typeof(string)],
            static (arguments, _) => Task.FromResult<object?>(((string)arguments[0]!).Length), null!);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Assert.That(await first.Manager.InvokeConnectionAsync<int>(remote.Id, "answer", ["hello"], deadline.Token)).IsEqualTo(5);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RemoteClientResultFailuresAndLateCancellationLeaveNextInvocationUsable(bool messagePack)
    {
        var prefix = Guid.NewGuid().ToString("N");
        await using var first = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        await using var second = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        await using var remote = await second.ConnectAsync("remote", messagePack);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Assert.That(async () => await first.Manager.InvokeConnectionAsync<int>("missing", "answer", [], deadline.Token))
            .ThrowsExactly<IOException>();
        using var wrong = remote.Connection.On("wrong", [], static (_, _) => Task.FromResult<object?>("wrong"), null!);
        await Assert.That(async () => await first.Manager.InvokeConnectionAsync<int>(remote.Id, "wrong", [], deadline.Token))
            .ThrowsExactly<HubException>();
        using var error = remote.Connection.On("error", [], static (_, _) => Task.FromException<object?>(new InvalidOperationException("client error")), null!);
        await Assert.That(async () => await first.Manager.InvokeConnectionAsync<int>(remote.Id, "error", [], deadline.Token))
            .ThrowsExactly<HubException>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var late = remote.Connection.On(
            "late",
            [],
            (_, _) =>
            {
                entered.TrySetResult();
                return release.Task;
            },
            null!
        );
        using var cancellation = new CancellationTokenSource();
        var pending = first.Manager.InvokeConnectionAsync<int>(remote.Id, "late", [], cancellation.Token);

        try
        {
            await entered.Task.WaitAsync(deadline.Token);
            cancellation.Cancel();
            var cancelled = await Assert.That(async () => await pending).Throws<OperationCanceledException>();
            await Assert.That(cancelled!.CancellationToken).IsEqualTo(cancellation.Token);
            await Assert.That(pending.IsCanceled).IsTrue();
        }
        finally { cancellation.Cancel(); release.TrySetResult(99); }

        using var answer = remote.Connection.On("answer", [], static (_, _) => Task.FromResult<object?>(7), null!);
        await Assert.That(await first.Manager.InvokeConnectionAsync<int>(remote.Id, "answer", [], deadline.Token)).IsEqualTo(7);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    public async Task HealthyServerKeepsSlowClientResultAlive(bool microsoftOwner, bool sharded)
    {
        var prefix = Guid.NewGuid().ToString("N");
        await using var first = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, sharded);
        await using var second = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, microsoftOwner, sharded);
        await using var remote = await second.ConnectAsync("remote", false);
        using var handler = remote.Connection.On("slow", [], async (_, _) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(7));
            return (object?)42;
        }, null!);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await Assert.That(await first.Manager.InvokeConnectionAsync<int>(remote.Id, "slow", [], cancellation.Token)).IsEqualTo(42);
        await Assert.That(PendingClientResults(first.Manager)).IsEqualTo(0);
        using var next = remote.Connection.On("next", [], static (_, _) => Task.FromResult<object?>(7), null!);
        await Assert.That(await first.Manager.InvokeConnectionAsync<int>(remote.Id, "next", [], cancellation.Token)).IsEqualTo(7);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task LosingOwningServerFailsPendingClientResult(bool sharded, bool messagePack)
        => await AssertOwningServerLossAsync(fixture.ConnectionString, sharded, messagePack);

    internal static async Task AssertOwningServerLossAsync(string connectionString, bool sharded, bool messagePack, bool cluster = false)
    {
        var prefix = Guid.NewGuid().ToString("N");
        await using var first = await BackplaneHost.StartAsync(connectionString, prefix, false, sharded, cluster: cluster);
        await using var second = await BackplaneHost.StartAsync(connectionString, prefix, false, sharded,
            remoteResultTimeout: TimeSpan.FromMinutes(1), cluster: cluster);
        await using var remote = await second.ConnectAsync("remote", messagePack);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = remote.Connection.On(
            "pending",
            [],
            (_, _) =>
            {
                entered.TrySetResult();
                return release.Task;
            },
            null!
        );
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var pending = first.Manager.InvokeConnectionAsync<int>(remote.Id, "pending", [], cancellation.Token);

        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // Client delivery no longer waits for the first heartbeat. Establish that
            // the caller has enabled failure detection before simulating owner loss.
            await WaitForClientResultHeartbeatAsync(first.Manager, cancellation.Token);
            // Sever the backplane before stopping the host: no disconnect, disposal, or
            // timeout completion can reach the caller, just as with an abrupt process exit.
            await second.Application.Services.GetRequiredService<RespireClient>().DisposeAsync();
            await second.Application.StopAsync();
            var error = await Assert.That(async () => await pending.WaitAsync(TimeSpan.FromSeconds(10)))
                .ThrowsExactly<HubException>();
            await Assert.That(error!.Message).Contains("server is unavailable");
            await Assert.That(PendingClientResults(first.Manager)).IsEqualTo(0);
            await Assert.That(cancellation.IsCancellationRequested).IsFalse();
        }
        finally { cancellation.Cancel(); release.TrySetResult(1); }
    }

    private static async Task WaitForClientResultHeartbeatAsync(HubLifetimeManager<BackplaneTestHub> manager,
        CancellationToken cancellationToken)
    {
        var heartbeats = manager.GetType().GetField("_clientResultHeartbeats", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(manager)!;
        var pending = (IDictionary)heartbeats.GetType().GetField("_pending", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(heartbeats)!;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));

        while (true)
        {
            foreach (var entry in pending.Values)
            {
                var gate = entry!.GetType().GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(entry)!;

                lock ((System.Threading.Lock)gate)
                {
                    if (entry.GetType().GetField("_lastSeen", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(entry) is not null)
                    {
                        return;
                    }
                }
            }

            await Task.Delay(10, deadline.Token);
        }
    }

    [Test]
    public async Task DisposingManagerSettlesPendingClientResult()
    {
        var prefix = Guid.NewGuid().ToString("N");
        await using var first = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        await using var second = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        await using var remote = await second.ConnectAsync("remote", false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = remote.Connection.On(
            "pending",
            [],
            (_, _) =>
            {
                entered.TrySetResult();
                return release.Task;
            },
            null!
        );
        var pending = first.Manager.InvokeConnectionAsync<int>(remote.Id, "pending", [], CancellationToken.None);

        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await ((IAsyncDisposable)first.Manager).DisposeAsync();
            await Assert.That(async () => await pending).ThrowsExactly<HubException>();
            await Assert.That(async () => await first.Manager.InvokeConnectionAsync<int>(remote.Id, "pending", [], CancellationToken.None))
                .ThrowsExactly<ObjectDisposedException>();
        }
        finally { release.TrySetResult(1); }
    }

    [Test]
    public async Task DisposingOneHubManagerLeavesSharedClientUsable()
    {
        await using var host = await BackplaneHost.StartAsync(fixture.ConnectionString, Guid.NewGuid().ToString("N"), false, false);
        await using var peer = await host.ConnectAsync("user", false);
        var client = host.Application.Services.GetRequiredService<RespireClient>();
        await ((IAsyncDisposable)host.Manager).DisposeAsync();
        await Assert.That(await client.PingAsync()).IsGreaterThanOrEqualTo(TimeSpan.Zero);
        await Assert.That(async () => await host.Manager.SendAllAsync("message", ["disposed"]))
            .ThrowsExactly<ObjectDisposedException>();
    }

    [Test]
    public async Task MissingRemoteGroupWaitsHaveBoundedTimeoutAndCancellation()
    {
        await using var host = await BackplaneHost.StartAsync(fixture.ConnectionString, Guid.NewGuid().ToString("N"), false, false,
            TimeSpan.FromMilliseconds(100));
        await using var peer = await host.ConnectAsync("user", false);
        await Assert.That(async () => await host.Manager.AddToGroupAsync("missing", "group")).ThrowsExactly<TimeoutException>();
        using var cancellation = new CancellationTokenSource();
        var pending = host.Manager.AddToGroupAsync("missing", "group", cancellation.Token);
        cancellation.Cancel();
        await Assert.That(async () => await pending).Throws<OperationCanceledException>();
        await host.Manager.AddToGroupAsync(peer.Id, "group");
        await host.Manager.SendGroupAsync("group", "message", ["after"]);
        await peer.ExpectAsync("after");
    }

    private sealed class RejectSubscriptionCommands(int rejectedUnsubscribes = 1, int rejectedSubscribeNumber = 0)
        : RespireCommandHook
    {
        private int _subscribeAttempts;
        private int _unsubscribeAttempts;

        internal int UnsubscribeAttempts => Volatile.Read(ref _unsubscribeAttempts);

        public override object? OnExecuting(RespireCommandContext context)
        {
            if (context.Command == "SUBSCRIBE" && Interlocked.Increment(ref _subscribeAttempts) == rejectedSubscribeNumber)
            {
                throw new IOException("Reject backplane startup subscription.");
            }

            if (context.Command == "UNSUBSCRIBE"
                && Interlocked.Increment(ref _unsubscribeAttempts) <= rejectedUnsubscribes)
            {
                throw new InvalidOperationException("Reject subscription teardown.");
            }

            return null;
        }

        public override void OnCompleted(RespireCommandContext context, object? state, RespireCommandOutcome outcome,
            Exception? error)
        {
        }
    }
}

public sealed class BackplaneTestHub : Hub
{
    public string Identity() => Context.ConnectionId;

    public void Disconnect() => Context.Abort();
}

internal sealed class BackplaneHost(WebApplication application, string connectionString, ServerConnectTimings serverTimings,
    BroadcastTrace? trace) : IAsyncDisposable
{
    internal WebApplication Application => application;

    internal HubLifetimeManager<BackplaneTestHub> Manager => application.Services.GetRequiredService<HubLifetimeManager<BackplaneTestHub>>();

    internal static async Task<BackplaneHost> StartAsync(string connectionString, string prefix, bool microsoft,
        bool sharded, TimeSpan? ackTimeout = null, bool cluster = false, TimeSpan? remoteResultTimeout = null,
        RespireCommandHook? commandHook = null, BroadcastTrace? trace = null, RespireKey pubSubPrefix = default,
        RespireClient? sharedClient = null, Action<RespireSignalROptions>? configure = null, ILoggerProvider? logs = null,
        Func<ConfigurationOptions, Task<IConnectionMultiplexer>>? connectMicrosoft = null,
        Func<RespireOptions>? createOptions = null, Func<ConnectionDelegate, ConnectionDelegate>? wrapHub = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        if (cluster)
        {
            // Long polling exposes a failed hub startup to the client as HTTP 500.
            builder.Logging.AddConsole().SetMinimumLevel(LogLevel.Error);
        }

        var serverTimings = new ServerConnectTimings();
        builder.Services.AddSingleton<IUserIdProvider>(serverTimings);
        var signalr = builder.Services.AddSignalR(options => options.AddFilter(serverTimings)).AddMessagePackProtocol();

        if (microsoft)
        {
            var options = RespireOptions.Parse(connectionString);
            var configuration = new ConfigurationOptions
            {
                EndPoints = { { options.Endpoints[0].Host, options.Endpoints[0].Port } },
                ChannelPrefix = RedisChannel.Literal(prefix),
            };
            MicrosoftBackplane.Add(signalr, configuration.ToString(),
                connectMicrosoft is null ? null : _ => connectMicrosoft(configuration));
        }
        else
        {
            if (sharedClient is not null)
            {
                // The caller owns a client shared by several hosts in one process.
                builder.Services.AddSingleton(sharedClient);
            }
            else
            {
                builder.Services.AddRespire(_ =>
                {
                    // A fake server supplies its own options; the connection string then only labels diagnostics.
                    var options = createOptions?.Invoke() ?? RespireOptions.Parse(connectionString);
                    return options with
                    {
                        UseCluster = cluster,
                        CommandHook = commandHook,
                        PubSubPrefix = pubSubPrefix.IsEmpty ? options.PubSubPrefix : pubSubPrefix,
                    };
                });
            }

            signalr.AddRespire(options =>
            {
                options.ChannelPrefix = prefix;
                options.UseShardedPubSub = sharded;

                if (ackTimeout is { } timeout)
                {
                    options.GroupAckTimeout = timeout;
                }

                if (remoteResultTimeout is { } resultTimeout)
                {
                    options.RemoteClientResultTimeout = resultTimeout;
                }

                configure?.Invoke(options);
            });
        }

        if (logs is not null)
        {
            builder.Logging.AddProvider(logs).SetMinimumLevel(LogLevel.Debug);
        }

        trace?.ConfigureLogging(builder.Logging);
        var app = builder.Build();

        if (wrapHub is null)
        {
            app.MapHub<BackplaneTestHub>("/hub");
        }
        else
        {
            app.MapConnections("/hub", connection =>
            {
                connection.Use(wrapHub);
                connection.UseHub<BackplaneTestHub>();
            });
        }

        try
        {
            await app.StartAsync();
            var host = new BackplaneHost(app, connectionString, serverTimings, trace);

            if (microsoft)
            {
                await WaitForMicrosoftConnectionAsync(host.Manager);
            }

            return host;
        }
        catch { await app.DisposeAsync(); throw; }
    }

    // Microsoft's manager starts connecting in its constructor without awaiting it. It publishes its connection field
    // before its subscriber field, and a client that arrives between the two skips the connection lock and fails with a
    // NullReferenceException. No public member waits for startup, but the constructor takes the lock before it returns
    // and holds it until every startup subscription completes.
    // Reported as https://github.com/dotnet/aspnetcore/issues/71012.
    private static async Task WaitForMicrosoftConnectionAsync(HubLifetimeManager<BackplaneTestHub> manager)
    {
        var connectionLock = (SemaphoreSlim)GetField("_connectionLock")!;

        if (!await connectionLock.WaitAsync(TimeSpan.FromSeconds(30)))
        {
            throw new TimeoutException("Microsoft's backplane did not finish connecting to Redis.");
        }

        connectionLock.Release();

        if (GetField("_bus") is null)
        {
            throw new InvalidOperationException("Microsoft's backplane failed to connect to Redis.");
        }

        object? GetField(string name)
        {
            var field = manager.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new MissingFieldException(manager.GetType().FullName, name);
            return field.GetValue(manager);
        }
    }

    internal async Task<Peer> ConnectAsync(string user, bool messagePack)
    {
        var timings = new StepTimings();
        var url = $"http://localhost/hub?user={Uri.EscapeDataString(user)}&{serverTimings.Track(timings)}";
        var builder = new HubConnectionBuilder().WithUrl(url, options =>
        {
            options.Transports = HttpTransportType.LongPolling;
            options.HttpMessageHandlerFactory = _ => application.GetTestServer().CreateHandler();
        });

        if (messagePack)
        {
            builder.AddMessagePackProtocol();
        }

        if (trace is not null)
        {
            builder.ConfigureLogging(trace.ConfigureLogging);
        }

        var connection = builder.Build();
        var messages = Channel.CreateUnbounded<string>();
        connection.On<string>("message", value => messages.Writer.TryWrite(value));

        try
        {
            await timings.RunAsync("client handshake", () => connection.StartAsync());
            // The server has finished OnConnectedAsync and subscribed before exposing its ID.
            var id = await timings.RunAsync("first hub call", () => connection.InvokeAsync<string>("Identity"));
            return new(connection, id, messages);
        }
        catch (Exception error)
        {
            var description = await timings.DescribeAsync(connectionString);
            await connection.DisposeAsync();
            throw new InvalidOperationException(
                $"Client '{user}' failed to connect: {error.Message}{Environment.NewLine}{description}", error);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await application.StopAsync();
        await application.DisposeAsync();
    }
}

internal sealed class Peer(HubConnection connection, string id, Channel<string> messages) : IAsyncDisposable
{
    internal HubConnection Connection => connection;

    internal string Id => id;

    internal Channel<string> Messages => messages;

    internal async Task ExpectAsync(string expected)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Assert.That(await messages.Reader.ReadAsync(deadline.Token)).IsEqualTo(expected);
    }

    public ValueTask DisposeAsync() => connection.DisposeAsync();
}
