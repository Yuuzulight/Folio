# Demo reel

A 67-second 1080p video of what Folio does, in which every frame is rendered by Folio itself. Each frame is an HTML
page; the headless renderer draws it, including the page's scripts (Chart.js pages through the chart bridge, Mermaid
blocks through Folio.Diagrams, React and D3 on the native engine).

```
tools/demo-reel/make-reel.sh            # writes artifacts/demo-reel/folio-reel.mp4
```

Needs the .NET SDK from [CONTRIBUTING.md](../../CONTRIBUTING.md), Python 3 with `numpy` and `scipy`, and `ffmpeg`
with libx264. Runs on Linux; the static renderer and the script engine used here do not need Windows. A full render
is about 2,000 frames and takes roughly 20 minutes on four cores.

## Files

- `gen.py` writes one page per frame. The scenes are functions of time; the shared background moves with the global
  clock only, so it stays continuous across cuts.
- `music.py` synthesizes the soundtrack (original, generated from code). Its transitions follow the scene list in
  `gen.py`, so changing a scene's length keeps the sound in sync.
- `make-reel.sh` builds the renderer, renders the frames, and encodes the video.

To work on one scene, render a few of its frames and look at them:

```
REEL_LOGO=artifacts/demo-reel/logo.jpg python3 tools/demo-reel/gen.py /tmp/reel --frames 765,951
dotnet tests/Folio.RenderTests/bin/Release/net10.0/Folio.RenderTests.dll hero /tmp/reel/f00765.html /tmp/reel/f00765.png 1920
```

## Workarounds

The scripting scene avoids D3 calls that the native engine gets wrong today. String conversion of class instances
skips their `toString`, so `d3.arc()` returns a .NET type name and D3 colour interpolators give black; `d3.scaleBand`
fails on `super.has` in a `Map` subclass, and `d3.format(',')` drops the separator. The scene draws its arc paths and
colours itself and keeps D3 for scales. The code on screen shows what the scene actually runs.
