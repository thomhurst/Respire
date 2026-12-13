using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Respire.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Streaming.Dashboard.Tests;

[ClassDataSource<RedisTestContainer>(Shared = SharedType.PerTestSession)]
public class DashboardIntegrationTests(RedisTestContainer redis)
{
    [Test]
    [Arguments("7\0")]
    [Arguments("7x")]
    [Arguments("9223372036854775808")]
    public async Task InvalidRateLimitHitsOnlyAffectTheirQueue(string hits)
    {
        await using var client = await RespireClient.ConnectAsync(redis.IsolatedConnectionString);
        var options = new RespireDashboardOptions();
        options.Streams.Add(new() { Name = "first", Stream = "{first}:jobs", Group = "workers", IsJobQueue = true });
        options.Streams.Add(new() { Name = "second", Stream = "{second}:jobs", Group = "workers", IsJobQueue = true });
        await client.Hashes.SetAsync("{first}:jobs:control", "hits", hits);
        await client.Hashes.SetAsync("{second}:jobs:control", "hits", "9223372036854775807");

        var snapshot = await new DashboardState(client, options).ReadAsync(default);
        await Assert.That(snapshot.Streams[0].RateLimitHits).IsNull();
        await Assert.That(snapshot.Streams[0].Error!).Contains("Rate limit");
        await Assert.That(snapshot.Streams[1].RateLimitHits).IsEqualTo(long.MaxValue);

        await client.Keys.DeleteAsync("{first}:jobs:control");
        snapshot = await new DashboardState(client, options).ReadAsync(default);
        await Assert.That(snapshot.Streams[0].RateLimitHits).IsEqualTo(0);
    }

    [Test]
    public async Task JobQueueSnapshotAndPageExposeControlsWithoutLeakingUnavailableState()
    {
        await using var client = await RespireClient.ConnectAsync(redis.IsolatedConnectionString);
        var queue = new RespireJobQueue<string>(client.WithKeyPrefix("tenant:"), "dashboard", System.Text.Encoding.UTF8.GetBytes);
        await queue.PauseAsync();
        var view = client.WithKeyPrefix("tenant:");
        await view.Scripts.ExecuteIntegerAsync(RespireScript.Create("return redis.call('HINCRBY', KEYS[1], 'hits', 7)"),
            [queue.ControlKey], []);
        var options = new RespireDashboardOptions();
        options.Streams.Add(new() { Name = "jobs", Stream = queue.StreamKey, Group = RespireJobQueue<string>.ConsumerGroup, IsJobQueue = true });
        var snapshot = await new DashboardState(view, options).ReadAsync(default);
        await Assert.That(snapshot.Streams[0].IsPaused).IsTrue();
        await Assert.That(snapshot.Streams[0].RateLimitHits).IsEqualTo(7);
        var html = DashboardPage.Render(snapshot, "/dashboard", "token", "value");
        await Assert.That(html).Contains("Paused");
        await Assert.That(html).Contains("Limiter hits</dt><dd>7");
        await view.Scripts.ExecuteIntegerAsync(RespireScript.Create("redis.call('DEL', KEYS[1]); redis.call('SET', KEYS[1], 'wrong-type'); return 1"),
            [queue.ControlKey], []);
        snapshot = await new DashboardState(view, options).ReadAsync(default);
        await Assert.That(snapshot.Streams[0].IsPaused).IsNull();
        await Assert.That(snapshot.Streams[0].RateLimitHits).IsNull();
        await Assert.That(snapshot.Streams[0].Error!).Contains("Queue controls unavailable");
    }

    [Test]
    public async Task QueueWithoutSourceStreamShowsStagedJobsAndAwaitsWorker()
    {
        await using RespireClient root = await RespireClient.ConnectAsync(redis.IsolatedConnectionString);
        IRespireClient client = root.WithKeyPrefix("tenant:");
        var queue = new RespireJobQueue<string>(client, "dashboard-uninitialized", System.Text.Encoding.UTF8.GetBytes);
        await queue.PauseAsync();
        await queue.EnqueueScheduledAsync("job", "payload", new() { Group = "staged-tenant", Delay = TimeSpan.FromHours(1) });
        await queue.CreateBatchAsync(batchId: "staged-batch");
        await Assert.That(await client.Keys.ExistsAsync(queue.StreamKey)).IsFalse();

        await using var app = await DashboardSecurityTests.CreateApplication(client, jobs: true, configure: options =>
        {
            options.Streams[0].Stream = queue.StreamKey;
            options.Streams[0].Group = RespireJobQueue<string>.ConsumerGroup;
            options.Streams[0].DeadLetterStream = queue.DeadLetterStreamKey;
            options.Streams[0].BatchIds.Add("staged-batch");
        });
        using HttpClient http = app.GetTestClient();
        http.DefaultRequestHeaders.Add("X-Test-Role", "operator");

        string html = await http.GetStringAsync("/workers/");

        await Assert.That(html).Contains("Retained entries</dt><dd>0</dd>");
        await Assert.That(html).Contains("No consumer groups exist yet. Start a worker to create its group.");
        await Assert.That(html).Contains("State</dt><dd>Paused</dd>");
        await Assert.That(html).Contains("<td>staged-tenant</td>");
        await Assert.That(html).Contains("<td>staged-batch</td>");
        await Assert.That(html).Contains("<td>Open</td>");
        await Assert.That(html).DoesNotContain("Source stream unavailable");
        await Assert.That(await client.Keys.ExistsAsync(queue.StreamKey)).IsFalse();
    }

