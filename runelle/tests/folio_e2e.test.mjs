import test from 'node:test';
import assert from 'node:assert/strict';
import { spawn, execFile, execFileSync } from 'node:child_process';
import { promisify } from 'node:util';
import { once } from 'node:events';

const execFileAsync = promisify(execFile);
import crypto from 'node:crypto';
import fs from 'node:fs';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';
import readline from 'node:readline';
import net from 'node:net';
import zlib from 'node:zlib';
import { fileURLToPath } from 'node:url';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const FOLIO_BIN = path.resolve(__dirname, '../target/folio');
const ARCANA_BIN = path.resolve(__dirname, '../../../Arcana/runelle/target/arcana');
const HERO_HTML = path.resolve(__dirname, '../../docs/assets/folio-hero.html');

function createBrokerClient(extraArgs = [], extraEnv = {}) {
  const proc = spawn(
    FOLIO_BIN,
    ['--broker', `--arcana-parent-pid=${process.pid}`, ...extraArgs],
    {
      stdio: ['pipe', 'pipe', 'pipe'],
      env: { ...process.env, ...extraEnv },
    }
  );
  let stderr = '';
  proc.stderr.on('data', (c) => { stderr += c.toString('utf8'); });
  const rl = readline.createInterface({ input: proc.stdout });
  const pending = new Map();
  const events = [];
  rl.on('line', (line) => {
    const msg = JSON.parse(line);
    if (msg.event) {
      events.push(msg);
      return;
    }
    const w = pending.get(msg.id);
    if (w) {
      pending.delete(msg.id);
      w.resolve(msg);
    }
  });
  let seq = 0;
  const req = (op, payload = {}) => {
    const id = `r${++seq}`;
    return new Promise((resolve, reject) => {
      const t = setTimeout(() => {
        pending.delete(id);
        reject(new Error(`Broker timeout for ${op}. stderr=${stderr}`));
      }, 15000);
      pending.set(id, {
        resolve: (m) => { clearTimeout(t); resolve(m); },
      });
      proc.stdin.write(JSON.stringify({ id, op, ...payload }) + '\n');
    });
  };
  const close = async () => {
    if (proc.exitCode === null && proc.signalCode === null) {
      try { await req('close'); } catch {}
      const exited = once(proc, 'exit');
      await Promise.race([exited, new Promise((r) => setTimeout(r, 2000))]);
      if (proc.exitCode === null && proc.signalCode === null) proc.kill('SIGKILL');
    }
  };
  return { proc, req, events, close, getStderr: () => stderr };
}

async function startTestSite() {
  const srv = http.createServer((req, res) => {
    if (req.url === '/api') {
      res.writeHead(200, { 'Content-Type': 'application/json; charset=utf-8' });
      res.end(JSON.stringify({ message: 'live-network-ok' }));
      return;
    }
    if (req.url === '/two') {
      res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' });
      res.end('<!doctype html><html><head><title>Second page</title></head><body><h1>Second page</h1></body></html>');
      return;
    }
    res.writeHead(200, {
      'Content-Type': 'text/html; charset=utf-8',
      'Set-Cookie': 'srv_cookie=hello123; Path=/; HttpOnly',
    });
    res.end(
      '<!doctype html><html><head><title>Folio Live</title></head><body>' +
      '<h1>Folio Live Fixture</h1>' +
      '<a id="next" href="/two">Next page</a>' +
      '<label for="q">Query</label><input id="q" value="init">' +
      '<script>console.log("site-ready");</script></body></html>'
    );
  });
  srv.listen(0, '127.0.0.1');
  await once(srv, 'listening');
  return {
    origin: `http://127.0.0.1:${srv.address().port}`,
    close: () => new Promise((r) => srv.close(r)),
  };
}

async function startArcanaWithRealFolio(extraArgs = [], extraEnv = {}) {
  const proc = spawn(
    ARCANA_BIN,
    ['api', '--backend=folio', `--folio-broker=${FOLIO_BIN}`, '--port=0', ...extraArgs],
    {
      stdio: ['ignore', 'pipe', 'pipe'],
      env: { ...process.env, ...extraEnv },
    }
  );
  let stderr = '';
  proc.stderr.on('data', (c) => { stderr += c.toString('utf8'); });
  const rl = readline.createInterface({ input: proc.stdout });
  const ready = await new Promise((resolve, reject) => {
    const t = setTimeout(() => reject(new Error(`Arcana ready timeout. stderr=${stderr}`)), 10000);
    rl.once('line', (line) => { clearTimeout(t); resolve(JSON.parse(line)); });
    proc.once('exit', (code) => { clearTimeout(t); reject(new Error(`Arcana exited (${code}). stderr=${stderr}`)); });
  });
  const req = (method, p, { token = ready.token, body } = {}) => {
    const headers = { Authorization: `Bearer ${token}` };
    if (body !== undefined) {
      headers['Content-Type'] = 'application/json';
      return fetch(new URL(p, ready.endpoint), { method, headers, body: JSON.stringify(body) });
    }
    return fetch(new URL(p, ready.endpoint), { method, headers });
  };
  const stop = async () => {
    if (proc.exitCode !== null || proc.signalCode !== null) return;
    const exited = once(proc, 'exit');
    proc.kill('SIGTERM');
    await Promise.race([exited, new Promise((r) => setTimeout(r, 3000))]);
    if (proc.exitCode === null && proc.signalCode === null) proc.kill('SIGKILL');
  };
  return { proc, ready, req, stop, getStderr: () => stderr };
}

