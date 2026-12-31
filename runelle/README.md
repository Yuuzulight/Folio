# Folio — Runelle 1.1.0 Native Rewrite (Draft)

Standalone native **Runelle `1.1.0`** implementation of Folio's HTML/CSS/layout/JS/canvas/broker engine under `runelle/`, staged on branch `draft/runelle-1.1-rewrite`. The existing .NET 10 codebase and `main` branch remain untouched.

## Architecture

Compiled into a single self-contained native executable (`target/folio`, **446,280 bytes**, zero .NET runtime dependency) combining 11 Runelle modules (11,954 lines), 13 Runelle `stdlib/stage4` modules, and a portable C11 POSIX/Win32 host bridge (2,508 lines):

| File | Lines | Responsibility |
| --- | ---: | --- |
| `src/util.runelle` | 1,127 | String/buffer helpers, base64, wildcard matching, URL parsing & resolution, C11 FB/TTF/SVG externs |
| `src/json_raw.runelle` | 770 | Zero-dependency JSON parser, writer, and escaping helpers |
| `src/dom.runelle` | 1,447 | Mutable HTML5 DOM, entity decoding, label resolution, CSS selector engine, FB/grid cleanup |
| `src/css.runelle` | 999 | Stylesheet & inline style parser, color parsing, cascade, computed styles, CSS Grid (`repeat()`, `fr`, `minmax()`, `gap`, `grid-column: span`) |
| `src/layout.runelle` | 933 | Block/inline/flex/grid/table layout pass, TrueType text metrics, `<svg>` sizing & aspect ratio |
| `src/diagrams.runelle` | 789 | Native Chart.js bar/line charts, Mermaid LR flowchart renderer (vector edges/arrowheads), SVG path & shape rasterizer |
| `src/paint.runelle` | 502 | Display-list painting to C11-backed RGBA Canvas2D buffers, TrueType text w/ bitmap fallback, SVG dispatch |
| `src/net_policy.runelle` | 940 | Origin allow-list policy, cookies, storage isolation, request interception |
| `src/js_vm.runelle` | 2,956 | Lexer, parser & tree-walk JS evaluator (`Array.from`, `isArray`, `filter`, `map`, `Object.keys`, `String.includes`, `?.`, closures, `fetch`, `localStorage`/`sessionStorage` incl. `length`/`key(i)`, Canvas2D, `mermaid`, step/depth limits) |
| `src/broker.runelle` | 1,289 | Arcana JSON-lines broker protocol, snapshots, DOM/input actions, `wait-network-idle`, screencast frames, `cdp` command (`Page.getLayoutMetrics`, `Runtime.evaluate`, `DOM.getDocument`, `Page.captureScreenshot`, `Page.navigate`), parent watchdog |
| `src/main.runelle` | 202 | Standalone CLI (`--broker`, `render [--profile]`, `version`, `help`) |
| `runtime/folio_host_bridge.c` | 2,508 | Portable C11 POSIX/Win32 bridge (`prctl` sandbox, `/proc` zombie-aware parent PID check, non-blocking stdio, atomic I/O, 4-slot RGBA framebuffer pool + AA round-rect fill, L2-resident streaming Filter 2/1 PNG encoder w/ O(1) Adler-32 + RLE/hash LZ77, zero-dependency TrueType loader & 4×-AA glyph cache, 4×-AA SVG path/stroke rasterizer) |
| `runelle.pkg` | — | Package manifest (`name = folio`, `version = 1.1.0`, `edition = 2026`, `min_runelle = 1.1.0`) |

## Build, Test & Cross-Check

```bash
bash runelle/build.sh --check        # runelle check (12 files) + runelle-pkg resolve
bash runelle/build.sh                # build target/folio (portable C11 -Wall -Wextra -Werror)
bash runelle/build.sh --test         # build & run target/folio_unit_test
bash runelle/build.sh --cross-check  # codegen check for linux-x64, win64, linux-arm64, darwin-arm64
node --test --test-timeout=20000 runelle/tests/folio_e2e.test.mjs
node runelle/tests/bench.mjs         # 7-trial benchmark vs .NET 10 budgets
```

## CLI Usage

