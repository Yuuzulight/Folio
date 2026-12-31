# Folio — Runelle 1.2 Native Rewrite (Draft)

Standalone native **Runelle `1.2`** implementation of Folio's HTML/CSS/layout/JS/canvas/GUI/broker engine under `runelle/`, staged on branch `draft/runelle-1.1-rewrite`. The existing .NET 10 codebase and `main` branch remain untouched.

## Architecture

Compiled into a single self-contained native executable (`target/folio`, **570,488 bytes**, zero .NET runtime dependency) combining 11 Runelle modules, 15 Runelle `stdlib/stage4` modules (incl. `shm_ring.runelle` and `gui.runelle`), `runtime-stage4-synergy.c` (compiled cleanly with `-DR4_SYNERGY_SHM_ONLY`), `runtime-stage4-gui.c`, and a portable C11 POSIX/Win32 host bridge:

| File | Lines | Responsibility |
| --- | ---: | --- |
| `src/util.runelle` | 1,207 | String/buffer helpers, base64, URL parsing/resolution/form-unescaping, wildcard matching, C11 FB/TTF/SVG/image/GUI/SHM externs |
| `src/json_raw.runelle` | 770 | Zero-dependency JSON parser, writer, and escaping helpers |
| `src/dom.runelle` | 1,773 | Mutable HTML5 DOM (`insertBefore`, `cloneNode`, sibling helpers), entity decoding, label resolution, CSS selector engine (`:root`, `:first-child`, `:last-child`, `:nth-child(n\|odd\|even\|An+B)`, `:not(...)`, `+`, `~`), external CSS / CSS variable storage & image cleanup |
| `src/css.runelle` | 1,672 | Stylesheet & inline style parser, custom properties (`--name`, `var(--name, fallback)`), `@media` (`max-width`, `min-width`, `prefers-color-scheme`), `calc(...)` (`+`, `-`, `*`, `/`, `px`/`%`), `linear-gradient(...)`, `box-shadow`, `transform`, `opacity`, `z-index`, `position`, `right`/`bottom`, CSS Grid (`repeat()`, `fr`, `minmax()`, `gap`, `grid-column: span`) |
| `src/layout.runelle` | 1,007 | Block/inline/flex/grid/table/positioned (`relative`/`absolute`/`fixed`) layout pass, viewport-first `@media` evaluation, deferred `calc(...)` sizing, `<img>` intrinsic/aspect sizing, TrueType text metrics, `<svg>` sizing |
| `src/diagrams.runelle` | 789 | Native Chart.js bar/line charts, Mermaid LR flowchart renderer (vector edges/arrowheads), SVG path & shape rasterizer |
| `src/paint.runelle` | 624 | Display-list painting to C11-backed RGBA Canvas2D buffers, `z-index` ordering, `overflow: hidden` clipping, `opacity` blending, `box-shadow`, `linear-gradient`, `transform: translate/scale`, `<img>` blitting, TrueType text w/ bitmap fallback, SVG dispatch |
| `src/net_policy.runelle` | 1,068 | Origin allow-list policy (fail-closed refusal of unlisted origins incl. explicit loopback `http://` allowlisting), cookies, storage isolation, request interception, origin-governed subresource loader (`<link rel="stylesheet">`, `<img>`, and `data:image/...;base64,...` URIs) |
| `src/js_vm.runelle` | 4,528 | Lexer, parser & tree-walk JS evaluator (ES202x arrays/objects/strings/`Math`, `Map`/`Set`, `for..of`, array/object destructuring, `try`/`catch`/`finally`, `switch`/`case`, template literals `${expr}`, `Promise.resolve`/`reject`/`.then`/`.catch`, `URLSearchParams`, `classList`, `dataset`, `insertBefore`, `cloneNode`, `children`, `nextElementSibling`, `localStorage`/`sessionStorage` w/ `length`/`key(i)`, `?.`, closures, external `<script src>`, `fetch`, Canvas2D, `mermaid`, step/depth limits) |
| `src/broker.runelle` | 1,390 | Arcana JSON-lines broker protocol, origin-governed subresource loading on `load`/`Page.navigate`, snapshots, DOM/input actions, `wait-network-idle`, screencast frames, optional zero-copy `shmName` screenshot publishing (`R4SH` RGBA8, caller-owned segment, PNG/base64 unchanged when omitted), `cdp` command, parent watchdog |
| `src/main.runelle` | 360 | Standalone CLI (`--broker`, `render [--profile] [--allow-private-network] [--allow-origin=URL]...`, `view [--headless-ppm OUT.ppm]`, `version`, `help`) |
| `runtime/folio_host_bridge.c` | 3,882 | Portable C11 POSIX/Win32 bridge (`prctl` sandbox, `/proc` zombie-aware parent PID check, non-blocking stdio, atomic I/O, 4-slot RGBA framebuffer pool, opacity/shadow/gradient rasterizers with flat-span + corner-only-`sqrt` shadow fast path, `folio_gui_blit_fb`, 256-slot PNG/GIF87a/89a/BMP image decoder pool w/ zlib inflate & Adam7, direct single-`memcpy` `folio_shm_publish_fb` `R4SH` publisher with `shm_ring.runelle` fallback, streaming Filter 2/1 PNG encoder, TrueType loader & 4×-AA glyph cache, 4×-AA SVG path/stroke rasterizer) |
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
./runelle/target/folio render docs/assets/folio-hero.html out.png --width=1200 [--height=0] [--no-scripts] [--allow-private-network] [--allow-origin=URL]... [--profile]

# Native GUI window mode (or headless PPM export via Runelle gui.runelle)
./runelle/target/folio view docs/assets/folio-hero.html [--width=1200] [--height=800] [--headless-ppm out.ppm] [--no-scripts] [--allow-private-network] [--allow-origin=URL]...