function connectWs(endpoint, pathAndQuery, token) {
  const u = new URL(endpoint);
  return new Promise((resolve, reject) => {
    const sock = net.createConnection({ host: u.hostname, port: Number(u.port) });
    const key = crypto.randomBytes(16).toString('base64');
    let buf = Buffer.alloc(0);
    let upgraded = false;
    const messages = [];
    const waiters = [];
    const dispatch = () => {
      while (buf.length >= 2) {
        let plen = buf[1] & 0x7f;
        let pos = 2;
        if (plen === 126) {
          if (buf.length < 4) break;
          plen = buf.readUInt16BE(2);
          pos = 4;
        } else if (plen === 127) {
          if (buf.length < 10) break;
          plen = Number(buf.readBigUInt64BE(2));
          pos = 10;
        }
        if (buf.length < pos + plen) break;
        const pay = buf.subarray(pos, pos + plen).toString('utf8');
        buf = buf.subarray(pos + plen);
        if ((buf.length >= 0) && waiters.length) waiters.shift()(pay);
        else messages.push(pay);
      }
    };
    sock.on('connect', () => {
      sock.write(
        `GET ${pathAndQuery} HTTP/1.1\r\nHost: ${u.host}\r\nAuthorization: Bearer ${token}\r\n` +
        `Upgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: ${key}\r\nSec-WebSocket-Version: 13\r\n\r\n`
      );
    });
    sock.on('data', (chunk) => {
      buf = Buffer.concat([buf, chunk]);
      if (!upgraded) {
        const idx = buf.indexOf('\r\n\r\n');
        if (idx < 0) return;
        const hdr = buf.subarray(0, idx).toString('utf8');
        buf = buf.subarray(idx + 4);
        if (!hdr.startsWith('HTTP/1.1 101 ')) {
          sock.destroy();
          reject(new Error(`WS failed: ${hdr}`));
          return;
        }
        upgraded = true;
        resolve({
          nextMessage: (ms = 6000) => {
            if (messages.length) return Promise.resolve(messages.shift());
            return new Promise((res, rej) => {
              const t = setTimeout(() => rej(new Error('WS timeout')), ms);
              waiters.push((m) => { clearTimeout(t); res(m); });
            });
          },
          destroy: () => sock.destroy(),
        });
      }
      dispatch();
    });
    sock.on('error', (e) => { if (!upgraded) reject(e); });
  });
}

test('Folio CLI: version, help, and headless folio-hero.html PNG render', () => {
  const ver = execFileSync(FOLIO_BIN, ['version'], { encoding: 'utf8' });
  assert.match(ver, /folio 1\.1\.0/);
  const outPng = path.join(os.tmpdir(), `folio-hero-e2e-${Date.now()}.png`);
  try {
    execFileSync(FOLIO_BIN, ['render', HERO_HTML, outPng, '--width=1200']);
    const png = fs.readFileSync(outPng);
    assert.deepEqual([...png.subarray(0, 8)], [137, 80, 78, 71, 13, 10, 26, 10]);
    assert.equal(png.readUInt32BE(16), 1200);
    assert.ok(png.readUInt32BE(20) > 600, `Expected height > 600, got ${png.readUInt32BE(20)}`);
    assert.ok(png.length > 5000, `Expected rich PNG > 5KB, got ${png.length}`);
  } finally {
    fs.rmSync(outPng, { force: true });
  }
});

test('Folio broker: hello, sandbox rejection, canvas pixelProbe, DOM mutation, parent watchdog', async () => {
  const unsand = createBrokerClient([], { FOLIO_UNSANDBOXED: '1' });
  try {
    const r = await unsand.req('hello');
    assert.equal(r.ok, false);
    assert.equal(r.error.code, 'sandbox_bypassed');
    assert.match(r.error.message, /FOLIO_UNSANDBOXED disables the required content-process sandbox/);
  } finally {
    await unsand.close();
  }

  const br = createBrokerClient(['--stream-events']);
  try {
    const h = await br.req('hello');
    assert.equal(h.ok, true);
    assert.equal(h.sandboxed, true);
    assert.equal(h.networkEnabled, false);
    assert.equal(h.engine.product, 'Folio.ContentHost/native');

    const load = await br.req('load', {
      urlLabel: 'about:blank',
      html: "<!doctype html><html><body><canvas id='s' width='80' height='80'></canvas><p id='m'>before</p><iframe srcdoc='<button>Inside</button>'></iframe><script>window.c=1;const ctx=document.querySelector('#s').getContext('2d');ctx.fillStyle='#e02030';ctx.fillRect(0,0,80,80)</script></body></html>",
    });
    assert.equal(load.ok, true);
    assert.equal(load.rendered, true);
    assert.ok(load.displayItems > 0);
    assert.ok(load.canvasCommands > 0);
    assert.ok(load.canvasFrame.pixelProbe.changedPixels > 0);

    const ev = await br.req('evaluate', {
      expression: "(()=>{window.c++;document.querySelector('#m').textContent='DOM mutated '+window.c;return window.c})()",
    });
    assert.equal(ev.value, '2');

    const snap = await br.req('snapshot');
    assert.match(snap.snapshot.text, /DOM mutated 2/);
    assert.ok(snap.snapshot.elements.some((e) => e.reference.startsWith('f1e-') && e.name === 'Inside'));

    const shot = await br.req('screenshot');
    const png = Buffer.from(shot.data, 'base64');
    assert.deepEqual([...png.subarray(0, 8)], [137, 80, 78, 71, 13, 10, 26, 10]);
  } finally {
    await br.close();
  }

  // Parent PID exit watchdog
  const parent = spawn(process.execPath, ['-e', 'setTimeout(() => {}, 5000)']);
  const child = spawn(FOLIO_BIN, ['--broker', `--arcana-parent-pid=${parent.pid}`], {
    stdio: ['pipe', 'pipe', 'ignore'],
  });
  await new Promise((r) => setTimeout(r, 80));
  const childExited = once(child, 'exit');
  parent.kill('SIGKILL');
  const [code] = await Promise.race([
    childExited,
    new Promise((_, rej) => setTimeout(() => rej(new Error('Folio broker did not exit when parent died')), 3000)),
  ]);
  assert.equal(code, 0);
});

