# Folio CDP bridge and serial comparison

See [medians](results.md), [24 raw trials](results.json) and [six verified replay PNGs](captures/). The measured host used the code in c110562e on base 8568f766. The machine ran Windows 11 build 26300, .NET SDK 10.0.403, runtime 10.0.14 and Python 3.14.5. Playwright 1.63.0 used Chromium 153.0.8010.12 (revision 1243). Puppeteer Core 24.31.0 on Node 22.23.4 was tested separately.

## Reproduce on Windows

Use a fresh output directory on a machine that permits Folio AppContainer launches and the loopback HTTP listener. Run serially from the repository root.

```powershell
$env:DOTNET_PROCESSOR_COUNT = '2'
$env:FOLIO_GPU_WORKER = '0'
dotnet build tests/Folio.Scripting.Tests -c Release -m:1
dotnet tests/Folio.Scripting.Tests/bin/Release/net10.0/Folio.Scripting.Tests.dll -class Folio.Scripting.Tests.CdpBridgeTests -parallelMode none
$out = Join-Path $env:TEMP ("folio-cdp-" + [guid]::NewGuid())
dotnet publish tools/Folio.ContentHost -c Release -r win-x64 --self-contained true -m:1 -o $out
$exe = Join-Path $out Folio.ContentHost.exe
python -m pip install playwright==1.63.0 psutil==7.2.2 Pillow==12.2.0
python -m playwright install chromium
python tools/Folio.CdpBench/bench.py $exe --smoke
python tools/Folio.CdpBench/bench.py $exe --runs 4
python tools/Folio.CdpBench/bench.py $exe --replay
$pp = Join-Path $env:TEMP folio-cdp-pp
npm.cmd install --prefix $pp --ignore-scripts --no-audit --no-fund puppeteer-core@24.31.0
$env:NODE_PATH = Join-Path $pp node_modules
node tools/Folio.CdpBench/puppeteer.cjs $exe
```

The comparison replaces results.json and results.md. Replay writes PNGs and checks their SHA-256 against every recorded repetition in each cell. Fonts and browser builds may change pixels. The Playwright smoke requires both a cookie and a custom header at the local server, reads a heading, captures a PNG, clicks an input with the mouse, types abc with the keyboard and checks the value. Puppeteer connects, navigates, evaluates a heading, checks the PNG dimensions and closes the page and browser.

## Connect an existing client

```powershell
& $exe --remote-debugging-port=0 --allow-private-network
```

Copy the browser WebSocket URL printed to stderr into Playwright's chromium.connectOverCDP or Puppeteer's browserWSEndpoint. Port 0 chooses an ephemeral port. Discovery is available at /json/version and /json/list (also /json). Use PUT /json/new and /json/close/<id> to manage pages. Attach over the browser socket with flat sessions. Browser.close terminates the server. Disconnecting Playwright can leave the host running.

Network access defaults to denied. The private-network flag enables the broker's loopback HTTP policy. Repeat --allow-origin=https://example.test for permitted HTTPS origins or path prefixes. This is a local debugging interface for trusted clients. Any local process able to reach it may control the browser. Origin-bearing requests are rejected. Keep the listener private and limit navigation permissions.

## Measurement

* Each cell has four fresh process trees. Fixture order stays fixed and first engine alternates by fixture and repetition. Both sides start with zero pages. Python, Playwright's driver and a shared in-process loopback HTTP server run outside the measured trees. Pilot runs warmed OS caches. There was no disk cache flush or machine isolation.
* Chromium uses a fresh profile with --headless=new --disable-gpu --disable-webgl --disable-webgpu --no-startup-window and background networking and first-run UI disabled. Folio uses the self-contained Release win-x64 distribution, in-memory storage, a sandboxed child, CPU rendering and loopback HTTP. The executable directory's recursive logical byte count includes bundled runtime, libraries, symbols and resources. It excludes profiles, drivers and other browser downloads. MiB means 1,048,576 bytes.
* Cold time runs from immediately before process creation through WebSocket discovery, CDP connection and creation of an explicit 1280x720 page. Navigation plus evaluation spans goto with default load wait through delivery of the evaluated value. PNG time covers the Playwright screenshot call through receipt of bytes. Timings include client overhead and exclude validation, closing and teardown.
* A psutil thread enumerates the root and descendants, sums their current working sets per sweep and records the highest sum. It waits 20 ms between sweeps and takes a final reading at capture completion. CPU is the sum of last observed cumulative user and kernel times per PID. Shared pages can count multiple times. Sequential sweeps may miss transient peaks, short-lived children or their final CPU ticks. Sampling adds overhead. Raw sample counts and unrounded values are in JSON.
* Both engines received identical HTML per fixture. The article check reads Field notes and counts 16 paragraphs. The inline loop sums 1 through 2000 and writes 2001000 to the DOM. The dashboard check counts 20 cards, reads Metric 19 and checks for over 10,000 card-background pixels. All captures decoded as nonuniform 1280x720 PNGs. Hashes were stable within each cell. The dashboard renders show the same four columns and five rows with different typography and vertical spacing.

## Interpretation and limits

Folio's distribution, sampled tree RSS and observed tree CPU were smaller across these three small fixtures. Chromium finished all three timed phases faster by median in each fixture. These local results do not establish general browser parity or performance on production sites.

The bridge supports one controlling socket, serial commands and one main frame per page. Runtime support targets synchronous expressions, by-value results and basic handles. Utility worlds share the document and JavaScript environment. Playwright's utility script is adapted because Folio lacks global eval. A minimal helper replaces the full injected selector library and viewport polling evaluates once. Playwright's screenshot preparation can encounter an unsupported createTreeWalker call which the client tolerates. The pixels come from BrokerPngEncoder. Only full viewport PNG is supported.

Use coordinate clicks and keyboard input. Dragging, complete event sequencing, locator automation, arbitrary injected scripts, async promise semantics, network response events and full browser emulation are outside this tested subset. Navigation may return no response object. Some startup commands are acknowledged without side effects. Extra request headers are limited to X-* and Accept-Language on same-origin main-document requests. Cookie handling follows the broker jar.
