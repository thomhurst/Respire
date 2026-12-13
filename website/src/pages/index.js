import {useState} from 'react';
import clsx from 'clsx';
import Link from '@docusaurus/Link';
import CodeBlock from '@theme/CodeBlock';
import Layout from '@theme/Layout';
import Heading from '@theme/Heading';
import BlockingDemo from '@site/src/components/home/BlockingDemo';
import CacheRace from '@site/src/components/home/CacheRace';
import PipelineDemo from '@site/src/components/home/PipelineDemo';
import CompletionHero from '@site/src/components/home/CompletionHero';
import benchmarks from '@site/src/data/benchmark-headlines.json';
import styles from './index.module.css';

// One RESP line is [prefix, payload]. An empty prefix marks the payload line
// that follows a `$` length header.
const traces = [
  {
    id: 'get',
    label: 'GET',
    code: 'string? name = await redis.GetStringAsync("user:42:name");',
    request: [['*', '2'], ['$', '3'], ['', 'GET'], ['$', '12'], ['', 'user:42:name']],
    reply: [['$', '3'], ['', 'Ada']],
    result: 'name is "Ada"',
    resultType: 'string?',
  },
  {
    id: 'set',
    label: 'SET with expiry',
    code: 'bool stored = await redis.SetAsync("greeting", "hello", expiry: TimeSpan.FromMinutes(5));',
    request: [['*', '5'], ['$', '3'], ['', 'SET'], ['$', '8'], ['', 'greeting'], ['$', '5'], ['', 'hello'], ['$', '2'], ['', 'PX'], ['$', '6'], ['', '300000']],
    reply: [['+', 'OK']],
    result: 'stored is true',
    resultType: 'bool',
  },
  {
    id: 'incr',
    label: 'INCR',
    code: 'long visits = await redis.IncrementAsync("visits");',
    request: [['*', '2'], ['$', '4'], ['', 'INCR'], ['$', '6'], ['', 'visits']],
    reply: [[':', '1024']],
    result: 'visits is 1024',
    resultType: 'long',
  },
  {
    id: 'hgetall',
    label: 'HGETALL',
    code: 'Dictionary<string, string> user = await redis.Hashes.GetAllAsync("user:42");',
    request: [['*', '2'], ['$', '7'], ['', 'HGETALL'], ['$', '7'], ['', 'user:42']],
    reply: [['%', '2'], ['$', '4'], ['', 'name'], ['$', '3'], ['', 'Ada'], ['$', '6'], ['', 'logins'], ['$', '1'], ['', '7']],
    result: 'user["name"] is "Ada"',
    resultType: 'Dictionary<string, string>',
  },
  {
    id: 'error',
    label: 'Wrong type',
    code: 'await redis.IncrementAsync("user:42"); // user:42 is a hash',
    request: [['*', '2'], ['$', '4'], ['', 'INCR'], ['$', '7'], ['', 'user:42']],
    reply: [['-', 'WRONGTYPE Operation against a key holding the wrong kind of value']],
    result: 'throws RespireServerException',
    resultType: 'exception',
  },
  {
    id: 'push',
    label: 'Cache invalidation',
    code: '// Another client runs: SET user:42:name Grace',
    requestNote: 'Nothing. Redis starts this conversation.',
    reply: [['>', '2'], ['$', '10'], ['', 'invalidate'], ['*', '1'], ['$', '12'], ['', 'user:42:name']],
    result: 'the local copy of user:42:name is evicted',
    resultType: 'client-side cache',
  },
];

const prefixes = [
  {glyph: '+', name: 'Simple string', kind: 'simple'},
  {glyph: '-', name: 'Error', kind: 'error'},
  {glyph: ':', name: 'Integer', kind: 'integer'},
  {glyph: '$', name: 'Bulk string', kind: 'bulk'},
  {glyph: '* %', name: 'Array, map', kind: 'array'},
  {glyph: '>', name: 'Push', kind: 'push'},
];

const kindOf = {'+': 'simple', '-': 'error', ':': 'integer', $: 'bulk', '*': 'array', '%': 'array', '>': 'push', '': 'payload'};

function Frame({lines}) {
  return (
    <code className={styles.frame}>
      {lines.map(([prefix, payload], index) => (
        <span key={index} className={clsx(styles.frameLine, styles[kindOf[prefix]])} style={{'--i': index}}>
          <b>{prefix}</b>{payload}<i>\r\n</i>
        </span>
      ))}
    </code>
  );
}

