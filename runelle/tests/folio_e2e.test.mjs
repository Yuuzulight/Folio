import test from 'node:test';
import assert from 'node:assert/strict';
import { spawn, execFileSync } from 'node:child_process';
import { once } from 'node:events';
import crypto from 'node:crypto';
import fs from 'node:fs';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';
import readline from 'node:readline';
import net from 'node:net';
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
