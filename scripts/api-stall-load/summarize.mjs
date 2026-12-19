#!/usr/bin/env node
// Summarizes one run.sh output directory into summary.json (AGT-3369).
//
// AGT-4797: `memory` holds the three numbers of the memory load test for the
// steady state, after the first WARMUP_SECONDS (default 180) of counters:
// allocation rate, gen2 frequency and the live heap of the final gcdump. The
// startup figures are kept apart, because the API parses the whole attempt
// archive once at start.
//
// Usage: WARMUP_SECONDS=180 node scripts/api-stall-load/summarize.mjs <run-dir>

import { existsSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';

const dir = process.argv[2];
if (!dir) {
  console.error('usage: summarize.mjs <run-dir>');
  process.exit(2);
}

const lines = (file) => (existsSync(join(dir, file)) ? readFileSync(join(dir, file), 'utf8').trim().split('\n').slice(1) : []);
const max = (xs) => xs.reduce((m, x) => Math.max(m, x), 0);
const mean = (xs) => (xs.length ? xs.reduce((s, x) => s + x, 0) / xs.length : 0);
const mb = (bytes) => Math.round(bytes / (1024 * 1024));

// counters.csv: Timestamp,Provider,Counter Name,Counter Type,Value. Heap size is
// the sum of the generation sizes reported for the same timestamp.
const series = new Map();
const ticks = [];
for (const line of lines('counters.csv')) {
  const parts = line.split(',');
  const value = Number(parts.at(-1));
  const name = parts.slice(2, -2).join(',');
  const at = parts[0];
  if (ticks.at(-1) !== at && !ticks.includes(at)) ticks.push(at);
  if (!series.has(name)) series.set(name, new Map());
  series.get(name).set(at, value);
}
const values = (name) => [...(series.get(name)?.values() ?? [])];
const heapByTime = new Map();
for (const [name, points] of series) {
  if (!name.startsWith('dotnet.gc.last_collection.heap.size')) continue;
  for (const [at, v] of points) heapByTime.set(at, (heapByTime.get(at) ?? 0) + v);
}
const heap = [...heapByTime.values()];
const pause = values('dotnet.gc.pause.time (s / 5 sec)');
const pool = values('dotnet.thread_pool.thread.count ({thread} / 5 sec)');
const queue = values('dotnet.thread_pool.queue.length ({work_item} / 5 sec)');
const gen2 = values('dotnet.gc.collections ({collection} / 5 sec)[gc.heap.generation=gen2]');
const allocated = values('dotnet.gc.heap.total_allocated (By / 5 sec)');
const cpuUser = values('dotnet.process.cpu.time (s / 5 sec)[cpu.mode=user]');
const cpuSystem = values('dotnet.process.cpu.time (s / 5 sec)[cpu.mode=system]');

const threadRows = lines('threads.csv').map((l) => l.split(',').map(Number));
const osThreads = threadRows.map((r) => r[1]).filter(Number.isFinite);
const rssMb = threadRows.map((r) => r[2] / 1024).filter(Number.isFinite);

const probes = lines('probe.csv').map((l) => Number(l.split(',')[1])).filter(Number.isFinite);
const sorted = [...probes].sort((a, b) => a - b);
const pct = (p) => (sorted.length ? sorted[Math.min(sorted.length - 1, Math.floor((p / 100) * sorted.length))] : 0);

const apiLog = existsSync(join(dir, 'api.log')) ? readFileSync(join(dir, 'api.log'), 'utf8') : '';
const stallLines = apiLog.split('\n').filter((l) => l.includes('api-stall delayMs='));
const stallDelays = stallLines.map((l) => Number(/api-stall delayMs=(\d+)/.exec(l)?.[1])).filter(Number.isFinite);

// Counters tick every 5 s; the steady state starts WARMUP_SECONDS after the first tick.
const warmupSeconds = Number(process.env.WARMUP_SECONDS ?? 180);
const steadyFrom = new Set(ticks.slice(Math.ceil(warmupSeconds / 5)));
const startupTicks = new Set(ticks.slice(0, Math.ceil(warmupSeconds / 5)));
const within = (name, set) => [...(series.get(name)?.entries() ?? [])].filter(([at]) => set.has(at)).map(([, v]) => v);
const ALLOCATED = 'dotnet.gc.heap.total_allocated (By / 5 sec)';
const GEN2 = 'dotnet.gc.collections ({collection} / 5 sec)[gc.heap.generation=gen2]';
const PAUSE = 'dotnet.gc.pause.time (s / 5 sec)';
const churn = (set) => {
  const alloc = within(ALLOCATED, set);
  const seconds = alloc.length * 5;
  const gen2Count = within(GEN2, set).reduce((s, x) => s + x, 0);
  const pauseSeconds = within(PAUSE, set).reduce((s, x) => s + x, 0);
  return {
    seconds,
    allocationMiBPerSecond: seconds ? Math.round(alloc.reduce((s, x) => s + x, 0) / seconds / (1024 * 1024)) : null,
    allocationMiBPerSecondMax5s: Math.round(max(alloc) / 5 / (1024 * 1024)),
    gen2Collections: gen2Count,
    gen2PerMinute: seconds ? Number((gen2Count * 60 / seconds).toFixed(2)) : null,
    gen2IntervalSeconds: gen2Count ? Math.round(seconds / gen2Count) : null,
    gcPausePercent: seconds ? Number((pauseSeconds * 100 / seconds).toFixed(1)) : null,
  };
};
const liveHeap = (file) => {
  if (!existsSync(join(dir, file))) return null;
  const match = /([\d,.]+)\s+GC Heap bytes/.exec(readFileSync(join(dir, file), 'utf8'));
  return match ? Math.round(Number(match[1].replace(/[,.]/g, '')) / 1e6) : null;
};
const monitor = existsSync(join(dir, 'api-memory.json'))
  ? (() => { try { return JSON.parse(readFileSync(join(dir, 'api-memory.json'), 'utf8')); } catch { return null; } })()
  : null;
const drive = existsSync(join(dir, 'drive-summary.json')) ? JSON.parse(readFileSync(join(dir, 'drive-summary.json'), 'utf8')) : null;
const lohByTime = series.get('dotnet.gc.last_collection.heap.size (By)[gc.heap.generation=loh]');
const fragmentation = series.get('dotnet.gc.last_collection.heap.fragmentation.size (By)[gc.heap.generation=loh]');

const summary = {
  memory: {
    warmupSeconds,
    steady: churn(steadyFrom),
    startup: churn(startupTicks),
    liveHeapMb: liveHeap('heap-end.txt'),
    gcCommittedMb: (() => {
      const committed = within('dotnet.gc.last_collection.memory.committed_size (By)', steadyFrom);
      return { mean: mb(mean(committed)), max: mb(max(committed)) };
    })(),
    lohMbEnd: lohByTime ? mb([...lohByTime.values()].at(-1) ?? 0) : null,
    lohFragmentationMbEnd: fragmentation ? mb([...fragmentation.values()].at(-1) ?? 0) : null,
    monitor: monitor && typeof monitor.usedBytes === 'number' ? {
      churnStatus: monitor.churnStatus ?? null,
      allocationMiBPerSecond: monitor.allocationBytesPerSecond == null ? null : Math.round(monitor.allocationBytesPerSecond / (1024 * 1024)),
      gen2PerMinute: monitor.gen2PerMinute ?? null,
      gcPausePercent: monitor.gcPausePercent ?? null,
      windowSeconds: monitor.churnWindowSeconds ?? null,
      lastChurnCrossing: monitor.lastChurnCrossing ?? null,
      usedMb: mb(monitor.usedBytes),
      peakMb: mb(monitor.peakBytes),
    } : null,
    requests: drive ? { total: drive.requests, errors: drive.errors } : null,
  },
  heapMb: { mean: mb(mean(heap)), max: mb(max(heap)), end: mb(heap.at(-1) ?? 0) },
  rssMb: { mean: Math.round(mean(rssMb)), max: Math.round(max(rssMb)) },
  osThreads: { mean: Math.round(mean(osThreads)), max: max(osThreads), end: osThreads.at(-1) ?? 0 },
  threadPoolThreads: { mean: Math.round(mean(pool)), max: max(pool) },
  threadPoolQueueMax: max(queue),
  gcPauseSeconds: { total: Number(pause.reduce((s, x) => s + x, 0).toFixed(2)), maxPer5s: Number(max(pause).toFixed(2)) },
  gen2Collections: gen2.reduce((s, x) => s + x, 0),
  allocatedMbPerSecond: Math.round(mean(allocated) / 5 / (1024 * 1024)),
  cpuCoresMean: Number(((mean(cpuUser) + mean(cpuSystem)) / 5).toFixed(2)),
  probe: {
    count: probes.length,
    p50Ms: Math.round(pct(50)),
    p99Ms: Math.round(pct(99)),
    maxMs: Math.round(sorted.at(-1) ?? 0),
    over5s: probes.filter((x) => x > 5000).length,
    over1s: probes.filter((x) => x > 1000).length,
  },
  detector: stallDelays.length ? { warnings: stallDelays.length, maxDelayMs: max(stallDelays), over5s: stallDelays.filter((d) => d >= 5000).length } : null,
};
writeFileSync(join(dir, 'summary.json'), JSON.stringify(summary, null, 2) + '\n');
console.log(JSON.stringify(summary, null, 2));