// Arrow keys, Home and End move between tabs, as in the WAI-ARIA tabs pattern.
function tabKeyHandler(items, active, setActive, idPrefix) {
  return (event) => {
    const index = items.findIndex((item) => item.id === active);
    const next = {
      ArrowRight: (index + 1) % items.length,
      ArrowLeft: (index - 1 + items.length) % items.length,
      Home: 0,
      End: items.length - 1,
    }[event.key];
    if (next === undefined) {
      return;
    }
    event.preventDefault();
    setActive(items[next].id);
    document.getElementById(`${idPrefix}${items[next].id}`)?.focus();
  };
}

function WireTrace() {
  const [active, setActive] = useState(traces[0].id);
  const trace = traces.find((item) => item.id === active);

  const onKeyDown = tabKeyHandler(traces, active, setActive, 'trace-tab-');

  return (
    <div className={styles.trace}>
      <div className={styles.traceTabs} role="tablist" aria-label="Example commands">
        {traces.map((item) => (
          <button
            key={item.id}
            type="button"
            role="tab"
            id={`trace-tab-${item.id}`}
            aria-selected={item.id === active}
            aria-controls="trace-panel"
            tabIndex={item.id === active ? 0 : -1}
            className={clsx(styles.traceTab, item.id === active && styles.traceTabActive)}
            onClick={() => setActive(item.id)}
            onKeyDown={onKeyDown}>
            {item.label}
          </button>
        ))}
      </div>
      <div className={styles.tracePanel} id="trace-panel" role="tabpanel" aria-labelledby={`trace-tab-${trace.id}`} tabIndex={0} key={trace.id}>
        <div className={styles.traceCode}>
          <h3>You write</h3>
          <CodeBlock language="csharp">{trace.code}</CodeBlock>
        </div>
        <div className={styles.traceStep}>
          <h3>Respire sends</h3>
          {trace.request ? <Frame lines={trace.request} /> : <p className={styles.traceNote}>{trace.requestNote}</p>}
        </div>
        <div className={styles.traceStep}>
          <h3>{trace.request ? 'Redis replies' : 'Redis pushes'}</h3>
          <Frame lines={trace.reply} />
        </div>
        <div className={styles.traceStep}>
          <h3>You get</h3>
          <p className={styles.traceResult}>
            <strong>{trace.result}</strong>
            <span>{trace.resultType}</span>
          </p>
        </div>
      </div>
      <ul className={styles.legend} aria-label="RESP type prefixes">
        {prefixes.map((prefix) => (
          <li key={prefix.name} className={styles[prefix.kind]}>
            <b>{prefix.glyph}</b>{prefix.name}
          </li>
        ))}
      </ul>
    </div>
  );
}

function InstallCommand({className}) {
  const command = 'dotnet add package Respire';
  const [copied, setCopied] = useState(false);

  const copy = async () => {
    try {
      await navigator.clipboard.writeText(command);
      setCopied(true);
      setTimeout(() => setCopied(false), 1600);
    } catch {
      setCopied(false);
    }
  };

  return (
    <div className={clsx(styles.install, className)}>
      <code>{command}</code>
      <button type="button" onClick={copy} aria-live="polite">{copied ? 'Copied' : 'Copy'}</button>
    </div>
  );
}

function Hero() {
  return (
    <header className={styles.hero}>
      <div className={clsx('container', styles.heroInner)}>
        <div className={styles.heroCopy}>
          <Heading as="h1" className={styles.wordmark}>Respire</Heading>
          <p className={styles.tagline}>Redis for .NET, minus the ceremony.</p>
          <p className={styles.lede}>
            Plain C# types in, plain C# types out. Caching, locks, queues and rate limits are a single call on the
            client you already have.
          </p>
          <div className={styles.actions}>
            <Link className={styles.primaryButton} to="/docs/quick-start">Get started</Link>
            <InstallCommand />
          </div>
          <p className={styles.compat}>Works with Redis, Valkey, KeyDB and other compatible servers, on .NET 10 and 11.</p>
        </div>
        <CompletionHero />
      </div>
    </header>
  );
}

function Section({title, children, aside, className}) {
  return (
    <section className={clsx(styles.section, className)}>
      <div className="container">
        <div className={styles.sectionGrid}>
          <div className={styles.sectionCopy}>
            <Heading as="h2">{title}</Heading>
            {children}
          </div>
          <div className={styles.sectionAside}>{aside}</div>
        </div>
      </div>
    </section>
  );
}

