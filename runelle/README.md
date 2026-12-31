# Folio — Runelle 1.1.0 Native Rewrite (Draft)

Standalone native **Runelle `1.1.0`** implementation of Folio's HTML/CSS/layout/JS/canvas/broker engine under `runelle/`, staged on branch `draft/runelle-1.1-rewrite`. The existing .NET 10 codebase and `main` branch remain untouched.

## Architecture

Compiled into a single self-contained native executable (`target/folio`, **386,888 bytes**, zero .NET runtime dependency) combining 11 Runelle modules (10,800 lines), 13 Runelle `stdlib/stage4` modules (16,541 combined lines / 496,130 bytes with entry), and a portable C11 POSIX/Win32 host bridge:

| File | Lines | Responsibility |
| --- | ---: | --- |
| `src/util.runelle` | 1,113 | String/buffer helpers, base64, wildcard matching, URL parsing & resolution |
| `src/json_raw.runelle` | 770 | Zero-dependency JSON parser, writer, and escaping helpers |
| `src/dom.runelle` | 1,443 | Mutable HTML5 DOM, entity decoding, label resolution, CSS selector engine |
| `src/css.runelle` | 815 | Stylesheet & inline style parser, color parsing, cascade & computed styles |
| `src/layout.runelle` | 672 | Block/inline/flex/table layout pass & box geometry |
| `src/diagrams.runelle` | 506 | Native Chart.js bar/line charts, Mermaid LR flowchart renderer, fast rounded-rect fill |
| `src/paint.runelle` | 417 | Display-list painting to RGBA Canvas2D buffers |
| `src/net_policy.runelle` | 940 | Origin allow-list policy, cookies, storage isolation, request interception |
| `src/js_vm.runelle` | 2,855 | Lexer, parser & tree-walk JS evaluator (`Array.from`, `isArray`, `filter`, `map`, `String.includes`, `?.`, closures, `fetch`, `localStorage`, Canvas2D, `mermaid`, step/depth limits) |
| `src/broker.runelle` | 1,097 | Arcana JSON-lines broker protocol, snapshots, DOM/input actions, `wait-network-idle`, screencast frames, parent watchdog |
| `src/main.runelle` | 172 | Standalone CLI (`--broker`, `render`, `version`, `help`) |
| `runtime/folio_host_bridge.c` | 953 | Portable C11 POSIX/Win32 bridge (`prctl` sandbox hardening, `/proc` zombie-aware parent PID check, non-blocking stdio, atomic file I/O, RFC 2083 PNG encoder with NMAX-5552 Adler-32 + LZ77 match scan, clip-aware pixel blitting) |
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

# Headless HTML -> PNG render
./runelle/target/folio render docs/assets/folio-hero.html out.png --width=1200 [--height=0] [--no-scripts]

# Arcana broker mode (JSON-lines over stdio)
./runelle/target/folio --broker --arcana-parent-pid=PID [--stream-events] [--allow-private-network] [--allow-origin=URL]...
```

## Verification Matrix

| Suite | Result | Notes |
| --- | --- | --- |
| `build.sh --check` | **12/12 OK** | `runelle check` on all `src/` + `tests/unit_test.runelle`, plus `runelle-pkg resolve` |
| `build.sh` | **PASS** | `target/folio` **386,888 B** ELF, zero C warnings under `-std=c11 -O2 -Wall -Wextra -Werror` |
| `build.sh --test` | **PASS** | Base64/URL/wildcard, DOM/entities/selectors/labels, CSS/layout/Canvas2D/Mermaid, `folio_png_encode_rgba` -> pure-Runelle `png_decode` roundtrip, JS closures/syntax errors/storage `__proto__`/fuel budget/`Array.from`+`filter`+`map`+`includes`/`?.` optional chaining, origin policy, and 2,000-iter zero-leak stress loop |
| `build.sh --cross-check` | **4/4 PASS** | `linux-x64` (501K), `win64` COFF (815K), `linux-arm64` ELF (846K), `darwin-arm64` Mach-O (745K) |
| `folio_e2e.test.mjs` | **3/3 PASS** | CLI version/help/hero render, broker hello/sandbox/canvas/DOM/watchdog, and full Runelle Arcana + Runelle Folio E2E (lifecycle, WS screencast, nav, cookies, interception) |
| C# `FolioApiBackendTests` | **10/10 PASS** | Run against `runelle/target/folio` + Runelle `arcana` (6 skipped: 2 Windows-only, 4 live-web) |
| C# `ApiServerTests` (live) | **3/3 PASS** | `V1RequiresTokenOriginAndServesPageActions`, `V1ServesFullLifecycleTabsAndHistory`, `V1ServesFullActionsSnapshotAndEvaluation` against live Runelle `arcana api --backend=folio` + Runelle `folio` (`V1ServesStorageCookiesScreenshotAndDiagnostics` expects CDP 200; Arcana's offline slice returns 501) |

## Benchmark (7 Trials vs Folio .NET 10 Budgets)

Measured via `node runelle/tests/bench.mjs`:

| Metric | Runelle 1.1.0 Native | Folio .NET 10 Budget | Comparison |
| --- | ---: | ---: | --- |
| Binary size | **386,888 B** | .NET 10 runtime + app | Standalone ELF, zero runtime |
| Cold `version` | **3.69 ms** | — | — |
| Broker cold `hello` | **3.91 ms** | 178 ms | **45.5× faster** |
| Headless `folio-hero.html` render (101,004 B PNG) | **94.98 ms** | 37 ms | Milestone 2 target |
| Broker `load` (`folio-hero.html`) | **45.64 ms** | — | — |
| Broker `snapshot` | **0.95 ms** | — | — |
| Broker `screenshot` | **25.09 ms** | — | — |
| Peak RSS | **5.88 MiB** | 61 MiB | **10.4× smaller** |

## Milestone 2 Roadmap

- Drive headless `folio-hero.html` render below the 37 ms .NET budget.
- TrueType font shaping & glyph rasterization.
- SVG path rasterizer and CSS Grid layout.
- Expanded JS/DOM compatibility and CDP endpoint support (paired with Arcana).
