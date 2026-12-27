<p align="center">
  <img src="docs/assets/folio-logo.png" alt="Folio" width="300">
</p>

<p align="center">
  Render HTML and CSS to PNG or embed interactive previews in Windows Forms with C#.
</p>

<p align="center">
  <a href="https://github.com/Yuuzulight/Folio/actions/workflows/ci.yml"><img src="https://github.com/Yuuzulight/Folio/actions/workflows/ci.yml/badge.svg" alt="CI"></a>
  <a href="https://github.com/Yuuzulight/Folio/releases/latest"><img src="https://img.shields.io/github/v/release/Yuuzulight/Folio" alt="Latest release"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/licence-Mashiron--1.0-blue" alt="Mashiron-1.0"></a>
</p>

<p align="center">
  <a href="docs/releases/1.0.0.md">Release notes</a> &middot;
  <a href="docs/architecture.md">Documentation</a> &middot;
  <a href="#what-folio-supports">Supported features</a> &middot;
  <a href="https://github.com/Yuuzulight/Folio/milestone/9">1.1 plans</a>
</p>

<p align="center">
  <strong>.NET 10</strong> &middot; Headless PNG rendering &middot; WinForms control &middot; Sandboxed JavaScript on Windows
</p>

## Choose a rendering path

Folio turns an HTML string and its CSS into a PNG or an interactive document inside a .NET 10 application. Use it for single-file reports, dashboards and generated HTML previews. Your application owns the window, resource access and document lifecycle. Folio has no browser chrome, extensions or browsing profile UI.

| Goal | Entry point | Platform |
|---|---|---|
| Save a report as a full-page PNG | `Folio.Rendering.HeadlessRenderer.RenderPng` | Windows or Linux, no script execution |
| Display a selectable, scrollable document | `Folio.WinForms.FolioView.LoadHtml` | Windows Forms, scripts disabled by default |
| Run page JavaScript in the control | `ScriptingPolicy.ContentProcess` plus the standalone host | Windows AppContainer, win-x64 host supplied with v1.0.0 |