test('Native Runelle Arcana + Native Runelle Folio E2E: full lifecycle, WS screencast, nav, cookies, interception', async () => {
  const site = await startTestSite();
  const api = await startArcanaWithRealFolio(['--allow-private-network', `--folio-allow-origin=${site.origin}`]);
  try {
    // 1. Live page load, cookies from Set-Cookie, snapshot, navigation, history
    const createdRes = await api.req('POST', '/v1/pages', { body: { url: site.origin + '/' } });
    assert.equal(createdRes.status, 201);
    const { pageId } = await createdRes.json();

    const ck = await (await api.req('GET', `/v1/pages/${pageId}/cookies`)).json();
    assert.ok(ck.cookies.some((c) => c.name === 'srv_cookie' && c.value === 'hello123'));

    const snap = await (await api.req('GET', `/v1/pages/${pageId}/snapshot`)).json();
    assert.equal(snap.title, 'Folio Live');
    assert.match(snap.text, /Folio Live Fixture/);

    // 1b. Storage export (GET) and restore (PUT) roundtrip
    assert.equal((await api.req('POST', `/v1/pages/${pageId}/evaluate`, {
      body: { expression: "(()=>{localStorage.setItem('alpha','beta');sessionStorage.setItem('gamma','delta');return 'ok';})()" },
    })).status, 200);
    const exportedRes = await api.req('GET', `/v1/pages/${pageId}/storage`);
    assert.equal(exportedRes.status, 200);
    const exported = await exportedRes.json();
    assert.equal(exported.origin, site.origin);
    assert.deepEqual(exported.localStorage, { alpha: 'beta' });
    assert.deepEqual(exported.sessionStorage, { gamma: 'delta' });
    assert.equal((await api.req('POST', `/v1/pages/${pageId}/evaluate`, {
      body: { expression: "(()=>{localStorage.clear();sessionStorage.clear();localStorage.setItem('alpha','stale');return 'ok';})()" },
    })).status, 200);
    assert.equal((await api.req('PUT', `/v1/pages/${pageId}/storage`, { body: exported })).status, 200);
    const restored = await (await api.req('GET', `/v1/pages/${pageId}/storage`)).json();
    assert.equal(restored.origin, site.origin);
    assert.deepEqual(restored.localStorage, { alpha: 'beta' });
    assert.deepEqual(restored.sessionStorage, { gamma: 'delta' });

    // 2. Interception + async fetch
    assert.equal((await api.req('POST', `/v1/pages/${pageId}/route`, {
      body: { rules: [{ urlPattern: '*/api', action: 'fulfill', status: 200, contentType: 'application/json', body: '{"message":"intercepted"}' }] },
    })).status, 200);
    await api.req('POST', `/v1/pages/${pageId}/evaluate`, {
      body: { expression: "(async () => { const r = await fetch('/api'); window.__fetched = (await r.json()).message; return window.__fetched; })()" },
    });
    const evFetch = await (await api.req('POST', `/v1/pages/${pageId}/evaluate`, {
      body: { expression: 'window.__fetched' },
    })).json();
    assert.equal(evFetch, 'intercepted');

    // 3. Navigate + back + forward
    assert.equal((await api.req('POST', `/v1/pages/${pageId}/navigate`, { body: { url: site.origin + '/two' } })).status, 200);
    assert.equal((await (await api.req('GET', `/v1/pages/${pageId}/snapshot`)).json()).title, 'Second page');
    assert.equal((await api.req('POST', `/v1/pages/${pageId}/back`, { body: {} })).status, 200);
    assert.equal((await (await api.req('GET', `/v1/pages/${pageId}/snapshot`)).json()).title, 'Folio Live');

    // 4. Disallowed origin refused cleanly
    const denied = await api.req('POST', '/v1/pages', { body: { url: 'https://denied.invalid/' } });
    assert.equal(denied.status, 409);
    assert.equal((await denied.json()).error.code, 'policy_refused');

    // 5. Autonomous timer-driven Page.screencastFrame over WebSocket
    const animRes = await api.req('POST', '/v1/pages', {
      body: { html: "<!doctype html><body><div id='c'>0</div><script>let n=0;setInterval(()=>{document.querySelector('#c').textContent=String(++n);document.body.style.background=n%2?'red':'blue';},200)</script></body>" },
    });
    const animId = (await animRes.json()).pageId;
    const ws = await connectWs(api.ready.endpoint, `/v1/events?pageId=${animId}&event=Page.screencastFrame`, api.ready.token);
    const frames = new Set();
    for (let i = 0; i < 3; i++) {
      const evt = JSON.parse(await ws.nextMessage(6000));
      assert.equal(evt.name, 'Page.screencastFrame');
      const png = Buffer.from(evt.data.data, 'base64');
      assert.deepEqual([...png.subarray(0, 8)], [137, 80, 78, 71, 13, 10, 26, 10]);
      frames.add(evt.data.data);
    }
    assert.ok(frames.size > 1, 'Expected distinct timer-driven screencast PNG frames');
    ws.destroy();

    assert.equal((await api.req('DELETE', `/v1/pages/${pageId}`)).status, 204);
    assert.equal((await api.req('DELETE', `/v1/pages/${animId}`)).status, 204);
  } finally {
    await api.stop();
    await site.close();
  }
});

