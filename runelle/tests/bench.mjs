import { spawn, execFileSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import readline from 'node:readline';
import { performance } from 'node:perf_hooks';
import { fileURLToPath } from 'node:url';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const FOLIO_BIN = path.resolve(__dirname, '../target/folio');
const HERO_HTML = path.resolve(__dirname, '../../docs/assets/folio-hero.html');
const TRIALS = 7;

function median(arr) {
  const s = [...arr].sort((a, b) => a - b);
  return s[Math.floor(s.length / 2)];
}

const binSize = fs.statSync(FOLIO_BIN).size;

// 1. Cold `version` startup
const verTimes = [];
for (let i = 0; i < TRIALS; i++) {
  const t0 = performance.now();
  execFileSync(FOLIO_BIN, ['version'], { stdio: 'ignore' });
  verTimes.push(performance.now() - t0);
}

// 2. Cold headless `folio-hero.html` render (including Chart + Mermaid + PNG encode)
const heroTimes = [];
let heroPngBytes = 0;
const tmpPng = path.join(os.tmpdir(), `folio-bench-hero-${Date.now()}.png`);
for (let i = 0; i < TRIALS; i++) {
  const t0 = performance.now();
  execFileSync(FOLIO_BIN, ['render', HERO_HTML, tmpPng, '--width=1200'], { stdio: 'ignore' });
  heroTimes.push(performance.now() - t0);
  heroPngBytes = fs.statSync(tmpPng).size;
}
fs.rmSync(tmpPng, { force: true });

// 3. Broker cold `hello`, `load`, `snapshot`, `screenshot`, and RSS
const helloTimes = [];
const loadTimes = [];
const snapTimes = [];
const shotTimes = [];
const rssMiB = [];

for (let i = 0; i < TRIALS; i++) {
  const t0 = performance.now();
  const proc = spawn(FOLIO_BIN, ['--broker', `--arcana-parent-pid=${process.pid}`], {
    stdio: ['pipe', 'pipe', 'ignore'],
  });
  const rl = readline.createInterface({ input: proc.stdout });
  const pending = new Map();
  rl.on('line', (line) => {
    const m = JSON.parse(line);
    const fn = pending.get(m.id);
    if (fn) { pending.delete(m.id); fn(m); }
  });
  let seq = 0;
  const req = (op, body = {}) => new Promise((res) => {
    const id = `b${++seq}`;
    pending.set(id, res);
    proc.stdin.write(JSON.stringify({ id, op, ...body }) + '\n');
  });

  await req('hello');
  helloTimes.push(performance.now() - t0);

  const t1 = performance.now();
  await req('load', { urlLabel: 'about:blank', html: fs.readFileSync(HERO_HTML, 'utf8') });
  loadTimes.push(performance.now() - t1);

  const t2 = performance.now();
  await req('snapshot');
  snapTimes.push(performance.now() - t2);

  const t3 = performance.now();
  await req('screenshot');
  shotTimes.push(performance.now() - t3);

  try {
    const st = fs.readFileSync(`/proc/${proc.pid}/status`, 'utf8');
    const m = st.match(/VmRSS:\s+(\d+)\s+kB/);
    if (m) rssMiB.push(Number(m[1]) / 1024);
  } catch {}

  await req('close');
  await new Promise((r) => proc.once('exit', r));
}

console.log(JSON.stringify({
  trials: TRIALS,
  binaryBytes: binSize,
  heroPngBytes,
  medianColdVersionMs: Number(median(verTimes).toFixed(2)),
  medianBrokerHelloMs: Number(median(helloTimes).toFixed(2)),
  medianHeroRenderMs: Number(median(heroTimes).toFixed(2)),
  medianBrokerLoadHeroMs: Number(median(loadTimes).toFixed(2)),
  medianBrokerSnapshotMs: Number(median(snapTimes).toFixed(2)),
  medianBrokerScreenshotMs: Number(median(shotTimes).toFixed(2)),
  medianRssMiB: Number(median(rssMiB).toFixed(2)),
  folioDotnetBudgets: {
    scriptHostColdStartMs: 178,
    firstPaintHeadlessMs: 37,
    maxOrdinaryRssMiB: 61,
  },
}, null, 2));