const quickStart = `await using var redis =
    await RespireClient.ConnectAsync("redis://localhost");

await redis.SetAsync("user:1", new User("Ada", 36),
    expiry: TimeSpan.FromMinutes(5));

User? user = await redis.GetAsync<User>("user:1");`;

function Steps() {
  return (
    <section className={styles.stepsSection}>
      <div className="container">
        <Heading as="h2" className={styles.stepsTitle}>Up and running in three steps</Heading>
        <ol className={styles.steps}>
          <li>
            <Heading as="h3">Add the package</Heading>
            <p>One package covers the client, locks, pub/sub, streams, Cluster and Sentinel.</p>
            <InstallCommand />
          </li>
          <li>
            <Heading as="h3">Connect once</Heading>
            <p>Create one client when your app starts and share it. It reconnects by itself.</p>
            <CodeBlock language="csharp">{`await using var redis =
    await RespireClient.ConnectAsync("redis://localhost");`}</CodeBlock>
          </li>
          <li>
            <Heading as="h3">Read and write your types</Heading>
            <p>Values are serialized as JSON by default. Expiry is a parameter.</p>
            <CodeBlock language="csharp">{`await redis.SetAsync("user:1", new User("Ada", 36),
    expiry: TimeSpan.FromMinutes(5));

User? user = await redis.GetAsync<User>("user:1");`}</CodeBlock>
          </li>
        </ol>
        <p className={styles.stepsMore}>
          Using ASP.NET Core? <Link to="/docs/integrations/dependency-injection">Register it with AddRespire</Link>, or{' '}
          <Link to="/docs/getting-started">build a small app in five minutes</Link>.
        </p>
      </div>
    </section>
  );
}

const recipes = [
  {
    id: 'cache-aside',
    label: 'Cache-aside',
    summary: 'Memory hit, else Redis, else your factory. Concurrent misses share one factory call.',
    to: '/docs/fundamentals/client-side-caching',
    code: `var redis = await RespireClient.ConnectAsync(new RespireOptions
{
    Endpoints = { new RespireEndpoint("localhost") },
    ClientSideCache = new() { CoalesceConcurrentMisses = true },
});

User? user = await redis.GetOrSetAsync<User>(
    "user:42", LoadUserAsync, TimeSpan.FromMinutes(5));`,
  },
  {
    id: 'lock',
    label: 'Lock',
    summary: 'A distributed lock that renews itself. Disposing the attempt releases it.',
    to: '/docs/guides/distributed-locks',
    code: `await using var attempt = await redis.Locks.AcquireAsync(
    "locks:report", TimeSpan.FromSeconds(30), keepAlive: true);

if (attempt.Acquired)
{
    await RunReportAsync(attempt.Lock.KeepAliveCancellationToken);
}`,
  },
  {
    id: 'rate-limit',
    label: 'Rate limit',
    summary: 'A standard .NET RateLimiter shared by every server. The ASP.NET Core middleware accepts it.',
    to: '/docs/guides/coordination#redis-backed-rate-limits',
    code: `// NuGet: Respire.Coordination (C# 14+ for redis.Coordination)
using Respire.Coordination;
using Microsoft.AspNetCore.Http; // ASP.NET Core Results

await using var limiter =
    redis.Coordination.RateLimiters.SlidingWindow(
        $"limits:api:{userId}",
        permitLimit: 100,
        window: TimeSpan.FromMinutes(1),
        segments: 6);

using var lease = await limiter.AcquireAsync(1);
if (!lease.IsAcquired)
    return Results.StatusCode(429); // Over the limit.`,
  },
  {
    id: 'transaction',
    label: 'Transaction',
    summary: 'Read, decide, write. If another client changes the key first, Respire runs the callback again.',
    to: '/docs/guides/batches-and-transactions#automatic-watched-transaction-retries',
    code: `await redis.RunTransactionWithReadsAsync(["stock:42"],
    async (reads, transaction, token) =>
    {
        var text = await reads.GetStringAsync("stock:42", token);
        long stock = long.Parse(text ?? "0");
        if (stock > 0)
            transaction.Set("stock:42", stock - 1);
    });`,
  },
  {
    id: 'queue',
    label: 'Queue',
    summary: 'Deduplicated sends, visibility timeouts, and redelivery when a worker dies.',
    to: '/docs/guides/reliable-queues',
    code: `// NuGet: Respire.Streaming
using Respire.Streaming;
using System.Text;

var queue = new RespireReliableQueue<string>(redis, "emails",
    Encoding.UTF8.GetBytes, Encoding.UTF8.GetString);

await queue.SendAsync("ada@example.com", deduplicationId: "42");

var timeout = TimeSpan.FromSeconds(30);
foreach (var message in await queue.ReceiveAsync(timeout))
{
    await SendEmailAsync(message.Payload);
    await queue.AckAsync(message);
}`,
  },
  {
    id: 'pubsub',
    label: 'Pub/sub',
    summary: 'A subscription is an IAsyncEnumerable. Read it with await foreach.',
    to: '/docs/guides/pub-sub',
    code: `await using var orders = await redis.SubscribeAsync("orders");

await foreach (var message in orders)
{
    Console.WriteLine(message.Text);
}`,
  },
  {
    id: 'testing',
    label: 'Tests',
    summary: 'An in-memory server with a fake clock. Expire a key by moving the clock, not by waiting.',
    to: '/docs/guides/in-memory-testing',
    code: `// NuGet: Respire.Testing
using Respire;
using Respire.Testing;

var clock = new RespireFakeClock();
await using var server = new RespireFakeServer(clock);
await using var client =
    await RespireClient.ConnectAsync(server.CreateOptions());

await client.SetAsync("session", "abc",
    expiry: TimeSpan.FromMinutes(20));
clock.Advance(TimeSpan.FromMinutes(21));

string? expired = await client.GetStringAsync("session"); // null`,
  },
];