const SHM_MAGIC = 0x52345348;
const SHM_HDR_BYTES = 64;

function createPosixShmRing(name, capBytes) {
  const shmPath = path.join('/dev/shm', name);
  const fd = fs.openSync(shmPath, 'w+', 0o600);
  fs.ftruncateSync(fd, SHM_HDR_BYTES + capBytes);
  const hdr = Buffer.alloc(SHM_HDR_BYTES);
  hdr.writeUInt32LE(SHM_MAGIC, 0);
  hdr.writeUInt32LE(capBytes, 4);
  fs.writeSync(fd, hdr, 0, SHM_HDR_BYTES, 0);
  return {
    name,
    shmPath,
    readFrame() {
      const h1 = Buffer.alloc(SHM_HDR_BYTES);
      fs.readSync(fd, h1, 0, SHM_HDR_BYTES, 0);
      const magic = h1.readUInt32LE(0);
      const cap = h1.readUInt32LE(4);
      const seq1 = h1.readUInt32LE(8);
      const width = h1.readUInt32LE(12);
      const height = h1.readUInt32LE(16);
      const fmt = h1.readUInt32LE(20);
      const stride = h1.readUInt32LE(24);
      const payloadLen = h1.readUInt32LE(28);
      const lock1 = h1.readUInt32LE(32);
      assert.equal(magic, SHM_MAGIC);
      assert.equal(lock1 & 1, 0, 'Expected committed (even) seqlock');
      const pixels = Buffer.alloc(payloadLen);
      if (payloadLen > 0) fs.readSync(fd, pixels, 0, payloadLen, SHM_HDR_BYTES);
      const h2 = Buffer.alloc(SHM_HDR_BYTES);
      fs.readSync(fd, h2, 0, SHM_HDR_BYTES, 0);
      assert.equal(h2.readUInt32LE(32), lock1, 'Concurrent write detected');
      assert.equal(h2.readUInt32LE(8), seq1, 'Sequence changed during read');
      return { magic, cap, seq: seq1, width, height, fmt, stride, payloadLen, pixels };
    },
    unlink() {
      try { fs.closeSync(fd); } catch {}
      fs.rmSync(shmPath, { force: true });
    },
  };
}

function decodeRgbaPng(png) {
  assert.deepEqual([...png.subarray(0, 8)], [137, 80, 78, 71, 13, 10, 26, 10]);
  let pos = 8;
  let w = 0, h = 0;
  const idats = [];
  while (pos + 8 <= png.length) {
    const len = png.readUInt32BE(pos);
    const type = png.subarray(pos + 4, pos + 8).toString('ascii');
    const data = png.subarray(pos + 8, pos + 8 + len);
    pos += 12 + len;
    if (type === 'IHDR') {
      w = data.readUInt32BE(0);
      h = data.readUInt32BE(4);
      assert.equal(data[8], 8);
      assert.equal(data[9], 6);
    } else if (type === 'IDAT') {
      idats.push(data);
    } else if (type === 'IEND') {
      break;
    }
  }
  const raw = zlib.inflateSync(Buffer.concat(idats));
  const stride = w * 4;
  const out = Buffer.alloc(h * stride);
  const paeth = (a, b, c) => {
    const p = a + b - c;
    const pa = Math.abs(p - a), pb = Math.abs(p - b), pc = Math.abs(p - c);
    return (pa <= pb && pa <= pc) ? a : (pb <= pc ? b : c);
  };
  for (let y = 0; y < h; y++) {
    const f = raw[y * (stride + 1)];
    const srcOff = y * (stride + 1) + 1;
    const dstOff = y * stride;
    for (let i = 0; i < stride; i++) {
      const x = raw[srcOff + i];
      const a = i >= 4 ? out[dstOff + i - 4] : 0;
      const b = y > 0 ? out[dstOff - stride + i] : 0;
      const c = (y > 0 && i >= 4) ? out[dstOff - stride + i - 4] : 0;
      let v = x;
      if (f === 1) v = (x + a) & 255;
      else if (f === 2) v = (x + b) & 255;
      else if (f === 3) v = (x + ((a + b) >> 1)) & 255;
      else if (f === 4) v = (x + paeth(a, b, c)) & 255;
      out[dstOff + i] = v;
    }
  }
  return { width: w, height: h, rgba: out };
}

function median(arr) {
  const s = [...arr].sort((a, b) => a - b);
  return s[Math.floor(s.length / 2)];
}