    [Test]
    public async Task SourceInspectionReportsDeniedGroupReadEvenWhenLengthIsZero()
    {
        RespireOptions connection = RespireOptions.Parse(redis.IsolatedConnectionString);
        await using RespireClient admin = await RespireClient.ConnectAsync(connection with { AllowAdmin = true });
        string username = "dashboard-source-" + Guid.NewGuid().ToString("N");
        await admin.Server.AclSetUserAsync(username, ["on", ">dashboard-test-password", "~*", "+@all", "-xinfo"]);

        try
        {
            await using RespireClient client = await RespireClient.ConnectAsync(connection with
            {
                Username = username,
                Password = "dashboard-test-password",
            });
            RespireDashboardOptions options = DashboardSecurityTests.Options();
            await Assert.That(await client.Streams.CountAsync(options.Streams[0].Stream)).IsEqualTo(0);

            DashboardSnapshot snapshot = await new DashboardState(client, options).ReadAsync(default);

            await Assert.That(snapshot.Streams[0].SourceUnavailable).IsTrue();
            string html = DashboardPage.Render(snapshot, "/workers", "token", "value");
            await Assert.That(html).Contains("Source stream unavailable");
            await Assert.That(html).DoesNotContain("No consumer groups exist yet");
        }
        finally
        {
            using var removed = await admin.ExecuteAsync("ACL DELUSER", [username]);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task WorkerGeneratedDeadLetterCanBeRetriedAndConsumed(bool jobs)
    {
        // Drain a cancelled blocking read on Redis before the dashboard adds the retry.
        RespireOptions connection = RespireOptions.Parse(redis.IsolatedConnectionString) with
        {
            DedicatedPool = new() { UnblockOnCancel = true },
        };
        await using var client = await RespireClient.ConnectAsync(connection);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IRespireClient>(client);
        var queue = new RespireJobQueue<string>(client, "dashboard", System.Text.Encoding.UTF8.GetBytes);
        var stream = jobs ? queue.StreamKey : "{dash}:source";
        var dead = jobs ? queue.DeadLetterStreamKey : "{dash}:dead";
        var group = jobs ? RespireJobQueue<string>.ConsumerGroup : "g";
        var workerOptions = new RespireStreamWorkerOptions { DeadLetterStream = dead, ReadWait = TimeSpan.FromMilliseconds(50) };

        if (jobs)
        {
            services.AddRespireJobQueue<RejectJob, string>("dashboard", System.Text.Encoding.UTF8.GetBytes,
                System.Text.Encoding.UTF8.GetString, workerOptions);
            await queue.EnqueueAsync("job-7", "original");
        }
        else
        {
            services.AddRespireStreamWorker<RejectEntry, RespireStreamEntry>(stream, group, entry => entry, workerOptions);
            await client.Streams.AddAsync(stream, ("payload", "original"));
        }

        await using var provider = services.BuildServiceProvider();
        var worker = provider.GetRequiredService<IHostedService>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await worker.StartAsync(deadline.Token);
        RespireStreamEntry deadEntry;

        try
        {
            await using var entries = client.Streams.ReadAllAsync(dead, cancellationToken: deadline.Token).GetAsyncEnumerator();
            await Assert.That(await entries.MoveNextAsync()).IsTrue();
            deadEntry = entries.Current;
        }
        finally { await worker.StopAsync(deadline.Token); }

        var options = new RespireDashboardOptions();
        options.Streams.Add(new() { Name = "worker", Stream = stream, Group = group, DeadLetterStream = dead, IsJobQueue = jobs });
        var state = new DashboardState(client, options);
        await Assert.That(await state.MutateAsync(0, deadEntry.Id.ToString(), true, deadline.Token)).IsEqualTo(1);
        var retried = (await client.Streams.ReadGroupOnceAsync(stream, group, "dashboard-retry", cancellationToken: deadline.Token)).Single();
        await Assert.That(retried.GetString(jobs ? "_respire.job.payload" : "payload")).IsEqualTo("original");

        if (jobs)
        {
            await Assert.That(retried.GetString("_respire.job.id")).IsEqualTo("job-7");
        }

        await Assert.That(await retried.AckAsync(deadline.Token)).IsTrue();
        await Assert.That(await client.Streams.CountAsync(dead)).IsEqualTo(0);
    }

    [Test]
    [Arguments(null, false)]
    [Arguments("group", false)]
    [Arguments("tenant:{foreign}:é/東京", true)]
    public async Task JobRetryGetsFreshDeliveryThroughGroupAdmission(string? applicationGroup, bool paused)
    {
        await using RespireClient root = await RespireClient.ConnectAsync(redis.IsolatedConnectionString);
        IRespireClient client = root.WithKeyPrefix("tenant:");
        const string QueueName = "dashboard-group-retry";
        var queue = new RespireJobQueue<string>(client, QueueName, System.Text.Encoding.UTF8.GetBytes);
        var handler = new RejectFirstJob();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(client);
        services.AddSingleton(handler);
        services.AddRespireJobQueue<RejectFirstJob, string>(QueueName, System.Text.Encoding.UTF8.GetBytes,
            System.Text.Encoding.UTF8.GetString, new()
            {
                DeliveryLimit = 1,
                ReadWait = TimeSpan.FromMilliseconds(50),
                MinimumIdleTime = TimeSpan.FromMilliseconds(250),
                RecoveryPollInterval = TimeSpan.FromMilliseconds(100),
            },
            new() { SchedulingPollInterval = TimeSpan.FromMilliseconds(20) });
        await queue.EnqueueScheduledAsync("job", "original", new() { Group = applicationGroup });

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using ServiceProvider provider = services.BuildServiceProvider();
        IHostedService worker = provider.GetRequiredService<IHostedService>();
        await worker.StartAsync(deadline.Token);

        try
        {
            await using IAsyncEnumerator<RespireJobEvent> events = queue.ReadEventsAsync(cancellationToken: deadline.Token).GetAsyncEnumerator();
            await Assert.That(await events.MoveNextAsync()).IsTrue();
            RespireJobEvent original = events.Current;
            await Assert.That(original.Kind).IsEqualTo("dead-letter");
            await Assert.That(original.Attempt).IsEqualTo(1);
            await Assert.That(handler.Calls).IsEqualTo(1);
            RespireStreamEntry dead = (await client.Streams.RangeAsync(queue.DeadLetterStreamKey)).Single();

            if (paused)
            {
                await queue.PauseGroupAsync(applicationGroup!);
            }

            var options = new RespireDashboardOptions();
            options.Streams.Add(new()
            {
                Name = "jobs",
                Stream = queue.StreamKey,
                Group = RespireJobQueue<string>.ConsumerGroup,
                DeadLetterStream = queue.DeadLetterStreamKey,
                IsJobQueue = true,
            });
            var state = new DashboardState(client, options);
            await Assert.That(await state.MutateAsync(0, dead.Id.ToString(), true, deadline.Token)).IsEqualTo(1);
            await Assert.That(await state.MutateAsync(0, dead.Id.ToString(), true, deadline.Token)).IsEqualTo(0);

            if (paused)
            {
                RespireJobGroupInfo group = await RespireJobGroups.GetAsync(client, queue.StreamKey, applicationGroup!);
                await Assert.That(group.QueuedCount).IsEqualTo(1);
                await Assert.That(group.ReadyCount).IsEqualTo(1);
                await Assert.That(handler.Calls).IsEqualTo(1);
                await queue.ResumeGroupAsync(applicationGroup!);
            }

            await Assert.That(await events.MoveNextAsync()).IsTrue();
            RespireJobEvent retried = events.Current;
            await Assert.That(retried.Kind).IsEqualTo("completed");
            await Assert.That(retried.Attempt).IsEqualTo(1);
            await Assert.That(retried.EntryId).IsNotEqualTo(original.EntryId);
            await Assert.That(handler.Calls).IsEqualTo(2);
            RespireJob<string> job = handler.LastJob!;
            await Assert.That(job.Id).IsEqualTo("job");
            await Assert.That(job.Payload).IsEqualTo("original");
            await Assert.That(job.Group).IsEqualTo(applicationGroup);
            await Assert.That(await client.Streams.CountAsync(queue.DeadLetterStreamKey)).IsEqualTo(0);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    public sealed class RejectFirstJob : IRespireStreamHandler<RespireJob<string>>
    {
        private int _calls;

        internal int Calls => Volatile.Read(ref _calls);

        internal RespireJob<string>? LastJob
        {
            get; private set;
        }

        public ValueTask<RespireStreamWorkerResult> HandleAsync(RespireJob<string> job, CancellationToken cancellationToken)
        {
            LastJob = job;
            return ValueTask.FromResult(Interlocked.Increment(ref _calls) == 1
                ? RespireStreamWorkerResult.DeadLetter : RespireStreamWorkerResult.Ack);
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task DeadLetteredBatchMemberRetriesIndependentlyOfRetainedBatch(bool removeBatch, bool rejectRetry)
    {
        await using var client = await RespireClient.ConnectAsync(redis.IsolatedConnectionString);
        var queue = new RespireJobQueue<string>(client, "dashboard-batch", System.Text.Encoding.UTF8.GetBytes);
        await queue.CreateBatchAsync(new() { OnComplete = new("callback", "callback") }, "batch");
        await queue.AddBatchJobAsync("batch", "member", "original");
        await queue.SealBatchAsync("batch");
        var handler = new RetryBatchMember { RejectRetry = rejectRetry };
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IRespireClient>(client);
        services.AddSingleton(handler);
        services.AddRespireJobQueue<RetryBatchMember, string>("dashboard-batch", System.Text.Encoding.UTF8.GetBytes,
            System.Text.Encoding.UTF8.GetString, new() { ReadWait = TimeSpan.FromMilliseconds(50) });
        await using var provider = services.BuildServiceProvider();
        var worker = provider.GetRequiredService<IHostedService>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await worker.StartAsync(deadline.Token);

        try
        {
            await using var events = queue.ReadEventsAsync(cancellationToken: deadline.Token).GetAsyncEnumerator();

            while (await events.MoveNextAsync())
            {
                if (events.Current.JobId == "callback" && events.Current.Kind == "completed")
                {
                    break;
                }
            }

            var original = (await queue.GetBatchStatusAsync("batch"))!;
            await Assert.That(original.IsCompleted).IsTrue();
            await Assert.That(original.Failed).IsEqualTo(1);

            if (removeBatch)
            {
                await Assert.That(await queue.RemoveBatchAsync("batch")).IsTrue();
            }

            var dead = (await client.Streams.RangeAsync(queue.DeadLetterStreamKey)).Single();
            var options = new RespireDashboardOptions();
            options.Streams.Add(new()
            {
                Name = "jobs",
                Stream = queue.StreamKey,
                Group = RespireJobQueue<string>.ConsumerGroup,
                DeadLetterStream = queue.DeadLetterStreamKey,
                IsJobQueue = true
            });
            await Assert.That(await new DashboardState(client, options).MutateAsync(0, dead.Id.ToString(), true, deadline.Token)).IsEqualTo(1);
            var retried = (await client.Streams.RangeAsync(queue.StreamKey)).Last();
            await Assert.That(retried.GetString("_respire.job.batch")).IsNull();
            await Assert.That(retried.GetString("_respire.job.member")).IsNull();
            await Assert.That(retried.GetString("_respire.job.id")).IsEqualTo("member");
            await Assert.That(retried.GetString("_respire.job.payload")).IsEqualTo("original");

            while (await events.MoveNextAsync())
            {
                if (events.Current.JobId == "member" && events.Current.Kind == (rejectRetry ? "dead-letter" : "completed"))
                {
                    break;
                }
            }

            await Assert.That(handler.MemberCalls).IsEqualTo(2);
            await Assert.That(handler.CallbackCalls).IsEqualTo(1);
            await Assert.That(await client.Streams.CountAsync(queue.DeadLetterStreamKey)).IsEqualTo(rejectRetry ? 1 : 0);
            var status = await queue.GetBatchStatusAsync("batch");

            if (removeBatch)
            {
                await Assert.That(status).IsNull();
            }
            else
            {
                await Assert.That(status!.IsCompleted).IsTrue();
                await Assert.That(status.Failed).IsEqualTo(1);
                await Assert.That(status.Pending + status.Succeeded + status.Cancelled).IsEqualTo(0);
            }
            // The original member, callback, and independent retry are the only publications.
            await Assert.That(await client.Streams.CountAsync(queue.StreamKey)).IsEqualTo(3);
            var groups = await client.Streams.GroupInfoAsync(queue.StreamKey);
            await Assert.That(groups.Single().Pending).IsEqualTo(0);
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    public sealed class RetryBatchMember : IRespireStreamHandler<RespireJob<string>>
    {
        public int MemberCalls;
        public int CallbackCalls;
        public bool RejectRetry;

        public ValueTask<RespireStreamWorkerResult> HandleAsync(RespireJob<string> job, CancellationToken cancellationToken)
        {
            if (job.Id == "callback")
            {
                Interlocked.Increment(ref CallbackCalls);
            }
            else if (Interlocked.Increment(ref MemberCalls) == 1 || RejectRetry)
            {
                return ValueTask.FromResult(RespireStreamWorkerResult.DeadLetter);
            }

            return ValueTask.FromResult(RespireStreamWorkerResult.Ack);
        }
    }

    public sealed class RejectEntry : IRespireStreamHandler<RespireStreamEntry>
    {
        public ValueTask<RespireStreamWorkerResult> HandleAsync(RespireStreamEntry entry, CancellationToken cancellationToken)
            => ValueTask.FromResult(RespireStreamWorkerResult.DeadLetter);
    }

    public sealed class RejectJob : IRespireStreamHandler<RespireJob<string>>
    {
        public ValueTask<RespireStreamWorkerResult> HandleAsync(RespireJob<string> job, CancellationToken cancellationToken)
            => ValueTask.FromResult(RespireStreamWorkerResult.DeadLetter);
    }

    [Test]
    [Arguments("xadd", false)]
    [Arguments("xdel", false)]
    [Arguments("zadd", true)]
    [Arguments("zrem", true)]
    public async Task RetryPermissionFailureKeepsDeadLetterWithoutRepublishing(string denied, bool grouped)
    {
        RespireOptions connection = RespireOptions.Parse(redis.IsolatedConnectionString);
        await using RespireClient admin = await RespireClient.ConnectAsync(connection with { AllowAdmin = true });
        await admin.Streams.CreateGroupAsync("{dash}:source", "g", RespireStreamId.Beginning);
        RespireStreamId id = grouped
            ? await admin.Streams.AddAsync("{dash}:dead", ("_respire.source_id", "1-0"), ("_respire.group", "g"),
                ("_respire.attempt", "1"), ("_respire.reason", "explicit"), ("_respire.exception_type", ""),
                ("_respire.job.group", "tenant"), ("_respire.job.payload", "test"))
            : await AddDead(admin);
        string username = "dashboard-" + Guid.NewGuid().ToString("N");
        await admin.Server.AclSetUserAsync(username, ["on", ">dashboard-test-password", "~*", "+@all", "-" + denied]);

        try
        {
            await using RespireClient client = await RespireClient.ConnectAsync(connection with
            {
                Username = username,
                Password = "dashboard-test-password",
            });
            var state = new DashboardState(client, DashboardSecurityTests.Options(grouped));
            await Assert.That(async () => await state.MutateAsync(0, id.ToString(), true, default)).Throws<RespireServerException>();
            await using var app = await DashboardSecurityTests.CreateApplication(client, jobs: grouped);
            using var http = app.GetTestClient();
            http.DefaultRequestHeaders.Add("X-Test-Role", "operator");
            using var page = await http.GetAsync("/workers/");
            var html = await page.Content.ReadAsStringAsync();
            var token = System.Text.RegularExpressions.Regex.Match(html,
                "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value;
            http.DefaultRequestHeaders.Add("Cookie", page.Headers.GetValues("Set-Cookie").First().Split(';')[0]);
            using var response = await http.PostAsync("/workers/0/retry", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["id"] = id.ToString(),
                ["__RequestVerificationToken"] = System.Net.WebUtility.HtmlDecode(token),
            }));
            await Assert.That(response.StatusCode).IsEqualTo(System.Net.HttpStatusCode.Forbidden);
            await Assert.That(await response.Content.ReadAsStringAsync()).Contains("Ask an administrator");
            await Assert.That(await admin.Streams.CountAsync("{dash}:source")).IsEqualTo(0);
            await Assert.That(await admin.Streams.CountAsync("{dash}:source:scheduled")).IsEqualTo(0);

            if (grouped)
            {
                RespireJobGroupInfo group = await RespireJobGroups.GetAsync(admin, "{dash}:source", "tenant");
                await Assert.That(group.QueuedCount).IsEqualTo(0);
            }

            await Assert.That(await admin.Streams.CountAsync("{dash}:dead")).IsEqualTo(1);
        }
        finally
        {
            using RespireResult removed = await admin.ExecuteAsync("ACL DELUSER", [username]);
        }
    }

    [Test]
    public async Task UngroupedJobRetryNeedsAccessOnlyToSourceAndDeadLetter()
    {
        RespireOptions connection = RespireOptions.Parse(redis.IsolatedConnectionString);
        await using RespireClient admin = await RespireClient.ConnectAsync(connection with { AllowAdmin = true });
        await admin.Streams.CreateGroupAsync("{dash}:source", "g", RespireStreamId.Beginning);
        RespireStreamId id = await AddDead(admin);
        string username = "dashboard-" + Guid.NewGuid().ToString("N");
        await admin.Server.AclSetUserAsync(username,
            ["on", ">dashboard-test-password", "~{dash}:source", "~{dash}:dead", "+@all"]);

        try
        {
            await using RespireClient client = await RespireClient.ConnectAsync(connection with
            {
                Username = username,
                Password = "dashboard-test-password",
            });
            var state = new DashboardState(client, DashboardSecurityTests.Options(jobs: true));
            await Assert.That(await state.MutateAsync(0, id.ToString(), true, default)).IsEqualTo(1);
            await Assert.That(await admin.Streams.CountAsync("{dash}:source")).IsEqualTo(1);
            await Assert.That(await admin.Streams.CountAsync("{dash}:dead")).IsEqualTo(0);
        }
        finally
        {
            using RespireResult removed = await admin.ExecuteAsync("ACL DELUSER", [username]);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AuthorizedPostRetriesWithAntiforgeryToken(bool nested)
    {
        await using var client = await RespireClient.ConnectAsync(redis.IsolatedConnectionString);
        await client.Streams.CreateGroupAsync("{dash}:source", "g", RespireStreamId.Beginning);
        var id = await AddDead(client);
        await using var app = await DashboardSecurityTests.CreateApplication(client, nested: nested);
        using var http = app.GetTestClient();
        http.DefaultRequestHeaders.Add("X-Test-Role", "operator");
        var path = nested ? "/tenant/admin/workers" : "/workers";
        using var page = await http.GetAsync(path + "/");
        var html = await page.Content.ReadAsStringAsync();
        await Assert.That(html).Contains("action=\"" + path + "/0/retry\"");
        var token = System.Text.RegularExpressions.Regex.Match(html,
            "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value;
        http.DefaultRequestHeaders.Add("Cookie", page.Headers.GetValues("Set-Cookie").First().Split(';')[0]);
        using var response = await http.PostAsync(path + "/0/retry", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["id"] = id.ToString(),
            ["__RequestVerificationToken"] = System.Net.WebUtility.HtmlDecode(token),
        }));
        await Assert.That(response.StatusCode).IsEqualTo(System.Net.HttpStatusCode.SeeOther);
        await Assert.That(response.Headers.Location!.OriginalString).IsEqualTo(path + "/");
        await Assert.That(await client.Streams.CountAsync("{dash}:source")).IsEqualTo(1);
        await Assert.That(await client.Streams.CountAsync("{dash}:dead")).IsEqualTo(0);
    }

    [Test]
    public async Task ConcurrentRetriesPreserveBinaryFieldsAndConsumeDeadLetterOnce()
    {
        await using var root = await RespireClient.ConnectAsync(redis.IsolatedConnectionString);
        var client = root.WithKeyPrefix("tenant:");
        await client.Streams.CreateGroupAsync("{dash}:source", "g", RespireStreamId.Beginning);

        using (await root.ExecuteAsync("XADD", ["tenant:{dash}:dead", "1-0", "_respire.source_id", "9-0",
            "_respire.group", "g", "_respire.attempt", "3", "_respire.reason", "explicit", "_respire.exception_type", "",
            new byte[] { 255, 0 }, new byte[] { 0, 255, 13, 10 }, "_respire.source_id", "original",
            "_respire.job.flow", "application-flow", "_respire.job.node", "application-node",
            "_respire.job.flow", new byte[] { 0, 255 },
            "_respire.job.batch", "application-batch", "_respire.job.member", "application-member"]))
        {
        }

        var state = new DashboardState(client, DashboardSecurityTests.Options());
        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => state.MutateAsync(0, "1-0", true, default).AsTask()));
        await Assert.That(results.Sum()).IsEqualTo(1);
        await Assert.That(await client.Streams.CountAsync("{dash}:dead")).IsEqualTo(0);
        using var rows = await root.ExecuteAsync("XRANGE", ["tenant:{dash}:source", "-", "+"]);
        await Assert.That(rows.Count).IsEqualTo(1);
        await Assert.That(rows[0][1][0].AsBytes().SequenceEqual(new byte[] { 255, 0 })).IsTrue();
        await Assert.That(rows[0][1][1].AsBytes().SequenceEqual(new byte[] { 0, 255, 13, 10 })).IsTrue();
        await Assert.That(rows[0][1][2].AsString()).IsEqualTo("_respire.source_id");
        await Assert.That(rows[0][1][3].AsString()).IsEqualTo("original");
        await Assert.That(rows[0][1].Count).IsEqualTo(14);
        await Assert.That(rows[0][1][4].AsString()).IsEqualTo("_respire.job.flow");
        await Assert.That(rows[0][1][5].AsString()).IsEqualTo("application-flow");
        await Assert.That(rows[0][1][6].AsString()).IsEqualTo("_respire.job.node");
        await Assert.That(rows[0][1][7].AsString()).IsEqualTo("application-node");
        await Assert.That(rows[0][1][8].AsString()).IsEqualTo("_respire.job.flow");
        await Assert.That(rows[0][1][9].AsBytes().SequenceEqual(new byte[] { 0, 255 })).IsTrue();
        await Assert.That(rows[0][1][10].AsString()).IsEqualTo("_respire.job.batch");
        await Assert.That(rows[0][1][11].AsString()).IsEqualTo("application-batch");
        await Assert.That(rows[0][1][12].AsString()).IsEqualTo("_respire.job.member");
        await Assert.That(rows[0][1][13].AsString()).IsEqualTo("application-member");
    }

    [Test]
    public async Task RetryRejectsForeignMetadataAndDeleteNeverPublishes()
    {
        await using var client = await RespireClient.ConnectAsync(redis.IsolatedConnectionString);
        await client.Streams.CreateGroupAsync("{dash}:source", "g", RespireStreamId.Beginning);
        var foreign = await AddDead(client, "other");
        var state = new DashboardState(client, DashboardSecurityTests.Options());
        await Assert.That(await state.MutateAsync(0, foreign.ToString(), true, default)).IsEqualTo(-1);
        await Assert.That(await state.MutateAsync(0, foreign.ToString(), false, default)).IsEqualTo(-1);
        await Assert.That(await client.Streams.CountAsync("{dash}:dead")).IsEqualTo(1);
        var valid = await AddDead(client);
        await Assert.That(await state.MutateAsync(0, valid.ToString(), false, default)).IsEqualTo(1);
        await Assert.That(await client.Streams.CountAsync("{dash}:source")).IsEqualTo(0);
        await Assert.That(await client.Streams.CountAsync("{dash}:dead")).IsEqualTo(1);
    }

    [Test]
    public async Task MissingSourceGroupCannotLoseDeadLetter()
    {
        await using var client = await RespireClient.ConnectAsync(redis.IsolatedConnectionString);
        await client.Streams.AddAsync("{dash}:source", ("payload", "other"));
        var id = await AddDead(client);
        var state = new DashboardState(client, DashboardSecurityTests.Options());
        await Assert.That(await state.MutateAsync(0, id.ToString(), true, default)).IsEqualTo(-1);
        await Assert.That(await client.Streams.CountAsync("{dash}:dead")).IsEqualTo(1);
        await Assert.That(await client.Streams.CountAsync("{dash}:source")).IsEqualTo(1);
        var snapshot = (await state.ReadAsync(default)).Streams.Single();
        await Assert.That(snapshot.Error).IsNull();
        await Assert.That(snapshot.Pending.Length).IsEqualTo(0);
        await Assert.That(snapshot.DeadLetters.Length).IsEqualTo(1);
    }

    [Test]
    public async Task UnavailableDeadLettersDoNotHideSourceInspection()
    {
        await using var client = await RespireClient.ConnectAsync(redis.IsolatedConnectionString);
        await client.Streams.CreateGroupAsync("{dash}:source", "g", RespireStreamId.Beginning);
        await client.Streams.AddAsync("{dash}:source", ("payload", "test"));

        using (await client.ExecuteAsync("SET", ["{dash}:dead", "wrong-type"]))
        {
        }

        var snapshot = await new DashboardState(client, DashboardSecurityTests.Options()).ReadAsync(default);
        await Assert.That(snapshot.Streams[0].Length).IsEqualTo(1);
        await Assert.That(snapshot.Streams[0].Groups.Length).IsEqualTo(1);
        var html = DashboardPage.Render(snapshot, "/workers", "token", "value");
        await Assert.That(html).Contains("Dead-letter inspection unavailable");
        await Assert.That(html).DoesNotContain("No dead letters.");
    }

    [Test]
    public async Task MissingSourceStillAllowsDeadLetterInspectionAndDeletion()
    {
        await using var client = await RespireClient.ConnectAsync(redis.IsolatedConnectionString);
        var id = await AddDead(client);
        var state = new DashboardState(client, DashboardSecurityTests.Options());
        var snapshot = await state.ReadAsync(default);
        await Assert.That(snapshot.Streams[0].Error).IsNull();
        await Assert.That(snapshot.Streams[0].DeadLetters.Length).IsEqualTo(1);
        var html = DashboardPage.Render(snapshot, "/workers", "token", "value");
        await Assert.That(html).Contains("/0/delete");
        await Assert.That(html).DoesNotContain("/0/retry");
        await Assert.That(async () => await state.MutateAsync(0, id.ToString(), true, default)).Throws<RespireServerException>();
        await Assert.That(await client.Streams.CountAsync("{dash}:dead")).IsEqualTo(1);
        await Assert.That(await state.MutateAsync(0, id.ToString(), false, default)).IsEqualTo(1);
        await Assert.That((await state.ReadAsync(default)).Streams[0].DeadLetters.Length).IsEqualTo(0);
    }

    [Test]
    public async Task JobRetryRetainsIdentityAndResetsAttemptExpiryAndReplacementFence()
    {
        await using var client = await RespireClient.ConnectAsync(redis.IsolatedConnectionString);
        var queue = new RespireJobQueue<string>(client, "dashboard", System.Text.Encoding.UTF8.GetBytes);
        var options = new RespireDashboardOptions();
        options.Streams.Add(new()
        {
            Name = "jobs",
            Stream = queue.StreamKey,
            Group = RespireJobQueue<string>.ConsumerGroup,
            DeadLetterStream = queue.DeadLetterStreamKey,
            IsJobQueue = true
        });
        await client.Streams.CreateGroupAsync(queue.StreamKey, RespireJobQueue<string>.ConsumerGroup, RespireStreamId.Beginning);
        var id = await client.Streams.AddAsync(queue.DeadLetterStreamKey,
            ("_respire.source_id", "1-0"), ("_respire.group", RespireJobQueue<string>.ConsumerGroup),
            ("_respire.attempt", "3"), ("_respire.reason", "explicit"), ("_respire.exception_type", ""),
            ("_respire.job.id", "job-42"), ("_respire.job.payload", "data"),
            ("_respire.job.attempts", "9"), ("_respire.job.expires", "1"),
            ("_respire.job.deduplication", "Replace"), ("_respire.job.generation", "terminal"),
            ("_respire.job.revision", "old"));
        await Assert.That(await new DashboardState(client, options).MutateAsync(0, id.ToString(), true, default)).IsEqualTo(1);
        var entry = (await client.Streams.RangeAsync(queue.StreamKey)).Single();
        await Assert.That(entry.GetString("_respire.job.id")).IsEqualTo("job-42");
        await Assert.That(entry.GetString("_respire.job.payload")).IsEqualTo("data");
        await Assert.That(entry.GetString("_respire.job.attempts")).IsEqualTo("0");
        await Assert.That(entry.GetString("_respire.job.expires")).IsEqualTo("0");
        await Assert.That(entry.GetString("_respire.job.generation")).IsNull();
        await Assert.That(entry.GetString("_respire.job.revision")).IsNull();
        await Assert.That(entry.GetString("_respire.job.deduplication")).IsEqualTo("Separate lifecycle");
    }

    [Test]
    public async Task InspectionBoundsEntriesAndMeasuresDeliveryRate()
    {
        await using var client = await RespireClient.ConnectAsync(redis.IsolatedConnectionString);
        await client.Streams.CreateGroupAsync("{dash}:source", "g", RespireStreamId.Beginning);

        for (var i = 0; i < 5; i++)
        {
            await client.Streams.AddAsync("{dash}:source", ("payload", "test"));
            await AddDead(client);
        }

        var options = DashboardSecurityTests.Options();
        options.EntryLimit = 2;
        var clock = new Clock();
        var state = new DashboardState(client, options, clock);
        await client.Streams.ReadGroupOnceAsync("{dash}:source", "g", "worker", new RespireStreamReadOptions { Count = 1 });
        var initial = await state.ReadAsync(default);
        var first = initial.Streams[0];
        await Assert.That(first.DeliveriesPerSecond).IsNull();
        await client.Streams.ReadGroupOnceAsync("{dash}:source", "g", "worker", new RespireStreamReadOptions { Count = 5 });
        var shared = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => state.ReadAsync(default)));
        await Assert.That(shared.All(snapshot => ReferenceEquals(initial, snapshot))).IsTrue();
        clock.Advance(TimeSpan.FromSeconds(2));
        var early = (await state.ReadAsync(default)).Streams[0];
        await Assert.That(early.Groups.Single().Pending).IsEqualTo(5);
        await Assert.That(early.DeliveriesPerSecond).IsNull();
        clock.Advance(TimeSpan.FromSeconds(3));
        var second = (await state.ReadAsync(default)).Streams[0];
        await Assert.That(second.Pending.Length).IsEqualTo(2);
        await Assert.That(second.DeadLetters.Length).IsEqualTo(2);
        await Assert.That(second.Length).IsEqualTo(5);
        await Assert.That(second.DeadLetterLength).IsEqualTo(5);
        await Assert.That(second.Groups.Single().Pending).IsEqualTo(5);
        await Assert.That(second.DeliveriesPerSecond).IsEqualTo(0.8);
    }

    private sealed class Clock : TimeProvider
    {
        private long _timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _timestamp;

        internal void Advance(TimeSpan elapsed) => _timestamp += elapsed.Ticks;
    }

    private static ValueTask<RespireStreamId> AddDead(IRespireClient client, string group = "g")
        => client.Streams.AddAsync("{dash}:dead", ("_respire.source_id", "1-0"), ("_respire.group", group),
            ("_respire.attempt", "3"), ("_respire.reason", "explicit"), ("_respire.exception_type", ""), ("payload", "test"));
}