```bash
# Version & help
./runelle/target/folio version
./runelle/target/folio --help

# Headless HTML -> PNG render (add --profile for per-phase timings on stderr)
./runelle/target/folio render docs/assets/folio-hero.html out.png --width=1200 [--height=0] [--no-scripts] [--profile]

# Arcana broker mode (JSON-lines over stdio)
./runelle/target/folio --broker --arcana-parent-pid=PID [--stream-events] [--allow-private-network] [--allow-origin=URL]...
```

## Verification Matrix

| Suite | Result | Notes |
| --- | --- | --- |
| `build.sh --check` | **12/12 OK** | `runelle check` on all `src/` + `tests/unit_test.runelle`, plus `runelle-pkg resolve` |
| `build.sh` | **PASS** | `target/folio` **446,280 B** ELF, `folio_unit_test` **454,472 B**, zero C warnings under `-std=c11 -O2 -Wall -Wextra -Werror` |
| `build.sh --test` | **PASS** | Base64/URL/wildcard, DOM/entities/selectors/labels, CSS/layout/Canvas2D/Mermaid, `folio_png_encode_rgba` -> pure-Runelle `png_decode` roundtrip, TrueType glyph rasterization, SVG `<rect>`/`<circle>`/`<path>` rasterization, CSS Grid geometry, broker `cdp` `Page.getLayoutMetrics`, JS VM tests (incl. `localStorage`/`sessionStorage` `length`/`key(i)`/`Object.keys` and export script parity), origin policy, and zero-leak stress loop |
| `build.sh --cross-check` | **4/4 PASS** | `linux-x64` (548K), `win64` COFF (890K), `linux-arm64` ELF (920K), `darwin-arm64` Mach-O (811K) |
| `folio_e2e.test.mjs` | **3/3 PASS** | CLI version/help/hero render, broker hello/sandbox/canvas/DOM/watchdog, and full Runelle Arcana + Runelle Folio E2E (incl. `GET`/`PUT` `/v1/pages/{id}/storage` roundtrip) |
| C# `FolioApiBackendTests` | **10/10 PASS** | Run against `runelle/target/folio` + Runelle `arcana` (6 skipped) |
| C# `ApiServerTests` (live) | **4/4 PASS** | `V1RequiresTokenOriginAndServesPageActions`, `V1ServesFullLifecycleTabsAndHistory`, `V1ServesFullActionsSnapshotAndEvaluation`, `V1ServesStorageCookiesScreenshotAndDiagnostics` against live Runelle `arcana api --backend=folio` + Runelle `folio` (1 skipped) |

## Benchmark (7 Trials vs Folio .NET 10 Budgets)

Measured via `node runelle/tests/bench.mjs`:

| Metric | Runelle 1.1.0 Native | Folio .NET 10 Budget | Comparison |
| --- | ---: | ---: | --- |
| Binary size | **446,280 B** | .NET 10 runtime + app | Standalone ELF, zero runtime |
| Cold `version` | **3.02 ms** | — | — |
| Broker cold `hello` | **3.25 ms** | 178 ms | **54.8× faster** |
| Headless `folio-hero.html` render (119,898 B PNG) | **28.00 ms** | 37 ms | **Beats budget (1.32× faster)** |
| Broker `load` (`folio-hero.html`) | **19.11 ms** | — | — |
| Broker `snapshot` | **0.73 ms** | — | — |
| Broker `screenshot` | **9.30 ms** | — | — |
| Peak RSS | **7.86 MiB** | 61 MiB | **7.8× smaller** |

In-process `--profile` breakdown on `folio-hero.html` (`1200×1104`, 3 consecutive runs):
`read=0ms dom=0-1ms js=4-5ms lay=3-4ms paint=8-12ms png=7ms write=1ms total=25-28ms bytes=119898`.

## Known Caveats & Next Steps

- `js_vm.runelle` does not yet support `for..of` array destructuring or `Object.entries` / `Object.fromEntries`.
- TrueType fonts auto-discover system sans/bold/mono `.ttf` files (Linux DejaVu, macOS/Win32 standard paths, or `FOLIO_FONT_SANS` / `FOLIO_FONT_MONO` overrides), falling back to the built-in bitmap font when none are found.