test('Folio <-> Arcana zero-copy shm_ring RGBA delivery, error safety & 7-trial paired latency', async (t) => {
  const tag = `${process.pid}-${Date.now()}`;
  const ring = createPosixShmRing(`folio-e2e-${tag}`, 1280 * 720 * 4);
  const tiny = createPosixShmRing(`folio-tiny-${tag}`, 64);
  const br = createBrokerClient();
  const api = await startArcanaWithRealFolio();
  try {
    const html = "<!doctype html><html><body style='margin:0;background:#142840'><div style='width:200px;height:120px;background:#e02030'>hi</div></body></html>";
    await br.req('hello');
    await br.req('load', { urlLabel: 'about:blank', html });

    // Error safety: empty, traversal, missing, undersized (no path leaks)
    const errEmpty = await br.req('screenshot', { shmName: '' });
    assert.equal(errEmpty.ok, false);
    assert.equal(errEmpty.error.code, 'invalid_request');
    const errTrav = await br.req('screenshot', { shmName: '../escape' });
    assert.equal(errTrav.ok, false);
    assert.equal(errTrav.error.code, 'shm_error');
    assert.equal(JSON.stringify(errTrav).includes('/dev/shm'), false);
    assert.equal(JSON.stringify(errTrav).includes('..'), false);
    const errMiss = await br.req('screenshot', { shmName: `folio-missing-${tag}` });
    assert.equal(errMiss.ok, false);
    assert.equal(errMiss.error.code, 'shm_error');
    const errTiny = await br.req('screenshot', { shmName: tiny.name });
    assert.equal(errTiny.ok, false);
    assert.equal(errTiny.error.code, 'shm_error');

    // Byte-exact RGBA delivery vs stdio PNG
    const shotPng = await br.req('screenshot');
    assert.equal(shotPng.ok, true);
    const decoded = decodeRgbaPng(Buffer.from(shotPng.data, 'base64'));

    const shotShm = await br.req('screenshot', { shmName: ring.name });
    assert.equal(shotShm.ok, true);
    assert.equal(shotShm.format, 'rgba');
    assert.equal(shotShm.shmSeq, 1);
    assert.equal(shotShm.width, decoded.width);
    assert.equal(shotShm.height, decoded.height);
    assert.equal(shotShm.bytes, decoded.rgba.length);
    const f1 = ring.readFrame();
    assert.equal(f1.seq, 1);
    assert.equal(f1.fmt, 1);
    assert.equal(f1.width, decoded.width);
    assert.equal(f1.height, decoded.height);
    assert.equal(f1.stride, decoded.width * 4);
    assert.equal(f1.payloadLen, decoded.rgba.length);
    assert.equal(Buffer.compare(f1.pixels, decoded.rgba), 0, 'SHM RGBA must match PNG-decoded RGBA byte-for-byte');

    // Arcana HTTP GET /v1/pages/{id}/screenshot?shmName=... -> Folio -> /dev/shm
    const created = await (await api.req('POST', '/v1/pages', { body: { html } })).json();
    const arcShotRes = await api.req('GET', `/v1/pages/${created.pageId}/screenshot?shmName=${encodeURIComponent(ring.name)}&format=rgba`);
    assert.equal(arcShotRes.status, 200);
    const arcMeta = await arcShotRes.json();
    assert.equal(arcMeta.ok, true);
    assert.equal(arcMeta.format, 'rgba');
    assert.equal(arcMeta.shmSeq, 2);
    assert.equal(arcMeta.bytes, decoded.rgba.length);
    const f2 = ring.readFrame();
    assert.equal(f2.seq, 2);
    assert.equal(Buffer.compare(f2.pixels, decoded.rgba), 0);
    const arcBadFmt = await api.req('GET', `/v1/pages/${created.pageId}/screenshot?shmName=${encodeURIComponent(ring.name)}&format=bmp`);
    assert.equal(arcBadFmt.status, 400);
    await api.req('DELETE', `/v1/pages/${created.pageId}`);

    // 7-trial paired latency comparison on folio-hero.html (1280x720)
    await br.req('load', { urlLabel: 'about:blank', html: fs.readFileSync(HERO_HTML, 'utf8') });
    await br.req('screenshot');
    await br.req('screenshot', { shmName: ring.name });
    const pngMs = [];
    const pngDecMs = [];
    const shmMs = [];
    for (let i = 0; i < 7; i++) {
      const t0 = performance.now();
      const rp = await br.req('screenshot');
      const pngBytes = Buffer.from(rp.data, 'base64');
      pngMs.push(performance.now() - t0);
      decodeRgbaPng(pngBytes);
      pngDecMs.push(performance.now() - t0);

      const t1 = performance.now();
      const rs = await br.req('screenshot', { shmName: ring.name });
      const fr = ring.readFrame();
      shmMs.push(performance.now() - t1);
      assert.equal(fr.seq, rs.shmSeq);
      assert.equal(fr.payloadLen, 1280 * 720 * 4);
    }
    const medPng = Number(median(pngMs).toFixed(2));
    const medPngDec = Number(median(pngDecMs).toFixed(2));
    const medShm = Number(median(shmMs).toFixed(2));
    t.diagnostic(JSON.stringify({
      paired_trials: 7,
      viewport: '1280x720',
      stdio_b64_png_median_ms: medPng,
      stdio_b64_png_plus_decode_median_ms: medPngDec,
      shm_ring_rgba_median_ms: medShm,
      speedup_vs_b64_png: Number((medPng / medShm).toFixed(2)),
      speedup_vs_decoded_rgba: Number((medPngDec / medShm).toFixed(2)),
    }));
  } finally {
    await br.close();
    await api.stop();
    ring.unlink();
    tiny.unlink();
  }
});