[Mana's artifact viewer](https://github.com/Yuuzulight/Mana/blob/1073c9f455085d68dda9c6ab02a371c5208cfbaa/windows-native-launcher/ArtifactViewerForm.cs#L332) loads generated HTML into a FolioView and [enables scripting only when it finds the host](https://github.com/Yuuzulight/Mana/blob/1073c9f455085d68dda9c6ab02a371c5208cfbaa/windows-native-launcher/ArtifactViewerForm.cs#L438). Its [launcher pins 1.0.0](https://github.com/Yuuzulight/Mana/blob/1073c9f455085d68dda9c6ab02a371c5208cfbaa/windows-native-launcher/ManaNativeLauncher.csproj#L138-L139). [Arcana](https://github.com/Yuuzulight/Arcana/blob/fd0a07dc53621e63dd3a4dd507b3982b43a05bd3/src/Arcana.Runtime/FolioBrowserBackend.cs#L12-L13) provides browser automation and can opt into Folio's headless broker. Neither project is required to embed Folio.

## Install the latest release

Use the .NET 10 SDK and GitHub CLI. From an existing project directory, download the four packages from [v1.0.0](https://github.com/Yuuzulight/Folio/releases/tag/v1.0.0) and compare their SHA-256 hashes with the downloaded manifest before adding the local feed.

```powershell
gh release download v1.0.0 --repo Yuuzulight/Folio --pattern "*.nupkg" --pattern SHA256SUMS.txt --dir folio-feed
Get-FileHash ./folio-feed/*.nupkg -Algorithm SHA256
Get-Content ./folio-feed/SHA256SUMS.txt
```

For a console application, add just the core package. The local source registration persists across projects.

```powershell
dotnet nuget add source (Resolve-Path ./folio-feed).Path --name folio
dotnet add package Folio --version 1.0.0
```

### Write a PNG

Use this as `Program.cs` in a `net10.0` console project. Folio uses bundled fonts and limits image dimensions.

```csharp
using System.IO;
using Folio.Rendering;

const string html = "<h1>Quarterly report</h1><p>Revenue rose <strong>12%</strong>.</p>";
byte[] png = HeadlessRenderer.RenderPng(html, width: 800);
File.WriteAllBytes("report.png", png);
```

### Embed a Windows Forms preview

In a `net10.0-windows` WinForms project with the feed registered, run `dotnet add package Folio.WinForms --version 1.0.0`. This brings in `Folio`, `Folio.Scripting` and `Folio.Diagrams`. Inside the form constructor after `InitializeComponent()`, add the control to the form so the form disposes it on close.

```csharp
var view = new Folio.WinForms.FolioView { Dock = System.Windows.Forms.DockStyle.Fill };
Controls.Add(view);
view.LoadHtml("<h1>Preview</h1><p>Select this text.</p>");
```

### Opt into JavaScript

Download `Folio.ContentHost-1.0.0-win-x64.zip` from the same release, verify its checksum and deploy its entire contents, including `fonts`, under `Folio` beside your application executable. Add `using Folio;` at the top of the form file and insert this before `view.LoadHtml`.

```csharp
view.Options = new FolioOptions
{
    Fonts = view.Options.Fonts,
    Scripting = ScriptingPolicy.ContentProcess,
    ContentProcessPath = System.IO.Path.Combine(System.AppContext.BaseDirectory, "Folio", "Folio.ContentHost.exe")
};
```

The host runs scripts out of process with resource limits. Enabling scripts does not grant network, media or capture permissions. Review [feature capabilities](docs/feature-capabilities.md) and check diagnostics for unsupported features.

## Release and main

The examples above target [1.0.0](docs/releases/1.0.0.md). Its built-in bridge covers bar and line charts. [The 1.0.0 diagram renderer](https://github.com/Yuuzulight/Folio/blob/v1.0.0/src/Folio.Diagrams/DiagramRenderer.cs#L81-L108) already handles all eight families listed below. Expanded chart support, improved diagram layout and styling, the H.264 build switch and the [experimental CDP bridge](tools/Folio.CdpBench/README.md) are on main. The bridge accepts one controlling connection and serial commands for a limited Playwright or Puppeteer workflow. Full locator automation and asynchronous evaluation are outside that subset.

For source builds, follow [CONTRIBUTING.md](CONTRIBUTING.md) and the SDK selection in [global.json](global.json). Skia and Jint are separate comparison projects. The default renderer and script host use Folio's own engines.

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/assets/folio-architecture-dark.svg">
    <source media="(prefers-color-scheme: light)" srcset="docs/assets/folio-architecture-light.svg">
    <img src="docs/assets/folio-architecture-light.svg" width="760" alt="Folio lays out HTML and CSS and runs scripts with strict limits. Windows isolates the headless content process in an AppContainer. The host brokers permitted network access over IPC.">
  </picture>
</p>

<p align="center">
  <img src="docs/assets/folio-hero.png" alt="A report page rendered by Folio: styled text, a table, a bar chart and a flowchart" width="760">
  <br>
  <sub>A page rendered by Folio itself on its own script engine: styled text and a table, a chart drawn by Folio's chart bridge, and a flowchart drawn by Folio's diagram renderer. Regenerate it with <code>dotnet run --project tests/Folio.RenderTests -c Release -- hero docs/assets/folio-hero.html docs/assets/folio-hero.png 1200</code>.</sub>
</p>

## Demo reel

[Download the Folio demo reel](https://github.com/Yuuzulight/Folio/releases/download/v1.0.0/folio-reel.mp4) (67 seconds, 1080p MP4). Folio rendered every frame.

## What Folio supports

This table describes main. Support applies to the tested examples and library versions.

| Area | Status | Notes |
|---|---|---|
| HTML and CSS layout, text, bundled fonts | Supported | Bundled fonts cover a finite licensed set; families load on demand. |
| SVG and images | Supported | |
| Headless render to PNG | Supported | Windows and Linux. |
| Interactive control (hover, clicks, scroll, selection, resize) | Supported | Windows. |
| Scripting | Supported | Folio's own JavaScript engine in a sandboxed process. React 18.3.1 with Babel, Twind, D3 7.9.0 and Phaser 3.90.0 are tested. Chart.js and Mermaid are not run as libraries: a page that loads Chart.js is drawn by Folio's chart bridge, and Mermaid blocks by Folio's diagram renderer. See the rows below. |
| Charts | Partial | A subset of Chart.js 4 for bar, line, pie and doughnut charts: dataset colours, several datasets, stacking, horizontal bars, legend and title, round axis ticks, min, max and grace, and tension, fill and dash on lines. Layout was matched to Chart.js. Other chart types are not drawn and raise a diagnostic. |
| Diagrams | Partial | Since 1.0.0, `Folio.Diagrams` renders Mermaid-style flowcharts, sequence, class, state, ER, pie, timeline and Gantt diagrams. Main adds layered flowchart layout, orthogonal edge routing and content-sized canvases. Class and ER relationships use plain arrows. |
| Canvas 2D | Supported | |
| WebRTC | Supported, with limits | Data channels, Opus, VP8 and H.264 receive, through a host-mediated transport. Interop was checked with Chrome only; sent video is VP8 key frames only. See the [release notes](docs/releases/1.0.0.md#known-limits). |
| WebAssembly, WebGL, workers, media, camera and microphone | Partial | Available when the host grants them; coverage is the tested corpus. Capture needs a host-supplied provider. |
| Iframes | Partial | Implemented, but not yet promoted to the production feature set; artifacts that use them fall back. |
| Service workers | Experimental | Denied by default. A host can opt in by setting `FeatureCapabilities.ServiceWorkers` to `true` in `FolioOptions.Capabilities`. |
| Browser navigation UI, address bar, extensions, profiles | Not supported | Out of scope. |

The [consumer readiness audit](docs/consumer-readiness-audit.md) and [feature capabilities](docs/feature-capabilities.md) have the detail, and the [release notes](docs/releases/1.0.0.md#known-limits) list the known limits.

### Building without H.264

Folio includes the managed H.264 receiver by default. For a commercial Mana or Folio build that excludes it, build from source with
`dotnet build src/Folio.Scripting -c Release -p:FolioDisableH264=true`. Pass the same property when packing or publishing the
host with Folio project references. A prebuilt package keeps the codec selection it was built with.

This removes H.264 decoding, SDP negotiation and WebRTC capability advertising. VP8 and Opus remain available.
Review the [codec notices](THIRD-PARTY-NOTICES.md#h264-decoder-and-test-streams) for distribution considerations.

## Footprint

The 1.0.0 measurements below were taken on an AMD Ryzen 7 5800X, Windows 11, .NET SDK 10.0.403, JIT, on a quiet machine. Figures are medians; the [measurements record](docs/releases/1.0.0-measurements.md) has the method, the ranges and every row.

| What | Measured | Budget |
|---|---|---|
| Script start-up, ordinary libraries (React, Twind, diagrams) | 23 to 25 ms, at most 61 MiB | 50 ms, 80 MiB |
| Script start-up, charts (D3, chart bridge) | 30 to 33 ms, at most 63 MiB | 60 ms, 85 MiB |
| Script start-up, Phaser | 98 ms, at most 86 MiB | 180 ms, 130 MiB |
| Script host cold start | 178 ms | 400 ms |
| First paint, headless | 37 ms | 50 ms |
| First paint, visible control | **53.5 ms: over budget** | 50 ms |
| Animation frame, typical dashboard | 6.2 ms | 8 ms |
| Scroll frame (retained scroll) | 1.6 ms | 8 ms |

The visible first paint misses its budget in JIT mode. ReadyToRun or NativeAOT packaging removes most of the cause, and that choice is the application's.

## Documentation

- [Architecture](docs/architecture.md), [roadmap](docs/roadmap.md) and [interactive artifacts](docs/interactive-artifacts.md)
- [Content process sandbox](docs/content-process-sandbox.md) and [dependencies](docs/dependencies.md)
- [Release notes for 1.0.0](docs/releases/1.0.0.md)

## Contributing

Building, running the tests, fuzzing, benchmarks and packing are described in [CONTRIBUTING.md](CONTRIBUTING.md).

## Licence

The [v1.0.0 source tag](https://github.com/Yuuzulight/Folio/blob/v1.0.0/LICENSE) carries Apache 2.0. Check the notices for the files you distribute.

The main branch is available under the [Mashiron License, Version 1.0 (Mashiron-1.0)](LICENSE).
You can use Folio in your own projects, including commercial products, subject to the licence terms.
Third-party AI training requires prior express written permission from Mashiron Labs.

See [NOTICE](NOTICE) and [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
