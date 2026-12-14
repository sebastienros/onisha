#!/usr/bin/env node
// Compares two BenchmarkDotNet artifact directories (*-report-*.json) and outputs a GitHub Markdown diff table.
// Usage:
//   node tools/compare_benchmarks.mjs <base-dir> <head-dir> [--threshold 10] [--out report.md] [--fail-on-regression]

import fs from 'node:fs';
import path from 'node:path';

function parseArgs(argv) {
  const opts = { baseDir: null, headDir: null, threshold: 10, outPath: null, failOnRegression: false };
  const pos = [];
  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    if (a === '--threshold' && i + 1 < argv.length) opts.threshold = Number(argv[++i]);
    else if (a === '--out' && i + 1 < argv.length) opts.outPath = argv[++i];
    else if (a === '--fail-on-regression') opts.failOnRegression = true;
    else if (!a.startsWith('-')) pos.push(a);
  }
  opts.baseDir = pos[0] ?? null;
  opts.headDir = pos[1] ?? null;
  return opts;
}

function findReportFiles(dir) {
  const results = [];
  if (!dir || !fs.existsSync(dir)) return results;
  const walk = (d) => {
    for (const entry of fs.readdirSync(d, { withFileTypes: true })) {
      const full = path.join(d, entry.name);
      if (entry.isDirectory()) walk(full);
      else if (/-report-(full|brief)(-compressed)?\.json$/i.test(entry.name)) results.push(full);
    }
  };
  walk(dir);
  return results.sort();
}

function loadBenchmarks(dir) {
  const map = new Map();
  let hostInfo = null;
  for (const file of findReportFiles(dir)) {
    const data = JSON.parse(fs.readFileSync(file, 'utf8'));
    if (!hostInfo && data.HostEnvironmentInfo) hostInfo = data.HostEnvironmentInfo;
    for (const b of data.Benchmarks ?? []) {
      const typeName = b.Type ?? '';
      const method = b.Method ?? b.MethodTitle ?? '';
      const params = b.Parameters ? ` (${b.Parameters})` : '';
      const key = `${typeName}.${method}${params}`;
      const stats = b.Statistics ?? {};
      const mem = b.Memory ?? {};
      if (typeof stats.Mean !== 'number') continue;
      map.set(key, {
        key,
        type: typeName,
        method: `${method}${params}`,
        mean: stats.Mean,
        median: stats.Median ?? stats.Mean,
        stdErr: stats.StandardError ?? 0,
        allocated: typeof mem.BytesAllocatedPerOperation === 'number' ? mem.BytesAllocatedPerOperation : null,
      });
    }
  }
  return { map, hostInfo };
}

function formatNs(ns) {
  if (ns >= 1e9) return `${(ns / 1e9).toFixed(2)} s`;
  if (ns >= 1e6) return `${(ns / 1e6).toFixed(2)} ms`;
  if (ns >= 1e3) return `${(ns / 1e3).toFixed(2)} us`;
  return `${ns.toFixed(1)} ns`;
}

function formatBytes(b) {
  if (b === null || b === undefined) return '-';
  if (b === 0) return '0 B';
  if (Math.abs(b) >= 1024 * 1024) return `${(b / (1024 * 1024)).toFixed(2)} MB`;
  if (Math.abs(b) >= 1024) return `${(b / 1024).toFixed(2)} KB`;
  return `${Math.round(b)} B`;
}

const opts = parseArgs(process.argv.slice(2));
if (!opts.baseDir || !opts.headDir) {
  console.error('Usage: node tools/compare_benchmarks.mjs <base-dir> <head-dir> [--threshold 10] [--out report.md] [--fail-on-regression]');
  process.exit(2);
}

const base = loadBenchmarks(opts.baseDir);
const head = loadBenchmarks(opts.headDir);

if (base.map.size === 0 || head.map.size === 0) {
  console.error(`No BenchmarkDotNet JSON reports found (base=${base.map.size}, head=${head.map.size}).`);
  process.exit(1);
}