function crc32(buf) {
  let c = 0xffffffff;
  for (let i = 0; i < buf.length; i++) {
    c ^= buf[i];
    for (let k = 0; k < 8; k++) c = (c >>> 1) ^ (c & 1 ? 0xedb88320 : 0);
  }
  return (c ^ 0xffffffff) >>> 0;
}

function pngChunk(type, data) {
  const t = Buffer.from(type, 'ascii');
  const len = Buffer.alloc(4);
  len.writeUInt32BE(data.length, 0);
  const crc = Buffer.alloc(4);
  crc.writeUInt32BE(crc32(Buffer.concat([t, data])), 0);
  return Buffer.concat([len, t, data, crc]);
}

function makeSolidPng(w, h, r, g, b, a = 255) {
  const sig = Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]);
  const ihdr = Buffer.alloc(13);
  ihdr.writeUInt32BE(w, 0);
  ihdr.writeUInt32BE(h, 4);
  ihdr[8] = 8;
  ihdr[9] = 6;
  const raw = Buffer.alloc(h * (1 + w * 4));
  for (let y = 0; y < h; y++) {
    const off = y * (1 + w * 4);
    raw[off] = 0;
    for (let x = 0; x < w; x++) {
      raw[off + 1 + x * 4] = r;
      raw[off + 1 + x * 4 + 1] = g;
      raw[off + 1 + x * 4 + 2] = b;
      raw[off + 1 + x * 4 + 3] = a;
    }
  }
  return Buffer.concat([sig, pngChunk('IHDR', ihdr), pngChunk('IDAT', zlib.deflateSync(raw)), pngChunk('IEND', Buffer.alloc(0))]);
}

function makeSolidGif2x2(r, g, b) {
  const codes = [4, 0, 4, 0, 4, 0, 4, 0, 5];
  let bits = 0;
  let bpos = 0;
  for (const c of codes) {
    bits |= (c << bpos);
    bpos += 3;
  }
  const nbytes = Math.ceil(bpos / 8);
  const lzw = Buffer.alloc(nbytes);
  for (let i = 0; i < nbytes; i++) lzw[i] = (bits >>> (i * 8)) & 255;
  return Buffer.concat([
    Buffer.from('GIF89a', 'ascii'),
    Buffer.from([2, 0, 2, 0, 0x80, 0, 0]),
    Buffer.from([r, g, b, 0, 0, 0]),
    Buffer.from([0x2c, 0, 0, 0, 0, 2, 0, 2, 0, 0]),
    Buffer.from([2, lzw.length]),
    lzw,
    Buffer.from([0x00, 0x3b]),
  ]);
}

function makeSolidBmp2x2(r, g, b) {
  const rowStride = 8; // 2*3 = 6 padded to 4
  const pixSize = rowStride * 2;
  const buf = Buffer.alloc(54 + pixSize);
  buf.write('BM', 0, 'ascii');
  buf.writeUInt32LE(54 + pixSize, 2);
  buf.writeUInt32LE(54, 10);
  buf.writeUInt32LE(40, 14);
  buf.writeInt32LE(2, 18);
  buf.writeInt32LE(2, 22);
  buf.writeUInt16LE(1, 26);
  buf.writeUInt16LE(24, 28);
  buf.writeUInt32LE(pixSize, 34);
  for (let y = 0; y < 2; y++) {
    for (let x = 0; x < 2; x++) {
      const o = 54 + y * rowStride + x * 3;
      buf[o] = b;
      buf[o + 1] = g;
      buf[o + 2] = r;
    }
  }
  return buf;
}

