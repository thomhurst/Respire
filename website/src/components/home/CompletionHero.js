import {useEffect, useState} from 'react';
import clsx from 'clsx';
import {prefersReducedMotion} from './useDemo';
import styles from './completion.module.css';

// An IntelliSense list opened after `redis.`. Picking an item completes the
// line with a real call and shows what comes back as an inlay hint.
const items = [
  {
    name: 'GetAsync<T>',
    kind: 'method',
    type: 'ValueTask<T?>',
    before: 'User? user = await redis.',
    after: 'GetAsync<User>("user:1");',
    hint: 'User { Name = "Ada", Age = 36 }',
    detail: 'Your own types in and out, serialized as JSON by default.',
  },
  {
    name: 'GetOrSetAsync<T>',
    kind: 'method',
    type: 'ValueTask<T?>',
    before: 'string? name = await redis.',
    after: 'GetOrSetAsync<string>("user:42:name", _ => ValueTask.FromResult<string?>("Ada"), TimeSpan.FromMinutes(5));',
    hint: '"Ada"',
    detail: 'Memory first, then Redis, then your factory. Concurrent misses for the same key on this client share one factory call.',
  },
  {
    name: 'IncrementAsync',
    kind: 'method',
    type: 'ValueTask<long>',
    before: 'long visits = await redis.',
    after: 'IncrementAsync("visits");',
    hint: '1024',
    detail: 'Counters return a long. No value wrapper to unwrap.',
  },
  {
    name: 'Hashes',
    kind: 'property',
    type: 'IRespireHashCommands',
    before: 'string? city = await redis.',
    after: 'Hashes.GetStringAsync("user:1", "city");',
    hint: '"London"',
    detail: 'Every data type has its own group: Hashes, Lists, Sets, SortedSets, Streams.',
  },
  {
    name: 'Locks',
    kind: 'property',
    type: 'IRespireLockCommands',
    before: 'await using var attempt = await redis.',
    after: 'Locks.AcquireAsync("locks:report", TimeSpan.FromSeconds(30), keepAlive: true);',
    hint: 'Acquired = true',
    detail: 'A distributed lock that renews itself until you dispose it.',
  },
  {
    name: 'Coordination',
    kind: 'property',
    type: 'RespireCoordination',
    before: 'await using var limiter = redis.',
    after: 'Coordination.RateLimiters.SlidingWindow("limits:api", 100, TimeSpan.FromMinutes(1), 6);',
    hint: 'a standard .NET RateLimiter',
    detail: 'Requires C# 14+ and the Respire.Coordination NuGet package. Import the Respire.Coordination namespace.',
  },
  {
    name: 'SubscribeAsync',
    kind: 'method',
    type: 'ValueTask<RespireSubscription>',
    before: 'await using var orders = await redis.',
    after: 'SubscribeAsync("orders");',
    hint: 'read it with await foreach',
    detail: 'A subscription is an IAsyncEnumerable of messages.',
  },
];

export default function CompletionHero() {
  const [active, setActive] = useState(0);
  const [open, setOpen] = useState(false);
  const item = items[active];

  // One orchestrated moment: the list opens shortly after load, as if `redis.` was just typed.
  useEffect(() => {
    if (prefersReducedMotion()) {
      setOpen(true);
      return undefined;
    }
    const timer = setTimeout(() => setOpen(true), 450);
    return () => clearTimeout(timer);
  }, []);

  const onKeyDown = (event) => {
    const next = {
      ArrowDown: (active + 1) % items.length,
      ArrowUp: (active - 1 + items.length) % items.length,
      Home: 0,
      End: items.length - 1,
    }[event.key];
    if (next === undefined) {
      return;
    }
    event.preventDefault();
    setActive(next);
  };

  return (
    <figure className={styles.editor} aria-label="Respire in a code editor">
      <div className={styles.tabBar}>
        <span className={styles.tab}>Program.cs</span>
      </div>
      <div className={styles.body}>
        <div className={styles.gutter} aria-hidden="true">
          <span>1</span>
          <span>2</span>
          <span>3</span>
          <span>4</span>
          <span>5</span>
          <span>6</span>
          <span>7</span>
        </div>
        <div className={styles.code}>
          <p className={styles.line}>
            <span className={styles.kw}>await using var</span> redis = <span className={styles.kw}>await</span>{' '}
            <span className={styles.type}>RespireClient</span>.ConnectAsync(<span className={styles.kw}>new</span>{' '}
            <span className={styles.type}>RespireOptions</span>{' {'}
          </p>
          <p className={styles.line}>
            {'    Endpoints = ['}<span className={styles.kw}>new</span>(<span className={styles.str}>"localhost"</span>, 6379)],
          </p>
          <p className={styles.line}>
            {'    ClientSideCache = '}<span className={styles.kw}>new</span>{'() { CoalesceConcurrentMisses = '}
            <span className={styles.kw}>true</span>{' },'}
          </p>
          <p className={styles.line}>{'});'}</p>
          <p className={styles.line}>&nbsp;</p>
          {/* Every completion is laid out in the same cell, so the cell is as tall as the longest one
              and the list below never moves when the active item changes. */}
          <div className={styles.completions} aria-live="polite">
            {items.map((entry, index) => (
              <p
                key={entry.name}
                className={clsx(styles.line, styles.completion, index !== active && styles.completionHidden)}
                aria-hidden={index !== active}>
                <span>{entry.before}</span>
                <span className={styles.completed}>{entry.after}</span>
                <span className={styles.inlay}>{entry.hint}</span>
              </p>
            ))}
          </div>
          <div className={clsx(styles.popup, open && styles.popupOpen)}>
            <ul
              className={styles.list}
              role="listbox"
              aria-label="Members of redis"
              aria-activedescendant={`completion-${active}`}
              tabIndex={0}
              onKeyDown={onKeyDown}>
              {items.map((entry, index) => (
                <li
                  key={entry.name}
                  id={`completion-${index}`}
                  role="option"
                  aria-selected={index === active}
                  className={clsx(styles.option, index === active && styles.optionActive)}
                  onMouseEnter={() => setActive(index)}
                  onClick={() => setActive(index)}>
                  <span className={clsx(styles.glyph, styles[entry.kind])} aria-hidden="true" />
                  <span className={styles.name}>{entry.name}</span>
                  <span className={styles.returns}>{entry.type}</span>
                </li>
              ))}
            </ul>
            <p className={styles.detail}>{item.detail}</p>
          </div>
        </div>
      </div>
      <figcaption className={styles.caption}>Hover the list, or focus it and use the arrow keys.</figcaption>
    </figure>
  );
}