function Recipes() {
  const [active, setActive] = useState(recipes[0].id);
  const recipe = recipes.find((item) => item.id === active);
  const onKeyDown = tabKeyHandler(recipes, active, setActive, 'recipe-tab-');

  return (
    <Section
      className={styles.recipesSection}
      title="The hard parts, one call each"
      aside={
        <div className={styles.trace}>
          <div className={styles.traceTabs} role="tablist" aria-label="Recipes">
            {recipes.map((item) => (
              <button
                key={item.id}
                type="button"
                role="tab"
                id={`recipe-tab-${item.id}`}
                aria-selected={item.id === active}
                aria-controls="recipe-panel"
                tabIndex={item.id === active ? 0 : -1}
                className={clsx(styles.traceTab, item.id === active && styles.traceTabActive)}
                onClick={() => setActive(item.id)}
                onKeyDown={onKeyDown}>
                {item.label}
              </button>
            ))}
          </div>
          <div className={styles.recipePanel} id="recipe-panel" role="tabpanel" aria-labelledby={`recipe-tab-${recipe.id}`} tabIndex={0}>
            <p>{recipe.summary}</p>
            <CodeBlock language="csharp">{recipe.code}</CodeBlock>
            <Link to={recipe.to}>Read the guide</Link>
          </div>
        </div>
      }>
      <p>
        Locks, rate limits, queues, and retrying transactions are where Redis code usually gets long. In Respire
        each one is a method on the client you already have.
      </p>
      <Link to="/docs/guides/coordination">See every coordination primitive</Link>
    </Section>
  );
}

const catalogue = [
  {
    title: 'Data types',
    links: [
      ['Strings and keys', '/docs/commands/strings-and-keys'],
      ['Hashes, lists, sets, sorted sets, streams', '/docs/commands/collections'],
      ['JSON', '/docs/guides/json'],
      ['Search', '/docs/guides/search'],
      ['Time series', '/docs/guides/timeseries'],
      ['Probabilistic types', '/docs/guides/probabilistic'],
      ['Vector sets', '/docs/guides/vector-sets'],
    ],
  },
  {
    title: 'Coordination',
    links: [
      ['Distributed locks', '/docs/guides/distributed-locks'],
      ['Blocking work queues', '/docs/guides/blocking-queues'],
      ['Pub/sub', '/docs/guides/pub-sub'],
      ['Keyspace notifications', '/docs/guides/keyspace-notifications'],
      ['Batches and transactions', '/docs/guides/batches-and-transactions'],
      ['Fencing locks and leases', '/docs/guides/coordination'],
    ],
  },
  {
    title: 'Production',
    links: [
      ['Connections, cluster, and Sentinel', '/docs/fundamentals/connections'],
      ['Reconnect policy', '/docs/guides/reconnect-policy'],
      ['Failover groups', '/docs/guides/failover-groups'],
      ['AWS IAM credentials', '/docs/guides/aws-iam-credentials'],
      ['Azure Managed Redis', '/docs/guides/azure-managed-redis'],
      ['OpenTelemetry', '/docs/integrations/observability'],
    ],
  },
  {
    title: '.NET integration',
    links: [
      ['Dependency injection', '/docs/integrations/dependency-injection'],
      ['IDistributedCache and HybridCache', '/docs/integrations/caching'],
      ['Values and serialization', '/docs/fundamentals/values-and-serialization'],
      ['Value codecs', '/docs/guides/value-codecs'],
      ['Testing with containers', '/docs/guides/testing-containers'],
      ['In-memory test server', '/docs/guides/in-memory-testing'],
    ],
  },
];