test('Folio subresource loader: external CSS, JS, PNG/GIF/BMP + fail-closed denied origin + render CLI flags', async () => {
  const pngBuf = makeSolidPng(2, 2, 0x22, 0x66, 0xcc);
  const gifBuf = makeSolidGif2x2(0xdd, 0x88, 0x11);
  const bmpBuf = makeSolidBmp2x2(0x33, 0xcc, 0x99);
  const deniedHits = [];
  const deniedSrv = http.createServer((req, res) => {
    deniedHits.push(req.url);
    if (req.url === '/evil.css') {
      res.writeHead(200, { 'Content-Type': 'text/css' });
      res.end('#extbox{background:#ff0000 !important}');
      return;
    }
    if (req.url === '/evil.js') {
      res.writeHead(200, { 'Content-Type': 'application/javascript' });
      res.end('window.__deniedJsRan = true;');
      return;
    }
    res.writeHead(200, { 'Content-Type': 'image/png' });
    res.end(makeSolidPng(2, 2, 255, 0, 0));
  });
  deniedSrv.listen(0, '127.0.0.1');
  await once(deniedSrv, 'listening');
  const deniedOrigin = `http://127.0.0.1:${deniedSrv.address().port}`;

  const allowedHits = [];
  const allowedSrv = http.createServer((req, res) => {
    allowedHits.push(req.url);
    if (req.url === '/style.css') {
      res.writeHead(200, { 'Content-Type': 'text/css' });
      res.end('#extbox{width:100px;height:20px;background:#11aa55;} img{display:block;}');
      return;
    }
    if (req.url === '/app.js') {
      res.writeHead(200, { 'Content-Type': 'application/javascript' });
      res.end('window.__extJs = "loaded-ok"; document.querySelector("#msg").textContent = "from-ext-js";');
      return;
    }
    if (req.url === '/dot.png') {
      res.writeHead(200, { 'Content-Type': 'image/png' });
      res.end(pngBuf);
      return;
    }
    if (req.url === '/dot.gif') {
      res.writeHead(200, { 'Content-Type': 'image/gif' });
      res.end(gifBuf);
      return;
    }
    if (req.url === '/dot.bmp') {
      res.writeHead(200, { 'Content-Type': 'image/bmp' });
      res.end(bmpBuf);
      return;
    }
    res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' });
    res.end(
      '<!doctype html><html><head>' +
      '<link rel="stylesheet" href="/style.css">' +
      `<link rel="stylesheet" href="${deniedOrigin}/evil.css">` +
      '</head><body style="margin:0;background:#ffffff">' +
      '<div id="extbox"></div>' +
      '<img id="ip" src="/dot.png" width="40" height="20">' +
      '<img id="ig" src="/dot.gif" width="40" height="20">' +
      '<img id="ib" src="/dot.bmp" width="40" height="20">' +
      `<img id="ie" src="${deniedOrigin}/evil.png" width="40" height="20">` +
      '<p id="msg">initial</p>' +
      '<script src="/app.js"></script>' +
      `<script src="${deniedOrigin}/evil.js"></script>` +
      '</body></html>'
    );
  });
  allowedSrv.listen(0, '127.0.0.1');
  await once(allowedSrv, 'listening');
  const allowedOrigin = `http://127.0.0.1:${allowedSrv.address().port}`;

  const br = createBrokerClient(['--stream-events', '--allow-private-network', `--allow-origin=${allowedOrigin}`]);
  const tmpHtml = path.join(os.tmpdir(), `folio-subres-${Date.now()}.html`);
  const tmpPng = path.join(os.tmpdir(), `folio-subres-${Date.now()}.png`);
  try {
    await br.req('hello');
    await br.req('load', { urlLabel: 'about:blank', html: '<!doctype html><body></body>' });
    const nav = await br.req('cdp', { method: 'Page.navigate', params: { url: `${allowedOrigin}/` } });
    assert.equal(nav.ok, true);

    const extVal = await br.req('evaluate', { expression: 'window.__extJs || "missing"' });
    assert.equal(extVal.value, 'loaded-ok');
    const deniedVal = await br.req('evaluate', { expression: 'window.__deniedJsRan ? "ran" : "blocked"' });
    assert.equal(deniedVal.value, 'blocked');
    const snap = await br.req('snapshot');
    assert.match(snap.snapshot.text, /from-ext-js/);

    assert.equal(deniedHits.length, 0, `Denied origin must not receive requests, got ${JSON.stringify(deniedHits)}`);
    assert.ok(allowedHits.includes('/style.css'));
    assert.ok(allowedHits.includes('/app.js'));
    assert.ok(allowedHits.includes('/dot.png'));
    assert.ok(allowedHits.includes('/dot.gif'));
    assert.ok(allowedHits.includes('/dot.bmp'));

    const shot = await br.req('screenshot');
    assert.equal(shot.ok, true);
    const img = decodeRgbaPng(Buffer.from(shot.data, 'base64'));
    const px = (x, y) => {
      const o = (y * img.width + x) * 4;
      return [img.rgba[o], img.rgba[o + 1], img.rgba[o + 2]];
    };
    assert.deepEqual(px(20, 10), [0x11, 0xaa, 0x55], 'external CSS background painted');
    assert.deepEqual(px(20, 30), [0x22, 0x66, 0xcc], 'external PNG painted');
    assert.deepEqual(px(20, 50), [0xdd, 0x88, 0x11], 'external GIF painted');
    assert.deepEqual(px(20, 70), [0x33, 0xcc, 0x99], 'external BMP painted');

    // Verify folio render CLI accepts --allow-private-network and --allow-origin
    const deniedHitsBeforeCli = deniedHits.length;
    fs.writeFileSync(
      tmpHtml,
      `<!doctype html><body style="margin:0;background:#ffffff">` +
      `<link rel="stylesheet" href="${allowedOrigin}/style.css">` +
      `<link rel="stylesheet" href="${deniedOrigin}/evil.css">` +
      `<div id="extbox"></div>` +
      `<img src="${allowedOrigin}/dot.png" width="40" height="20">` +
      `</body>`
    );
    await execFileAsync(FOLIO_BIN, [
      'render', tmpHtml, tmpPng, '--width=120', '--height=80',
      '--allow-private-network', `--allow-origin=${allowedOrigin}`,
    ]);
    assert.equal(deniedHits.length, deniedHitsBeforeCli, 'CLI render must refuse unlisted origin');
    const cliImg = decodeRgbaPng(fs.readFileSync(tmpPng));
    const cpx = (x, y) => {
      const o = (y * cliImg.width + x) * 4;
      return [cliImg.rgba[o], cliImg.rgba[o + 1], cliImg.rgba[o + 2]];
    };
    assert.deepEqual(cpx(20, 10), [0x11, 0xaa, 0x55], 'CLI render applied allowed external CSS');
    assert.deepEqual(cpx(20, 30), [0x22, 0x66, 0xcc], 'CLI render painted allowed external PNG');
  } finally {
    await br.close();
    allowedSrv.closeAllConnections?.();
    deniedSrv.closeAllConnections?.();
    await new Promise((r) => allowedSrv.close(r));
    await new Promise((r) => deniedSrv.close(r));
    fs.rmSync(tmpHtml, { force: true });
    fs.rmSync(tmpPng, { force: true });
  }
});