const rows = [];
let improved = 0;
let regressed = 0;
let same = 0;
let added = 0;
let logRatioSum = 0;
let ratioCount = 0;

for (const [key, h] of head.map) {
  const b = base.map.get(key);
  if (!b) {
    added++;
    rows.push({
      benchmark: `${h.type}.${h.method}`,
      baseMean: '-',
      headMean: formatNs(h.mean),
      pctStr: '-',
      baseAlloc: '-',
      headAlloc: formatBytes(h.allocated),
      status: '🆕 New',
      sortRank: 3,
      pct: 0,
    });
    continue;
  }
  const ratio = h.mean / Math.max(b.mean, 0.001);
  const pct = (ratio - 1) * 100;
  const noiseFloor = 2 * (b.stdErr + h.stdErr);
  const significant = Math.abs(h.mean - b.mean) > noiseFloor || noiseFloor === 0;
  const allocRegressed = b.allocated === 0 && h.allocated !== null && h.allocated > 0;

  let status = 'Same';
  let icon = '⚪';
  if ((pct > opts.threshold && significant) || allocRegressed) {
    status = allocRegressed && !(pct > opts.threshold && significant) ? 'Alloc Regressed' : 'Regressed';
    icon = '🔴';
    regressed++;
  } else if (pct < -opts.threshold && significant) {
    status = 'Improved';
    icon = '🟢';
    improved++;
  } else {
    same++;
  }

  logRatioSum += Math.log(ratio);
  ratioCount++;

  rows.push({
    benchmark: `${h.type}.${h.method}`,
    baseMean: formatNs(b.mean),
    headMean: formatNs(h.mean),
    pctStr: `${pct >= 0 ? '+' : ''}${pct.toFixed(1)}% (${ratio.toFixed(2)}x)`,
    baseAlloc: formatBytes(b.allocated),
    headAlloc: formatBytes(h.allocated),
    status: `${icon} ${status}`,
    sortRank: icon === '🔴' ? 0 : icon === '🟢' ? 1 : 2,
    pct,
  });
}

rows.sort((a, b) => a.sortRank - b.sortRank || b.pct - a.pct);

const geoRatio = ratioCount > 0 ? Math.exp(logRatioSum / ratioCount) : 1;
const geoPct = (geoRatio - 1) * 100;

const lines = [];
lines.push('## BenchmarkDotNet PR Performance Report');
lines.push('');
if (head.hostInfo) {
  lines.push(`> **Runtime:** ${head.hostInfo.RuntimeVersion ?? 'N/A'} | **CPU:** ${head.hostInfo.ProcessorName ?? 'N/A'} | **Threshold:** ±${opts.threshold}%`);
  lines.push('');
}
const addedText = added > 0 ? `, 🆕 **${added} new**` : '';
lines.push(`**Summary:** ${ratioCount} benchmarks compared — 🔴 **${regressed} regressed**, 🟢 **${improved} improved**, ⚪ **${same} unchanged**${addedText} | Geomean: **${geoPct >= 0 ? '+' : ''}${geoPct.toFixed(1)}% (${geoRatio.toFixed(2)}x)**`);
lines.push('');
lines.push('| Benchmark | Base Mean | PR Mean | Diff | Base Alloc | PR Alloc | Status |');
lines.push('|---|---:|---:|---:|---:|---:|---|');
for (const r of rows) {
  lines.push(`| \`${r.benchmark}\` | ${r.baseMean} | ${r.headMean} | ${r.pctStr} | ${r.baseAlloc} | ${r.headAlloc} | ${r.status} |`);
}
lines.push('');

const report = lines.join('\n');
if (opts.outPath) {
  fs.mkdirSync(path.dirname(path.resolve(opts.outPath)), { recursive: true });
  fs.writeFileSync(opts.outPath, report, 'utf8');
}
process.stdout.write(report);

if (opts.failOnRegression && regressed > 0) {
  process.exit(1);
}
