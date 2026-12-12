import {useState} from 'react';
import ComparisonBarChart from './ComparisonBarChart';
import data from '@site/src/data/stress-tests.json';
import styles from './StressTests.module.css';

const {scenarios, environment} = data;
const integer = new Intl.NumberFormat('en-US', {maximumFractionDigits: 0});
const compact = new Intl.NumberFormat('en-US', {notation: 'compact', maximumFractionDigits: 1});

const micros = (ns) => `${(ns / 1_000).toLocaleString('en-US', {minimumFractionDigits: 1, maximumFractionDigits: 1})} μs`;

function duration(seconds) {
  if (seconds % 60 !== 0) {
    return `${seconds} seconds`;
  }

  const minutes = seconds / 60;
  return minutes === 1 ? 'one minute' : `${minutes} minutes`;
}

function ratioRange(metric) {
  const ratios = scenarios
    .filter(({other}) => other[metric] > 0)
    .map(({other, respire}) => respire[metric] / other[metric]);
  const low = Math.min(...ratios).toFixed(2);
  const high = Math.max(...ratios).toFixed(2);
  return low === high ? `${low}×` : `${low}–${high}×`;
}

const summaries = [
  {metric: 'opsPerSecond', label: 'Throughput', hint: 'higher is better'},
  {metric: 'p99Ns', label: 'p99 latency', hint: 'lower is better'},
  {metric: 'cpuNs', label: 'CPU time', hint: 'lower is better'},
  {metric: 'allocatedBytes', label: 'Allocated memory', hint: 'lower is better'},
];

export function StressSummary() {
  return (
    <dl className={styles.summary}>
      {summaries.map(({metric, label, hint}) => (
        <div className={styles.stat} key={metric}>
          <dt>{label}</dt>
          <dd>
            <span className={styles.statValue}>{ratioRange(metric)}</span>{' '}
            <span className={styles.statHint}>{hint}</span>
          </dd>
        </div>
      ))}
    </dl>
  );
}

export function StressSetup() {
  return `${data.concurrency} concurrent callers share each client for ${duration(data.durationSeconds)} per workload, `
    + `after a ${data.warmupSeconds}-second warmup, with ${integer.format(data.valueSizeBytes)}-byte values`;
}

export function StressBarChart({metric, ...chart}) {
  return (
    <ComparisonBarChart
      {...chart}
      showRatio
      data={scenarios.map(({label, other, respire}) => ({
        label,
        other: other[metric],
        respire: respire[metric],
      }))}
    />
  );
}

const WIDTH = 300;
const HEIGHT = 100;

function linePath(samples, max) {
  const step = WIDTH / Math.max(samples.length - 1, 1);
  return samples
    .map((value, index) => `${index === 0 ? 'M' : 'L'}${(index * step).toFixed(1)},${(HEIGHT - (value / max) * HEIGHT).toFixed(1)}`)
    .join('');
}

function TimelinePanel({label, other, respire}) {
  // Position along the run from 0 to 1, or null when the pointer is elsewhere.
  const [position, setPosition] = useState(null);
  const max = Math.max(...other.samples, ...respire.samples) * 1.05;
  const at = ({samples, opsPerSecond}) =>
    position === null ? opsPerSecond : samples[Math.round(position * (samples.length - 1))];

  function track(event) {
    const {left, width} = event.currentTarget.getBoundingClientRect();
    setPosition(Math.min(Math.max((event.clientX - left) / width, 0), 1));
  }

  return (
    <div className={styles.panel}>
      <div className={styles.panelHeader}>
        <strong>{label}</strong>
        <span>{position === null ? 'average' : `at ${Math.round(position * data.durationSeconds)} s`}</span>
      </div>
      <div className={styles.readout}>
        <span><i className={styles.respireKey} aria-hidden="true" />Respire <b>{compact.format(at(respire))}</b></span>
        <span><i className={styles.otherKey} aria-hidden="true" />SE.Redis <b>{compact.format(at(other))}</b></span>
      </div>
      <div
        className={styles.plot}
        onPointerMove={track}
        onPointerDown={track}
        onPointerLeave={() => setPosition(null)}
      >
        <svg
          viewBox={`0 0 ${WIDTH} ${HEIGHT}`}
          preserveAspectRatio="none"
          role="img"
          aria-label={`${label} operations per second over the run. ${[['Respire', respire], ['StackExchange.Redis', other]]
            .map(([name, {samples}]) => `${name}: ${compact.format(Math.min(...samples))} to ${compact.format(Math.max(...samples))}`)
            .join('. ')}.`}
        >
          <line className={styles.grid} x1="0" x2={WIDTH} y1={HEIGHT / 2} y2={HEIGHT / 2} />
          <path className={styles.otherLine} d={linePath(other.samples, max)} />
          <path className={styles.respireLine} d={linePath(respire.samples, max)} />
        </svg>
        {position !== null && (
          <span className={styles.crosshair} style={{left: `${position * 100}%`}} aria-hidden="true" />
        )}
      </div>
      <div className={styles.axis} aria-hidden="true">
        <span>0 s</span>
        <span>{data.durationSeconds} s</span>
      </div>
    </div>
  );
}

export function StressTimeline() {
  return (
    <figure className={styles.timeline}>
      <figcaption>
        <strong className={styles.title}>Operations per second over the run</strong>
        <span className={styles.description}>
          Every vertical axis starts at zero and has its own scale. A flat line means steady throughput.
          Point at a chart to read a moment in the run.
        </span>
      </figcaption>
      <div className={styles.panels}>
        {scenarios.map((scenario) => <TimelinePanel key={scenario.name} {...scenario} />)}
      </div>
    </figure>
  );
}

export function StressWorkloads() {
  return (
    <table>
      <thead>
        <tr><th>Workload</th><th>What one operation does</th></tr>
      </thead>
      <tbody>
        {scenarios.map(({name, label, description}) => (
          <tr key={name}><td>{label}</td><td>{description}</td></tr>
        ))}
      </tbody>
    </table>
  );
}

export function StressTable() {
  return (
    <div className={styles.tableScroll}>
      <table>
        <thead>
          <tr>
            <th>Workload</th><th>Client</th><th>Ops/s</th><th>p50</th><th>p99</th><th>p99.9</th>
          </tr>
        </thead>
        <tbody>
          {scenarios.flatMap(({name, label, other, respire}) =>
            [['StackExchange.Redis', other], ['Respire', respire]].map(([client, result]) => (
              <tr key={`${name}-${client}`}>
                <td>{label}</td>
                <td>{client}</td>
                <td>{integer.format(result.opsPerSecond)}</td>
                <td>{micros(result.p50Ns)}</td>
                <td>{micros(result.p99Ns)}</td>
                <td>{micros(result.p999Ns)}</td>
              </tr>
            )))}
        </tbody>
      </table>
    </div>
  );
}

export function StressEnvironment() {
  const rows = [
    ['Measured', data.generatedAt],
    ['Runtime', `${environment.runtime} on ${environment.operatingSystem}`],
    ['CPU', `${environment.cpu}, ${environment.clientCores} logical cores for the client`],
    ['Redis', `${environment.redis}, on the same machine with its own cores`],
    ['StackExchange.Redis', environment.stackExchange],
    ['Protocol', `${data.protocol} for both clients`],
  ];

  return (
    <table>
      <tbody>
        {rows.map(([name, value]) => (
          <tr key={name}><th scope="row">{name}</th><td>{value}</td></tr>
        ))}
      </tbody>
    </table>
  );
}