test('Folio view --headless-ppm writes valid P6 PPM with exact RGB channel order', () => {
  const tmpHtml = path.join(os.tmpdir(), `folio-view-${Date.now()}.html`);
  const tmpPpm = path.join(os.tmpdir(), `folio-view-${Date.now()}.ppm`);
  try {
    fs.writeFileSync(
      tmpHtml,
      '<!doctype html><body style="margin:0;background:#102030">' +
      '<div style="width:120px;height:60px;background:#e04020"></div>' +
      '</body>'
    );
    execFileSync(FOLIO_BIN, ['view', tmpHtml, '--width=200', '--height=100', '--headless-ppm', tmpPpm]);
    const raw = fs.readFileSync(tmpPpm);
    const hdrText = raw.subarray(0, 32).toString('ascii');
    const m = /^P6\n(\d+) (\d+)\n255\n/.exec(hdrText);
    assert.ok(m, `Expected valid P6 header, got ${JSON.stringify(hdrText)}`);
    assert.equal(Number(m[1]), 200);
    assert.equal(Number(m[2]), 100);
    const hdrLen = m[0].length;
    assert.equal(raw.length, hdrLen + 200 * 100 * 3);
    const px = (x, y) => {
      const o = hdrLen + (y * 200 + x) * 3;
      return [raw[o], raw[o + 1], raw[o + 2]];
    };
    assert.deepEqual(px(20, 20), [0xe0, 0x40, 0x20]);
    assert.deepEqual(px(160, 80), [0x10, 0x20, 0x30]);
  } finally {
    fs.rmSync(tmpHtml, { force: true });
    fs.rmSync(tmpPpm, { force: true });
  }
});

test('Folio broker JS engine: exact IEEE-754 f64 arithmetic, Math, toFixed, JSON, specials, comparisons', async () => {
  const br = createBrokerClient();
  try {
    await br.req('hello');
    await br.req('load', { urlLabel: 'about:blank', html: '<!doctype html><body><div id="out"></div></body>' });
    const ev = await br.req('evaluate', {
      expression:
        'JSON.stringify({' +
        'pi2: Math.PI * 2,' +
        'sum: 0.1 + 0.2,' +
        'exact: 1.5 + 2.25,' +
        'sqrt2: Math.sqrt(2),' +
        'fixedPi: Math.PI.toFixed(2),' +
        'fixedSum: (0.1 + 0.2).toFixed(2),' +
        'fixedNegZero: (-0).toFixed(2),' +
        'fixedNaN: NaN.toFixed(2),' +
        'sin1: Math.sin(1).toFixed(12),' +
        'cos1: Math.cos(1).toFixed(12),' +
        'pow2h: Math.pow(2, 0.5) === Math.SQRT2,' +
        'floorN: Math.floor(-3.1),' +
        'ceilN: Math.ceil(-3.1),' +
        'roundN: Math.round(-1.5),' +
        'absN: Math.abs(-2.75),' +
        'ovAdd: 2147483647 + 1,' +
        'ovMul: 100000 * 100000,' +
        'specials: [NaN, Infinity, -Infinity, -0],' +
        'nanEq: NaN === NaN,' +
        'nanNeq: NaN !== NaN,' +
        'nanLt: NaN < 0,' +
        'nanLe: NaN <= 0,' +
        'nanGt: NaN > 0,' +
        'nanGe: NaN >= 0,' +
        'negZeroEq: -0 === 0,' +
        'negZeroDiv: 1 / -0 === -Infinity,' +
        'negZeroObjIs: Object.is(-0, 0),' +
        'nanObjIs: Object.is(NaN, NaN),' +
        'cmpGt: 0.1 + 0.2 > 0.3,' +
        'cmpEq: 0.1 + 0.2 === 0.3,' +
        'strSpecials: String(-0) + "," + String(NaN) + "," + String(Infinity) + "," + String(-Infinity)' +
        '})',
    });
    assert.equal(ev.ok, true);
    const got = JSON.parse(ev.value);
    assert.equal(got.pi2, Math.PI * 2);
    assert.equal(got.sum, 0.1 + 0.2);
    assert.equal(got.exact, 3.75);
    assert.equal(got.sqrt2, Math.SQRT2);
    assert.equal(got.fixedPi, '3.14');
    assert.equal(got.fixedSum, '0.30');
    assert.equal(got.fixedNegZero, '0.00');
    assert.equal(got.fixedNaN, 'NaN');
    assert.equal(got.sin1, Math.sin(1).toFixed(12));
    assert.equal(got.cos1, Math.cos(1).toFixed(12));
    assert.equal(got.pow2h, true);
    assert.equal(got.floorN, -4);
    assert.equal(got.ceilN, -3);
    assert.equal(got.roundN, -1);
    assert.equal(got.absN, 2.75);
    assert.equal(got.ovAdd, 2147483648);
    assert.equal(got.ovMul, 10000000000);
    assert.deepEqual(got.specials, [null, null, null, 0]);
    assert.equal(got.nanEq, false);
    assert.equal(got.nanNeq, true);
    assert.equal(got.nanLt, false);
    assert.equal(got.nanLe, false);
    assert.equal(got.nanGt, false);
    assert.equal(got.nanGe, false);
    assert.equal(got.negZeroEq, true);
    assert.equal(got.negZeroDiv, true);
    assert.equal(got.negZeroObjIs, false);
    assert.equal(got.nanObjIs, true);
    assert.equal(got.cmpGt, true);
    assert.equal(got.cmpEq, false);
    assert.equal(got.strSpecials, '0,NaN,Infinity,-Infinity');
  } finally {
    await br.close();
  }
});