function Catalogue() {
  return (
    <section className={styles.catalogueSection}>
      <div className="container">
        <Heading as="h2" className={styles.catalogueTitle}>What the docs cover</Heading>
        <div className={styles.catalogue}>
          {catalogue.map((group) => (
            <div key={group.title} className={styles.catalogueGroup}>
              <Heading as="h3">{group.title}</Heading>
              <ul>
                {group.links.map(([label, to]) => (
                  <li key={to}>
                    <Link to={to}>{label}</Link>
                  </li>
                ))}
              </ul>
            </div>
          ))}
        </div>
      </div>
    </section>
  );
}

function Closing() {
  return (
    <section className={styles.closing}>
      <div className={clsx('container', styles.closingInner)}>
        <div className={styles.closingCopy}>
          <Heading as="h2">Try Respire in your next .NET application.</Heading>
          <InstallCommand className={styles.installDark} />
          <div className={styles.actions}>
            <Link className={styles.primaryButton} to="/docs/getting-started">Get started</Link>
            <Link className={styles.secondaryButton} to="/docs/stackexchange-redis">Coming from StackExchange.Redis</Link>
            <Link className={styles.secondaryButton} href="https://github.com/thomhurst/Respire/issues">Open an issue</Link>
          </div>
        </div>
      </div>
    </section>
  );
}

export default function Home() {
  return (
    <Layout title="Redis client for .NET" description="Respire is a fast, typed, async-first Redis client for .NET with server-assisted client-side caching.">
      <main className={styles.home}>
        <Hero />
        <Section
          className={styles.cacheSection}
          title="Repeat reads never leave your app"
          aside={
            <>
              <CacheRace />
              <p className={styles.scaleNote}>
                Measured with BenchmarkDotNet on {benchmarks.runtime}: {benchmarks.cacheGet.server} for a GET from a
                local Redis server, {benchmarks.cacheGet.hit} and nothing allocated for a cache hit.{' '}
                <Link to="/docs/benchmarks">See the benchmarks</Link>.
              </p>
            </>
          }>
          <p>
            Turn on client-side caching and the values you read stay in your app's memory. When a key changes, Redis
            tells Respire, and the old copy is dropped. You don't write any invalidation code.
          </p>
          <CodeBlock language="csharp">{`var options = new RespireOptions
{
    Endpoints = { new("localhost") },
    ClientSideCache = new(),
};`}</CodeBlock>
          <Link to="/docs/fundamentals/client-side-caching">Read about client-side caching</Link>
        </Section>
        <Steps />
        <Recipes />
        <Section
          title="Calls made together are sent together"
          aside={<PipelineDemo />}>
          <p>
            Each <code>await</code> looks like its own round trip. Calls that happen at the same time are sent to
            Redis together, and the replies are matched back to the right caller. There is no batching switch to
            remember.
          </p>
          <Link to="/docs/performance">How Respire stays fast</Link>
        </Section>
        <Section
          title="A worker waiting for a job never blocks the rest"
          aside={<BlockingDemo />}>
          <p>
            Blocking reads such as <code>LeftPopAsync</code> with <code>waitFor</code> hold a connection until data
            arrives. Respire gives them their own connections, so a worker waiting 30 seconds for a job never delays
            the reads behind it.
          </p>
          <CodeBlock language="csharp">{`string? job = await redis.Lists.LeftPopAsync(
    "jobs",
    waitFor: TimeSpan.FromSeconds(30));`}</CodeBlock>
          <Link to="/docs/guides/blocking-queues">Build a work queue</Link>
        </Section>
        <Section
          className={styles.underTheHood}
          title="Under the hood"
          aside={<WireTrace />}>
          <p>
            You never need to see it, but Redis talks a small text protocol called RESP. If you're curious, pick a
            command to see what Respire sends, what Redis replies, and the value your code gets back.
          </p>
          <Link to="/docs/fundamentals/values-and-serialization">Values and serialization</Link>
        </Section>
        <Catalogue />
        <Closing />
      </main>
    </Layout>
  );
}