# Arcana broker mode (JSON-lines over stdio)
./runelle/target/folio --broker --arcana-parent-pid=PID [--stream-events] [--allow-private-network] [--allow-origin=URL]...
```

### Zero-Copy Shared-Memory Screenshot Contract (`shmName`)

When a broker `screenshot` request includes optional `"shmName"`, Folio opens the **caller-created** `R4SH` shared-memory ring segment (never creating an unowned segment), writes raw `RGBA8` pixels via a single `memcpy` from the native C11 framebuffer (falling back to `shm_open` + `shm_write_rgba` for unbound Canvas2D handles), and replies with `{"id":...,"ok":true,"shmSeq":N,"width":W,"height":H,"format":"rgba","bytes":PAY_LEN}`. Invalid names (`..`, `/`, `\`, empty), missing segments, or undersized capacities return `invalid_request` / `shm_error` with no OS paths leaked. When `"shmName"` is omitted, the existing PNG/base64 response is unchanged.

## Verification Matrix

| Suite | Result | Notes |
| --- | --- | --- |
| `build.sh --check` | **12/12 OK** | `runelle check` on all `src/` + `tests/unit_test.runelle`, plus `runelle-pkg resolve` |
| `build.sh` | **PASS** | `target/folio` **570,488 B** ELF, `folio_unit_test` **595,064 B**, linked with `-DR4_SYNERGY_SHM_ONLY` + `runtime-stage4-gui.c`, zero C warnings under `-std=c11 -O2 -Wall -Wextra -Werror` |
| `build.sh --test` | **PASS** | All 13 unit sections: base64/URL/wildcard, DOM/entities/selectors/labels, CSS/layout/Canvas2D/Mermaid, `png_decode` roundtrip, TTF, SVG, Grid, CDP `Page.getLayoutMetrics`, CSS vars/`@media`/`calc()`/position/`z-index`/`overflow`/opacity/`box-shadow`/`linear-gradient`/`transform`/`:first-child`/`:last-child`/`:nth-child`/`:not`/`+`/`~`, ES202x JS & DOM, PNG/GIF/BMP `data:` URIs, headless `gui.runelle` blit, origin policy, and 2,000-iter leak stress |
| `build.sh --cross-check` | **4/4 PASS** | `linux-x64` (661K), `win64` COFF (1.1M), `linux-arm64` ELF (1.1M), `darwin-arm64` Mach-O (980K) |
| `folio_e2e.test.mjs` | **6/6 PASS** | CLI version/help/hero render, broker hello/sandbox/canvas/DOM/watchdog, full Runelle Arcana + Runelle Folio E2E, real `/dev/shm` `shm_ring` byte-exact RGBA delivery & error safety + 7-trial paired latency, multi-file local HTTP external CSS/JS/PNG/GIF/BMP + fail-closed denied-origin refusal + CLI origin flags, and `folio view --headless-ppm` P6 RGB verification |
| C# `FolioApiBackendTests` | **10/10 PASS** | Run against `runelle/target/folio` + Runelle `arcana` (6 skipped) |
| C# `ApiServerTests` (live) | **6/6 PASS** | 4 live `V1*` tests + 2 shutdown tests against live Runelle `arcana api --backend=folio --allow-private-network` + Runelle `folio` (2 skipped) |

## Benchmark (7 Trials vs Folio .NET 10 Budgets)

Measured via `node runelle/tests/bench.mjs`:

| Metric | Runelle 1.2 Native | Folio .NET 10 Budget | Comparison |
| --- | ---: | ---: | --- |
| Binary size | **570,488 B** | .NET 10 runtime + app | Standalone ELF, zero runtime |
| Cold `version` | **3.68 ms** | — | — |
| Broker cold `hello` | **3.89 ms** | 178 ms | **45.8× faster** |
| Headless `folio-hero.html` render (124,432 B PNG, w/ box-shadow) | **32.97 ms** | 37 ms | **Beats budget (< 37 ms)** |
| Broker `load` (`folio-hero.html`) | **21.80 ms** | — | — |
| Broker `snapshot` | **0.79 ms** | — | — |
| Broker `screenshot` (PNG/base64) | **10.51 ms** | — | — |
| Peak RSS | **8.30 MiB** | 61 MiB | **7.3× smaller** |

### Paired `shm_ring` Screenshot Latency (7 Trials, `1280×720` `folio-hero.html`, `3,686,400 B` RGBA)

Measured in `node --test runelle/tests/folio_e2e.test.mjs` against a real POSIX `/dev/shm` `R4SH` segment:

| Transport | Median Latency | Speedup vs `shm_ring` |
| --- | ---: | ---: |
| `stdio` base64 PNG (undecoded wire PNG) | `10.12 ms` | `2.18×` slower |
| `stdio` base64 PNG + PNG decode to RGBA | `75.81 ms` | `16.30×` slower |
| **`shm_ring` raw RGBA (direct C11 `memcpy`)** | **`4.65 ms`** | baseline |

## Known Caveats

- `js_vm.runelle` stores integer arithmetic values in slot 1 alongside raw decimal text in slot 2, so `Math.PI` preserves exact decimal formatting (`3.141592653589793`) while integer binary operators truncate operands.
- TrueType fonts auto-discover system sans/bold/mono `.ttf` files (Linux DejaVu, macOS/Win32 standard paths, or `FOLIO_FONT_SANS` / `FOLIO_FONT_MONO` overrides), falling back to the built-in bitmap font when none are found.
- In headless environments (`DISPLAY` unset or `RUNELLE_HEADLESS=1`), `folio view` without `--headless-ppm` renders and presents via the headless framebuffer then exits cleanly instead of blocking on a window event loop.
