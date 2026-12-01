#!/usr/bin/env python3
"""Generates one HTML page per frame of the Folio demo reel; make-reel.sh renders each with Folio's headless renderer.

usage: REEL_LOGO=logo.jpg gen.py OUTDIR [--only SCENE_INDEX] [--step N] [--frames 10,20,...]

Every scene is a function of its local time t (and, for continuous motion, the global time g), so any frame can be
regenerated on its own. The background depends only on g, which keeps it continuous across scene cuts.
"""
import base64, html, math, os, re, sys

W, H, FPS = 1920, 1080, 30
HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.abspath(os.path.join(HERE, "..", ".."))
LOGO = ("data:image/jpeg;base64," + base64.b64encode(open(os.environ["REEL_LOGO"], "rb").read()).decode()) if "REEL_LOGO" in os.environ else ""

CHART_JS = '<script src="https://cdn.jsdelivr.net/npm/chart.js@4.4.7/dist/chart.umd.min.js"></script>'
MERMAID_JS = '<script src="https://cdn.jsdelivr.net/npm/mermaid@11.4.1/dist/mermaid.min.js"></script>'
REACT_JS = ('<script src="https://cdnjs.cloudflare.com/ajax/libs/react/18.3.1/umd/react.production.min.js"></script>'
            '<script src="https://cdnjs.cloudflare.com/ajax/libs/react-dom/18.3.1/umd/react-dom.production.min.js"></script>'
            '<script src="https://cdnjs.cloudflare.com/ajax/libs/d3/7.9.0/d3.min.js"></script>')

# ---------------------------------------------------------------- easing

def clamp(x, a=0.0, b=1.0):
    return max(a, min(b, x))

def ease_out(x):  # expo-ish out, smooth landing
    x = clamp(x)
    return 1 - (1 - x) ** 4

def ease_in_out(x):
    x = clamp(x)
    return 4 * x ** 3 if x < .5 else 1 - (-2 * x + 2) ** 3 / 2

def ease_in(x):
    x = clamp(x)
    return x ** 3

def seg(t, start, dur):
    return ease_out((t - start) / dur)

def lerp(a, b, p):
    return a + (b - a) * p

def f(x, n=3):
    return f"{x:.{n}f}"

# ---------------------------------------------------------------- building blocks

def fade_up(p, dist=34, blur=10):
    """Style for an element entering: rises, sharpens and fades in."""
    if p >= 0.999:
        return ""
    return (f"opacity:{f(p)};transform:translateY({f((1 - p) * dist, 1)}px);"
            + (f"filter:blur({f((1 - p) * blur, 2)}px);" if blur and p < 0.98 else ""))

def words(text, t, start, stagger=0.07, dur=0.9, cls=""):
    """Kinetic headline: each word rises out of a mask."""
    out = []
    for i, w in enumerate(text.split(" ")):
        if w == "/":
            out.append("<br>")
            continue
        p = seg(t, start + i * stagger, dur)
        inner = f"transform:translateY({f((1 - p) * 105, 1)}%);" if p < 0.999 else ""
        out.append(f'<span class="wm"><span class="wi {cls}" style="{inner}">{w}</span></span>')
    return " ".join(out).replace(" <br> ", "<br>")

def typed(src, t, start, cps):
    n = int(clamp((t - start) * cps, 0, len(src)))
    return src[:n], n < len(src)

def count(t, start, dur, target, decimals=0):
    v = target * ease_in_out((t - start) / dur)
    return f"{v:,.{decimals}f}"

def eyebrow(num, label, t, start=0.05):
    p = seg(t, start, 0.8)
    return (f'<div class="eyebrow" style="{fade_up(p, 16, 4)}"><span class="en">{num:02d}</span>'
            f'<span class="el" style="width:{f(p * 56, 1)}px"></span>{label}</div>')

# ---------------------------------------------------------------- global look

CSS = """
*{box-sizing:border-box}
html,body{margin:0;width:1920px;height:1080px;overflow:hidden}
body{background:#05061A;color:#F2F2FF;font:28px/1.45 "Source Sans 3",sans-serif;position:relative}
.bg{position:absolute;left:0;top:0;width:1920px;height:1080px;overflow:hidden}
.orb{position:absolute;border-radius:50%}
.dots{position:absolute;left:0;top:0}
.vig{position:absolute;left:0;top:0;width:1920px;height:1080px;background:radial-gradient(ellipse at 50% 45%,rgba(5,6,26,0) 45%,rgba(2,2,12,.75) 100%)}
.chrome{position:absolute;left:0;top:0;width:1920px;height:1080px}
.brand{position:absolute;left:96px;top:56px;display:flex;align-items:center;gap:14px;font-size:24px;font-weight:700;letter-spacing:.01em}
.brand .bi{width:36px;height:36px;border-radius:10px;overflow:hidden;box-shadow:0 0 0 1px rgba(255,255,255,.18)}
.brand .bi img{display:block;width:36px;height:36px}
.brand .v{font:400 16px "Source Code Pro",monospace;color:#8C8FC8;border:1px solid rgba(140,143,200,.35);border-radius:999px;padding:2px 10px;margin-left:4px}
.idx{position:absolute;right:96px;top:62px;font:400 17px "Source Code Pro",monospace;color:#8C8FC8;letter-spacing:.12em}
.idx b{color:#F2F2FF;font-weight:400}
.prog{position:absolute;left:96px;bottom:60px;width:220px;height:3px;border-radius:2px;background:rgba(255,255,255,.12);overflow:hidden}
.prog i{display:block;height:3px;background:#8F8BFF}
.stamp{position:absolute;right:96px;bottom:50px;font:400 16px "Source Code Pro",monospace;color:#8C8FC8;letter-spacing:.06em;display:flex;align-items:center;gap:10px}
.stamp .d{width:8px;height:8px;border-radius:50%;background:#7EE0B5}
.scene{position:absolute;left:0;top:0;width:1920px;height:1080px}
.cam{position:absolute;left:0;top:0;width:1920px;height:1080px}
.wm{display:inline-block;overflow:hidden;vertical-align:top;padding-bottom:.08em;margin-bottom:-.08em}
.wi{display:inline-block}
.eyebrow{display:flex;align-items:center;gap:16px;font:400 18px "Source Code Pro",monospace;letter-spacing:.2em;text-transform:uppercase;color:#A9A5FF}
.eyebrow .en{color:#F2F2FF}
.eyebrow .el{display:inline-block;height:1px;background:#A9A5FF}
h1{font:700 84px/1.04 "Source Serif 4",serif;letter-spacing:-.015em;margin:26px 0 0}
h1 em{font-style:italic;color:#B9B2FF}
.lede{font-size:30px;line-height:1.5;color:#A6A8D6;margin:30px 0 0;max-width:640px}
.left{position:absolute;left:120px;top:250px;width:660px}
.right{position:absolute;left:860px;top:150px;width:940px;height:780px}
.glass{background:rgba(22,23,58,.72);border:1px solid rgba(160,160,255,.16);border-radius:24px;box-shadow:0 30px 80px rgba(0,0,0,.45)}
.mono{font-family:"Source Code Pro",monospace}
.chip{display:inline-block;font:400 18px "Source Code Pro",monospace;color:#CFCBFF;border:1px solid rgba(169,165,255,.35);background:rgba(108,108,255,.08);border-radius:999px;padding:7px 16px;margin:0 10px 12px 0}
.code{font:400 22px/1.65 "Source Code Pro",monospace;color:#D9DAFF;white-space:pre}
.code .k{color:#B39CFF}.code .s{color:#8FE3B8}.code .c{color:#6E70A8}.code .n{color:#FFC98B}.code .f{color:#8EC5FF}
.caret{display:inline-block;width:12px;height:26px;background:#A9A5FF;vertical-align:-4px;margin-left:2px}
.winbar{display:flex;gap:9px;padding:18px 22px 0}
.winbar i{width:13px;height:13px;border-radius:50%;background:rgba(255,255,255,.16)}
.winbar span{margin-left:auto;font:400 15px "Source Code Pro",monospace;color:#7F82BA}
"""

def background(g):
    """Continuous across every scene: driven by global time only."""
    o1x = 1920 * (0.22 + 0.06 * math.sin(g * 0.21)); o1y = 1080 * (0.25 + 0.07 * math.cos(g * 0.17))
    o2x = 1920 * (0.80 + 0.05 * math.cos(g * 0.19)); o2y = 1080 * (0.78 + 0.06 * math.sin(g * 0.23))
    o3x = 1920 * (0.60 + 0.10 * math.sin(g * 0.11 + 1.3)); o3y = 1080 * (0.18 + 0.05 * math.sin(g * 0.29))
    def orb(x, y, r, rgba):
        return (f'<div class="orb" style="left:{f(x - r, 1)}px;top:{f(y - r, 1)}px;width:{2 * r}px;height:{2 * r}px;'
                f'background:radial-gradient(circle,{rgba} 0%,rgba(5,6,26,0) 68%)"></div>')
    # a faint drifting dot lattice
    off = (g * 6) % 48
    dots = []
    for yy in range(-1, 24):
        for xx in range(-1, 42):
            x = xx * 48 + off; y = yy * 48 + off * .5
            dots.append(f'<circle cx="{f(x, 1)}" cy="{f(y, 1)}" r="1.1"/>')
    return (f'<div class="bg">'
            + orb(o1x, o1y, 820, "rgba(88,80,236,.42)")
            + orb(o2x, o2y, 760, "rgba(124,58,237,.30)")
            + orb(o3x, o3y, 560, "rgba(56,189,248,.13)")
            + f'<svg class="dots" width="1920" height="1080"><g fill="rgba(200,200,255,.07)">{"".join(dots)}</g></svg>'
            + '<div class="vig"></div></div>')

def chrome(g, total, index, count_, label, alpha):
    if alpha <= 0.001:
        return ""
    return (f'<div class="chrome" style="opacity:{f(alpha)}">'
            f'<div class="brand"><span class="bi"><img src="{LOGO}"></span>Folio<span class="v">1.0</span></div>'
            f'<div class="idx"><b>{index:02d}</b> / {count_:02d} &nbsp;·&nbsp; {html.escape(label.upper())}</div>'
            f'<div class="prog"><i style="width:{f(220 * g / total, 1)}px"></i></div>'
            f'<div class="stamp"><span class="d" style="opacity:{f(.55 + .45 * math.sin(g * 4))}"></span>Every frame rendered by Folio</div>'
            '</div>')

# ---------------------------------------------------------------- scenes
# Each scene: (label, duration, fn(t, d) -> (css, body, scripts))

def s_intro(t, d):
    lp = seg(t, 0.25, 1.6)
    scale = lerp(0.82, 1.0, lp)
    blur = (1 - lp) * 24
    ring = seg(t, 0.5, 2.2)
    tag_p = seg(t, 1.65, 1.0)
    sub_p = seg(t, 2.05, 1.0)
    line_w = seg(t, 1.5, 1.4) * 520
    css = """
    .center{position:absolute;left:0;top:0;width:1920px;height:1080px;display:flex;flex-direction:column;align-items:center;justify-content:center}
    .logo{width:300px;height:300px;border-radius:72px;overflow:hidden;box-shadow:0 40px 120px rgba(73,70,229,.55),0 0 0 1px rgba(255,255,255,.2)}
    .logo img{display:block;width:300px;height:300px}
    .halo{position:absolute;left:810px;width:300px;height:300px;border-radius:50%;border:1px solid rgba(169,165,255,.5)}
    .word{font:700 168px/1 "Source Serif 4",serif;letter-spacing:-.03em;margin-top:52px}
    .rule{height:1px;background:linear-gradient(90deg,rgba(169,165,255,0),#A9A5FF,rgba(169,165,255,0));margin:34px 0 28px}
    .tag{font-size:36px;color:#C9C8F0}
    .sub{font:400 19px "Source Code Pro",monospace;letter-spacing:.24em;text-transform:uppercase;color:#8C8FC8;margin-top:22px}
    """
    halos = ""
    for k in range(3):
        q = clamp(ring - k * 0.18)
        if 0 < q < 1:
            s = 1 + q * 1.6
            halos += (f'<div class="halo" style="top:{f(240 - 150 * (s - 1), 1)}px;left:{f(810 - 150 * (s - 1), 1)}px;'
                      f'width:{f(300 * s, 1)}px;height:{f(300 * s, 1)}px;opacity:{f((1 - q) * .7)}"></div>')
    body = f"""{halos}<div class="center">
      <div class="logo" style="opacity:{f(lp)};transform:scale({f(scale)});filter:blur({f(blur, 2)}px)"><img src="{LOGO}"></div>
      <div class="word">{words("Folio", t, 0.85, 0.08, 1.1)}</div>
      <div class="rule" style="width:{f(line_w, 1)}px"></div>
      <div class="tag" style="{fade_up(tag_p)}">A lightweight HTML &amp; CSS rendering engine for .NET</div>
      <div class="sub" style="{fade_up(sub_p, 20)}">Written from scratch in C#</div>
    </div>"""
    return css, body, ""

def s_statement(t, d):
    css = """
    .st{position:absolute;left:200px;top:300px;font:700 112px/1.12 "Source Serif 4",serif;letter-spacing:-.02em}
    .st .dim{color:#5D5F96}
    .note{position:absolute;left:204px;top:760px;font-size:30px;color:#A6A8D6;max-width:1100px}
    """
    body = f"""<div class="st">
      <div>{words("Real web pages.", t, 0.1, 0.09)}</div>
      <div>{words("Drawn in your app.", t, 0.65, 0.09)}</div>
      <div class="dim">{words("No browser inside.", t, 1.25, 0.09, cls="")}</div>
    </div>
    <div class="note" style="{fade_up(seg(t, 1.9, 1.0))}">Reports, tables, charts and small interactive pages, rendered inside your application's own window or straight to an image.</div>"""
    return css, body, ""

def s_type(t, d):
    rows = [
        ("Latin", "Typeset, not screenshotted.", '"Source Serif 4",serif', "italic", ""),
        ("Greek", "Γειά σου, Κόσμε", "", "", ""),
        ("Cyrillic", "Привет, мир", "", "", ""),
        ("Hebrew · RTL", "שלום עולם", "", "", "rtl"),
        ("Arabic · RTL", "مرحبا بالعالم", "", "", "rtl"),
        ("Chinese", "你好，世界", "", "", ""),
        ("Japanese", "こんにちは、世界", "", "", ""),
        ("Emoji", "📈 🧾 ✨ 🎉", "", "", ""),
    ]
    css = """
    .spec{position:absolute;left:0;top:30px;width:940px;padding:20px 52px}
    .row{display:flex;align-items:baseline;border-bottom:1px solid rgba(160,160,255,.13);padding:16px 0 15px}
    .row .lab{width:210px;font:400 16px "Source Code Pro",monospace;letter-spacing:.14em;text-transform:uppercase;color:#8C8FC8}
    .row .txt{flex:1;font-size:44px;line-height:1.2}
    .row .txt.rtl{text-align:right}
    .big{position:absolute;right:-10px;top:-10px;font:italic 700 300px/1 "Source Serif 4",serif;color:rgba(169,165,255,.06)}
    """
    rws = ""
    for i, (lab, txt, fam, sty, dirn) in enumerate(rows):
        p = seg(t, 0.55 + i * 0.13, 0.9)
        st = ""
        if fam: st += f"font-family:{fam};"
        if sty: st += f"font-style:{sty};"
        if i == 0: st += "font-size:50px;"
        rws += (f'<div class="row" style="{fade_up(p, 24, 6)}"><span class="lab">{lab}</span>'
                f'<span class="txt {dirn}" {"dir=rtl" if dirn else ""} style="{st}">{txt}</span></div>')
    body = f"""<div class="left">{eyebrow(2, "Typography", t)}
      <h1>{words("Text that / holds up.", t, 0.15)}</h1>
      <p class="lede" style="{fade_up(seg(t, 0.8, 1))}">Real font shaping with HarfBuzz-grade rules, right-to-left scripts, CJK and colour emoji. Bundled fonts load on demand.</p></div>
      <div class="right"><div class="big" style="opacity:{f(seg(t, .3, 1.5))}">Aa</div><div class="spec">{rws}</div></div>"""
    return css, body, ""

def s_layout(t, d):
    css = """
    .app{position:absolute;left:0;top:40px;width:960px;height:700px;overflow:hidden;display:flex}
    .side{width:200px;padding:28px 22px;border-right:1px solid rgba(160,160,255,.12)}
    .side .it{height:14px;border-radius:7px;background:rgba(255,255,255,.10);margin:0 0 22px}
    .side .it.on{background:#8F8BFF}
    .main{flex:1;padding:30px 34px}
    .hdr{display:flex;align-items:center;justify-content:space-between;margin-bottom:26px}
    .hdr .t{font:700 30px "Source Serif 4",serif}
    .av{display:flex}.av i{width:38px;height:38px;border-radius:50%;border:3px solid #16173A;margin-left:-10px}
    .grid{display:grid;grid-template-columns:repeat(3,1fr);gap:18px}
    .kpi{border-radius:18px;padding:20px 22px;background:rgba(255,255,255,.05);border:1px solid rgba(160,160,255,.13)}
    .kpi .l{font:400 14px "Source Code Pro",monospace;letter-spacing:.12em;text-transform:uppercase;color:#8C8FC8}
    .kpi .v{font:700 42px/1.2 "Source Sans 3";margin-top:6px;white-space:nowrap}.kpi .v small{font-size:22px;color:#A6A8D6;margin-left:4px}
    .kpi .dl{font-size:17px;color:#7EE0B5}
    .ic{width:44px;height:44px;border-radius:12px;float:right}
    .wide{grid-column:span 2;height:250px;position:relative}
    .bars{position:absolute;left:22px;right:22px;bottom:22px;height:170px;display:flex;align-items:flex-end;gap:12px}
    .bars i{flex:1;border-radius:6px 6px 2px 2px;background:linear-gradient(180deg,#A9A5FF,#5B5BF0)}
    .tall{height:250px}
    .pr{margin:16px 0 0}.pr .tr{height:8px;border-radius:4px;background:rgba(255,255,255,.09);margin-top:7px}
    .pr .tr i{display:block;height:8px;border-radius:4px}
    .pr .nm{font-size:17px;color:#C9C8F0;display:flex;justify-content:space-between}
    .tog{width:46px;height:26px;border-radius:13px;position:relative;display:inline-block;vertical-align:middle}
    .tog i{position:absolute;top:3px;width:20px;height:20px;border-radius:50%;background:#fff}
    .stk{position:absolute;right:-18px;top:6px;padding:10px 22px;border-radius:12px;background:#FFC98B;color:#1E1B3A;font:700 18px "Source Code Pro",monospace;letter-spacing:.1em;box-shadow:0 14px 30px rgba(0,0,0,.35)}
    """
    app_p = seg(t, 0.3, 1.1)
    def card(i):
        return fade_up(seg(t, 0.7 + i * 0.12, 0.9), 40, 8)
    kp = [("Revenue", 48210, "$", "+12.4%", "linear-gradient(135deg,#8F8BFF,#5B5BF0)"),
          ("Orders", 3904, "", "+8.1%", "linear-gradient(135deg,#7FD4FF,#3B82F6)"),
          ("Latency", 187, "", "−21 ms", "linear-gradient(135deg,#7EE0B5,#10B981)")]
    kpis = ""
    for i, (l, v, pre, dl, grad) in enumerate(kp):
        val = count(t, 0.9 + i * .12, 1.6, v)
        unit = "<small>ms</small>" if l == "Latency" else ""
        kpis += (f'<div class="kpi" style="{card(i)}"><div class="ic" style="background:{grad}"></div><div class="l">{l}</div>'
                 f'<div class="v">{pre}{val}{unit}</div><div class="dl">{dl}</div></div>')
    heights = [38, 52, 46, 64, 58, 72, 66, 84, 78, 92]
    bp = [seg(t, 1.3 + i * 0.05, 0.9) for i in range(len(heights))]
    bars = "".join(f'<i style="height:{f(h * p, 1)}%"></i>' for h, p in zip(heights, bp))
    prs = ""
    for i, (nm, pct, col) in enumerate([("Batching", 82, "#8F8BFF"), ("Transform", 64, "#7FD4FF"), ("Storage", 47, "#7EE0B5")]):
        p = seg(t, 1.6 + i * 0.12, 1.2)
        prs += f'<div class="pr"><div class="nm"><span>{nm}</span><span class="mono" style="font-size:15px">{int(pct * p)}%</span></div><div class="tr"><i style="width:{f(pct * p, 1)}%;background:{col}"></i></div></div>'
    tg = seg(t, 2.3, .5)
    tog = (f'<div style="margin-top:20px;font-size:17px;color:#C9C8F0">Live updates &nbsp;<span class="tog" style="background:rgba({int(lerp(255, 143, tg))},{int(lerp(255, 139, tg))},255,{f(lerp(.15, 1, tg))})">'
           f'<i style="left:{f(3 + 20 * tg, 1)}px"></i></span></div>')
    stk_p = seg(t, 2.0, .7)
    avc = ["#FFC98B", "#8EC5FF", "#B39CFF", "#7EE0B5"]
    body = f"""<div class="left">{eyebrow(3, "Layout", t)}
      <h1>{words("Modern CSS, / laid out natively.", t, 0.15)}</h1>
      <div style="margin-top:36px;{fade_up(seg(t, .8, 1))}"><span class="chip">flexbox</span><span class="chip">grid</span><span class="chip">gradients</span><span class="chip">shadows</span><span class="chip">transforms</span><span class="chip">filters</span><span class="chip">clip-path</span><span class="chip">masks</span></div></div>
      <div class="right"><div class="app glass" style="{fade_up(app_p, 60, 14)}">
        <div class="side">{"".join(f'<div class="it{" on" if k == 1 else ""}" style="width:{w}%;opacity:{f(seg(t, .6 + k * .06, .8))}"></div>' for k, w in enumerate([70, 85, 60, 75, 50, 66]))}</div>
        <div class="main"><div class="hdr"><span class="t">Operations</span><span class="av">{"".join(f'<i style="background:{c}"></i>' for c in avc)}</span></div>
          <div class="grid">{kpis}
            <div class="kpi wide" style="{card(3)}"><div class="l">Throughput · 10 weeks</div><div class="bars">{bars}</div></div>
            <div class="kpi tall" style="{card(4)}"><div class="l">Pipeline</div>{prs}{tog}</div>
          </div></div>
      </div><div class="stk" style="opacity:{f(stk_p)};transform:rotate({f(lerp(-24, -6, stk_p), 2)}deg) scale({f(lerp(1.6, 1, stk_p))})">PURE CSS</div></div>"""
    return css, body, ""

def s_charts(t, d):
    css = """
    .cg{position:absolute;left:0;top:20px;width:960px;display:grid;grid-template-columns:1fr 1fr;gap:22px}
    .cc{padding:22px 24px 18px}
    .cc .l{font:400 15px "Source Code Pro",monospace;letter-spacing:.14em;text-transform:uppercase;color:#8C8FC8;margin-bottom:10px}
    .cc canvas{display:block}
    """
    e = ease_in_out((t - 0.8) / 1.8)
    cards = ""
    titles = ["Bar · grouped", "Line · tension + fill", "Doughnut", "Bar · horizontal, stacked"]
    for i, ttl in enumerate(titles):
        cards += f'<div class="cc glass" style="{fade_up(seg(t, .35 + i * .12, .9), 40, 8)}"><div class="l">{ttl}</div><canvas id="c{i}" width="420" height="300" style="width:420px;height:300px"></canvas></div>'
    body = f"""<div class="left">{eyebrow(4, "Charts", t)}
      <h1>{words("Charts, drawn / without Chart.js.", t, 0.15)}</h1>
      <p class="lede" style="{fade_up(seg(t, .8, 1))}">Pages that load Chart.js are drawn by Folio's own chart bridge, with layout matched to Chart.js: bar, line, pie and doughnut, stacking, legends and titles.</p></div>
      <div class="right"><div class="cg">{cards}</div></div>"""
    scripts = CHART_JS + f"""<script>
    var E={f(e, 4)};
    function s(a){{return a.map(function(v){{return Math.round(v*E)}})}}
    var tick={{color:'#8C8FC8',font:{{size:13}}}}, grid={{color:'rgba(160,160,255,0.12)'}};
    var base={{animation:false,responsive:false,plugins:{{legend:{{labels:{{color:'#C9C8F0',boxWidth:14,font:{{size:15}}}}}}}}}};
    function o(extra){{var r=JSON.parse(JSON.stringify(base));for(var k in extra)r[k]=extra[k];return r}}
    new Chart(document.getElementById('c0'),{{type:'bar',data:{{labels:['Q1','Q2','Q3','Q4'],datasets:[
      {{label:'2025',data:s([42,55,61,70]),backgroundColor:'#5B5BF0'}},{{label:'2026',data:s([51,63,74,88]),backgroundColor:'#A9A5FF'}}]}},
      options:o({{scales:{{x:{{ticks:tick,grid:grid}},y:{{min:0,max:100,ticks:tick,grid:grid}}}}}})}});
    new Chart(document.getElementById('c1'),{{type:'line',data:{{labels:['Mon','Tue','Wed','Thu','Fri','Sat','Sun'],datasets:[
      {{label:'Requests',data:s([30,48,41,66,58,79,92]),borderColor:'#7FD4FF',backgroundColor:'rgba(127,212,255,0.18)',fill:true,tension:0.4}},
      {{label:'Errors',data:s([12,9,14,8,10,6,5]),borderColor:'#FFC98B',borderDash:[6,5],tension:0.4}}]}},
      options:o({{scales:{{x:{{ticks:tick,grid:grid}},y:{{min:0,max:100,ticks:tick,grid:grid}}}}}})}});
    new Chart(document.getElementById('c2'),{{type:'doughnut',data:{{labels:['Direct','Search','Partners','Social','rest'],datasets:[
      {{data:[38*E,27*E,21*E,14*E,100*(1-E)+0.0001],backgroundColor:['#5B5BF0','#A9A5FF','#7FD4FF','#7EE0B5','rgba(255,255,255,0.06)'],borderColor:'#16173A',borderWidth:3}}]}},
      options:o({{plugins:{{legend:{{display:false}}}}}})}});
    new Chart(document.getElementById('c3'),{{type:'bar',data:{{labels:['North','South','East','West'],datasets:[
      {{label:'Online',data:s([48,36,61,42]),backgroundColor:'#8F8BFF'}},{{label:'Retail',data:s([22,30,18,27]),backgroundColor:'#7EE0B5'}}]}},
      options:o({{indexAxis:'y',scales:{{x:{{stacked:true,min:0,max:100,ticks:tick,grid:grid}},y:{{stacked:true,ticks:tick,grid:grid}}}}}})}});
    </script>"""
    return css, body, scripts

DIAGRAM_SRC = """flowchart TD
  A[Request] --> B{Cached?}
  B -->|yes| C[Serve]
  B -->|no| D[Render]
  D --> E[Store]
  E --> C"""
SEQ_SRC = """sequenceDiagram
  App->>Folio: LoadHtml(html)
  Folio->>Sandbox: run scripts
  Sandbox-->>Folio: DOM updates
  Folio-->>App: painted frame"""

def hl_mermaid(src):
    out = []
    for line in src.split("\n"):
        e = html.escape(line)
        e = re.sub(r"^(\s*)(flowchart|classDef|class)\b", r'\1<span class="k">\2</span>', e)
        e = re.sub(r"(\[[^\]]*\]|\{[^}]*\})", r'<span class="s">\1</span>', e)
        e = re.sub(r"(\|[^|]*\|)", r'<span class="n">\1</span>', e)
        e = e.replace("--&gt;", '<span class="f">--&gt;</span>')
        out.append(e)
    return "\n".join(out)

def s_diagrams(t, d):
    css = """
    .src{position:absolute;left:0;top:20px;width:530px;height:330px}
    .src .code{padding:20px 28px;font-size:20px}
    .out{position:absolute;left:560px;top:20px;width:380px;height:740px;padding:26px 30px;overflow:hidden}
    .out .dia svg{width:auto;height:auto;margin:0 auto}
    .seq{position:absolute;left:0;top:380px;width:530px;height:380px;padding:26px 20px;overflow:hidden}
    .seq .dia svg{width:auto;height:auto}
    .seq .l{font:400 15px "Source Code Pro",monospace;letter-spacing:.14em;text-transform:uppercase;color:#8C8FC8}
    .folio-diagram-node{fill:#25246A;stroke:#A9A5FF;stroke-width:2}
    .folio-diagram-participant{fill:#F2F2FF;font-weight:700}
    .folio-diagram-lifeline{stroke:rgba(169,165,255,.45)}
    .out .dia{margin-top:30px}
    .out .l,.src .l2{font:400 15px "Source Code Pro",monospace;letter-spacing:.14em;text-transform:uppercase;color:#8C8FC8}
    .dia{margin-top:14px}
    .dia pre{margin:0;font:inherit;color:#F2F2FF}
    .dia svg{display:block}
    .folio-diagram-edge{stroke:#A9A5FF;stroke-width:2.5}
    .folio-diagram-label{fill:#F2F2FF;font-weight:700}
    .folio-diagram-edge-label{fill:#1E1B3A}
    .folio-diagram-edge-label-bg{fill:#FFC98B}
    #arrow path{fill:#A9A5FF}
    .arrowx{position:absolute;left:560px;top:200px;font:400 60px "Source Serif 4";color:#A9A5FF}
    """
    shown, typing = typed(DIAGRAM_SRC, t, 0.5, 70)
    src_html = hl_mermaid(shown) + ('<span class="caret"></span>' if typing or int(t * 2) % 2 == 0 else "")
    done_t = 0.5 + len(DIAGRAM_SRC) / 70
    op = seg(t, done_t - 0.15, 1.0)
    body = f"""<div class="left">{eyebrow(5, "Diagrams", t)}
      <h1>{words("Diagrams / from plain text.", t, 0.15)}</h1>
      <p class="lede" style="{fade_up(seg(t, .8, 1))}">Mermaid-style flowcharts, sequence, class, state, ER, timeline and Gantt diagrams, laid out by Folio.Diagrams with orthogonal edge routing.</p></div>
      <div class="right">
        <div class="src glass" style="{fade_up(seg(t, .3, .9), 40, 8)}"><div class="winbar"><i></i><i></i><i></i><span>pipeline.mmd</span></div><div class="code">{src_html}</div></div>
        <div class="out glass" style="opacity:{f(op)};transform:translateY({f((1 - op) * 60, 1)}px) scale({f(lerp(.94, 1, op))});filter:blur({f((1 - op) * 14, 2)}px)"><div class="l">Rendered · flowchart</div>
          <div class="dia"><pre class="mermaid">{html.escape(DIAGRAM_SRC)}</pre></div></div>
        <div class="seq glass" style="{fade_up(seg(t, done_t + .35, 1.0), 50, 12)}"><div class="l">Rendered · sequence</div>
          <div class="dia"><pre class="mermaid">{html.escape(SEQ_SRC)}</pre></div></div>
      </div>"""
    return css, body, MERMAID_JS + "<script>mermaid.run();</script>"

def s_canvas(t, d, g):
    css = """
    .cv{position:absolute;left:0;top:20px;width:560px;height:740px;overflow:hidden}
    .cv canvas{display:block}
    .sv{position:absolute;left:590px;top:20px;width:370px;height:740px;padding:24px}
    .cap{position:absolute;left:24px;bottom:20px;font:400 15px "Source Code Pro",monospace;letter-spacing:.14em;text-transform:uppercase;color:#8C8FC8}
    """
    p = seg(t, 0.3, 1.0)
    reveal = ease_in_out((t - 0.5) / 2.4)
    # SVG gauges
    gauges = ""
    vals = [(0.86, "#8F8BFF", 110), (0.64, "#7FD4FF", 84), (0.42, "#7EE0B5", 58)]
    for v, col, r in vals:
        c = 2 * math.pi * r
        dash = c * v * reveal
        gauges += (f'<circle cx="161" cy="170" r="{r}" fill="none" stroke="rgba(255,255,255,.08)" stroke-width="16"/>'
                   f'<circle cx="161" cy="170" r="{r}" fill="none" stroke="{col}" stroke-width="16" stroke-linecap="round" '
                   f'stroke-dasharray="{f(dash, 2)} {f(c, 2)}" transform="rotate(-90 161 170)"/>')
    rot = g * 40
    star = []
    for k in range(10):
        a = math.pi * k / 5 + math.radians(rot * .5)
        rr = 64 if k % 2 == 0 else 28
        star.append(f"{f(161 + rr * math.cos(a), 1)},{f(520 + rr * math.sin(a), 1)}")
    svg = f"""<svg width="322" height="700" viewBox="0 0 322 700">
      <defs><linearGradient id="sg" x1="0" y1="0" x2="1" y2="1"><stop offset="0" stop-color="#FFC98B"/><stop offset="1" stop-color="#B39CFF"/></linearGradient></defs>
      {gauges}
      <text x="161" y="182" text-anchor="middle" font-family="Source Sans 3" font-weight="700" font-size="40" fill="#F2F2FF">{int(86 * reveal)}%</text>
      <circle cx="161" cy="520" r="104" fill="none" stroke="rgba(169,165,255,.45)" stroke-width="2" stroke-dasharray="4 10" transform="rotate({f(-rot, 2)} 161 520)"/>
      <polygon points="{' '.join(star)}" fill="url(#sg)"/>
    </svg>"""
    body = f"""<div class="left">{eyebrow(6, "Canvas &amp; SVG", t)}
      <h1>{words("Pixels and / vectors, both.", t, 0.15)}</h1>
      <p class="lede" style="{fade_up(seg(t, .8, 1))}">A full Canvas 2D context for generative and data-driven drawing, and SVG with gradients, dashes and transforms.</p></div>
      <div class="right">
        <div class="cv glass" style="{fade_up(p, 40, 10)}"><canvas id="cv" width="560" height="740"></canvas><div class="cap">canvas 2d</div></div>
        <div class="sv glass" style="{fade_up(seg(t, .45, 1.0), 40, 10)}">{svg}<div class="cap">svg</div></div>
      </div>"""
    script = f"""<script>
    var G={f(g, 4)}, R={f(reveal, 4)};
    var c=document.getElementById('cv'), x=c.getContext('2d');
    x.clearRect(0,0,560,740);
    x.globalCompositeOperation='lighter';
    var cx=280, cy=370;
    for(var i=0;i<46;i++){{
      var k=i/46, a=G*0.35+k*Math.PI*2;
      x.beginPath();
      for(var s=0;s<=220;s++){{
        var u=s/220*Math.PI*2;
        var r=(120+90*Math.sin(3*u+G*0.8+k*6))*R;
        var px=cx+Math.cos(u+a)*r*1.05, py=cy+Math.sin(u*2+a)*r*0.95;
        if(s==0)x.moveTo(px,py);else x.lineTo(px,py);
      }}
      var h=235+k*90;
      x.strokeStyle='hsla('+h+',90%,68%,0.22)';
      x.lineWidth=1.6;
      x.stroke();
    }}
    x.globalCompositeOperation='source-over';
    for(var j=0;j<70;j++){{
      var q=j/70, aa=q*Math.PI*2+G*0.6, rr=(250+18*Math.sin(G*2+j))*R;
      x.fillStyle='rgba(255,255,255,'+(0.25+0.5*q)+')';
      x.beginPath();x.arc(cx+Math.cos(aa)*rr*0.9,cy+Math.sin(aa)*rr*1.2,1.5+2*q,0,Math.PI*2);x.fill();
    }}
    </script>"""
    return css, body, script

REACT_CODE = """<span class="k">function</span> <span class="f">Radial</span>({ data }) {
  <span class="k">const</span> r = d3.<span class="f">scaleRadial</span>()
    .domain([<span class="n">0</span>, <span class="n">1</span>])
    .range([<span class="n">92</span>, <span class="n">250</span>]);
  <span class="k">return</span> data.<span class="f">map</span>((d, i) =&gt;
    &lt;<span class="s">path</span> key={i}
      d={<span class="f">sector</span>(i, r(d.v))} /&gt;);
}"""

def s_react(t, d, g):
    css = """
    .rc{position:absolute;left:0;top:20px;width:560px;height:740px;overflow:hidden}
    .rc svg{display:block}
    .cd{position:absolute;left:590px;top:20px;width:370px;height:740px;padding:0}
    .cd .code{font-size:16px;padding:18px 22px;line-height:1.7}
    .cap{position:absolute;left:24px;bottom:20px;font:400 15px "Source Code Pro",monospace;letter-spacing:.14em;text-transform:uppercase;color:#8C8FC8}
    .libs{position:absolute;left:22px;right:22px;bottom:64px}
    .lib{display:flex;justify-content:space-between;align-items:center;padding:11px 0;border-top:1px solid rgba(160,160,255,.13);font-size:19px}
    .lib .vv{font:400 15px "Source Code Pro",monospace;color:#8C8FC8}
    .ok{display:inline-block;width:9px;height:9px;border-radius:50%;background:#7EE0B5;margin-right:12px}
    """
    p = seg(t, .3, 1.0)
    E = ease_in_out((t - 0.6) / 2.0)
    libs = [("React", "18.3.1"), ("D3", "7.9.0"), ("Babel", "7.26.4"), ("Twind", "0.16.19"), ("Phaser", "3.90.0")]
    lh = "".join(f'<div class="lib" style="{fade_up(seg(t, 1.0 + i * .1, .8), 16, 4)}"><span><span class="ok"></span>{n}</span><span class="vv">{v}</span></div>' for i, (n, v) in enumerate(libs))
    body = f"""<div class="left">{eyebrow(7, "Scripting", t)}
      <h1>{words("Real JavaScript, / sandboxed.", t, 0.15)}</h1>
      <p class="lede" style="{fade_up(seg(t, .8, 1))}">Folio's own JavaScript engine runs page scripts in a separate process with strict limits. This scene is a React component drawing with D3.</p></div>
      <div class="right">
        <div class="rc glass" style="{fade_up(p, 40, 10)}"><div id="root"></div><div class="cap">react + d3 · live</div></div>
        <div class="cd glass" style="{fade_up(seg(t, .45, 1.0), 40, 10)}"><div class="winbar"><i></i><i></i><i></i><span>Radial.jsx</span></div><div class="code">{REACT_CODE}</div>
          <div class="libs"><div style="font:400 14px 'Source Code Pro',monospace;letter-spacing:.14em;color:#8C8FC8;margin-bottom:8px">TESTED LIBRARIES</div>{lh}</div></div>
      </div>"""
    script = REACT_JS + f"""<script>
    var E={f(E, 4)}, G={f(g, 4)};
    var h=React.createElement;
    var N=36, data=d3.range(N).map(function(i){{return {{i:i,v:0.35+0.65*Math.abs(Math.sin(i*0.55+1.1)*Math.cos(i*0.21))}};}});
    var step=2*Math.PI/N, bw=step*0.78; function angle(i){{return i*step+step*0.11;}} angle.bandwidth=function(){{return bw;}};
    var r=d3.scaleRadial().domain([0,1]).range([92,250]);
    function col(i){{var k=i/N, h=k<0.5?245-k*2*50:195+(k-0.5)*2*65; return 'hsl('+h.toFixed(1)+',88%,'+(68+6*Math.sin(k*6.283)).toFixed(1)+'%)';}}
    function pt(a,rr){{return (rr*Math.sin(a)).toFixed(2)+','+(-rr*Math.cos(a)).toFixed(2);}}
    function sector(i,ro){{var a0=angle(i),a1=a0+angle.bandwidth(),ri=92;ro=Math.max(ri+0.5,ro);
      return 'M'+pt(a0,ri)+'L'+pt(a0,ro)+'A'+ro+','+ro+' 0 0,1 '+pt(a1,ro)+'L'+pt(a1,ri)+'A'+ri+','+ri+' 0 0,0 '+pt(a0,ri)+'Z';}}
    function arc(d){{return sector(d.i,r(d.v*E));}}
    var total=Math.round(d3.sum(data,function(d){{return d.v;}})*1000*E);
    function Radial(props){{
      return h('svg',{{width:560,height:680,viewBox:'-280 -330 560 680'}},
        h('g',{{transform:'rotate('+(G*6).toFixed(2)+')'}},
          props.data.map(function(d){{return h('path',{{key:d.i,d:arc(d),fill:col(d.i)}});}})),
        h('circle',{{r:80,fill:'rgba(10,11,40,0.85)',stroke:'rgba(169,165,255,0.35)'}}),
        h('text',{{y:4,textAnchor:'middle',fill:'#F2F2FF',fontSize:38,fontWeight:700,fontFamily:'Source Sans 3'}},String(total).replace(/\\B(?=(\\d{{3}})+(?!\\d))/g,',')),
        h('text',{{y:32,textAnchor:'middle',fill:'#8C8FC8',fontSize:14,fontFamily:'Source Code Pro',letterSpacing:2}},'EVENTS'));
    }}
    ReactDOM.createRoot(document.getElementById('root')).render(h(Radial,{{data:data}}));
    </script>"""
    return css, body, script

HERO_HTML = open(os.path.join(ROOT, "docs", "assets", "folio-hero.html"), encoding="utf-8").read()

def hero_parts():
    css = re.search(r"<style>(.*?)</style>", HERO_HTML, re.S).group(1)
    body = re.search(r'(<div class="page">.*?)\n<script', HERO_HTML, re.S).group(1)
    script = re.findall(r"<script>(.*?)</script>", HERO_HTML, re.S)[0]
    out = []
    for m in re.finditer(r"([^{}]+)\{([^{}]*)\}", css):
        sels, decl = m.group(1).strip(), m.group(2)
        new = []
        for s in sels.split(","):
            s = s.strip()
            if s == "*": new.append(".hero *")
            elif s == "body": new.append(".hero")
            elif s.startswith("#arrow"): new.append(".hero " + s)
            else: new.append(".hero " + s)
        out.append(",".join(new) + "{" + decl + "}")
    return "\n".join(out), body, script

HERO_CSS, HERO_BODY, HERO_SCRIPT = hero_parts()

def s_report(t, d):
    css = """
    .cs{position:absolute;left:0;top:10px;width:600px}
    .cs .code{font-size:19px;padding:16px 26px 24px}
    .shot{position:absolute;left:250px;top:285px;width:690px;height:520px;overflow:hidden;border-radius:18px;box-shadow:0 40px 100px rgba(0,0,0,.6),0 0 0 1px rgba(255,255,255,.14)}
    .hero{width:1200px;transform-origin:0 0;background:#F4F4FB;color:#1E1B3A;font:17px/1.55 "Source Sans 3",sans-serif;padding:1px 0}
    .file{position:absolute;left:250px;top:826px;font:400 17px "Source Code Pro",monospace;color:#8C8FC8;letter-spacing:.06em}
    .file b{color:#7EE0B5;font-weight:400}
    """ + HERO_CSS
    code_src = ('<span class="k">using</span> Folio.Rendering;\n\n'
                '<span class="k">byte</span>[] png = HeadlessRenderer\n'
                '    .<span class="f">RenderPng</span>(html, width: <span class="n">1200</span>);\n'
                'File.<span class="f">WriteAllBytes</span>(<span class="s">"report.png"</span>, png);')
    plain_len = len(re.sub(r"<[^>]+>", "", code_src))
    n = int(clamp((t - 0.5) * 70, 0, plain_len))
    # type through the visible characters while keeping tags intact
    vis, out, count_ = 0, [], 0
    for tok in re.split(r"(<[^>]+>)", code_src):
        if tok.startswith("<"):
            out.append(tok); continue
        take = tok[:max(0, n - vis)]
        out.append(take); vis += len(tok)
    shown = "".join(out)
    typing = n < plain_len
    caret = '<span class="caret"></span>' if typing or int(t * 2) % 2 == 0 else ""
    done = 0.5 + plain_len / 70
    sp = seg(t, done - .2, 1.1)
    pan = ease_in_out((t - done - .3) / (d - done - .9))
    scale = 690 / 1200
    ty = -pan * (1107 * scale - 520)
    body = f"""<div class="left">{eyebrow(8, "Headless", t)}
      <h1>{words("HTML in, / PNG out.", t, 0.15)}</h1>
      <p class="lede" style="{fade_up(seg(t, .8, 1))}">One call renders a page to an image, with no external rendering libraries. Static rendering runs on Windows and Linux.</p></div>
      <div class="right">
        <div class="cs glass" style="{fade_up(seg(t, .3, .9), 40, 8)}"><div class="winbar"><i></i><i></i><i></i><span>Program.cs</span></div><div class="code">{shown}{caret}</div></div>
        <div class="shot" style="{fade_up(sp, 80, 18)}"><div class="hero" style="transform:translateY({f(ty, 1)}px) scale({f(scale, 4)})">{HERO_BODY}</div></div>
        <div class="file" style="{fade_up(seg(t, done + .4, .8), 12, 0)}"><b>✓</b> report.png · 1200 × 1107 · rendered in ~40 ms</div>
      </div>"""
    return css, body, CHART_JS + MERMAID_JS + "<script>" + HERO_SCRIPT + "</script>"

def icon(kind):
    s = 'fill="none" stroke="#C9C4FF" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round"'
    if kind == "shield":
        return f'<svg width="56" height="56" viewBox="0 0 24 24"><path {s} d="M12 3l7 3v5c0 4.5-3 8.3-7 10-4-1.7-7-5.5-7-10V6z"/><path {s} d="M9 12l2 2 4-4"/></svg>'
    if kind == "net":
        return f'<svg width="56" height="56" viewBox="0 0 24 24"><circle {s} cx="12" cy="12" r="9"/><path {s} d="M3 12h18M12 3c2.5 2.6 3.8 5.6 3.8 9s-1.3 6.4-3.8 9c-2.5-2.6-3.8-5.6-3.8-9S9.5 5.6 12 3z"/><path {s} d="M5 5l14 14"/></svg>'
    return f'<svg width="56" height="56" viewBox="0 0 24 24"><rect {s} x="3" y="4" width="18" height="16" rx="3"/><path {s} d="M3 9h18M7 13h4M7 16h7"/></svg>'

def s_safe(t, d):
    css = """
    .pil{position:absolute;top:580px;width:520px;padding:38px 40px 40px}
    .pil h3{font:700 36px "Source Serif 4",serif;margin:22px 0 10px}
    .pil p{margin:0;font-size:24px;color:#A6A8D6}
    .ctr{position:absolute;left:120px;top:250px;width:1680px}
    .ctr h1{font-size:96px}
    .ico{width:84px;height:84px;border-radius:22px;background:rgba(108,108,255,.14);border:1px solid rgba(169,165,255,.3);display:flex;align-items:center;justify-content:center}
    """
    pills = [("shield", "Sandboxed scripts", "Page scripts run in a separate process with strict time and memory limits."),
             ("net", "No network by default", "A page reaches nothing unless the host grants it: network, media, camera, microphone."),
             ("box", "Not a browser", "No address bar, profiles, extensions or navigation. Just the page you hand it.")]
    ph = ""
    for i, (ic, h3, p) in enumerate(pills):
        ph += (f'<div class="pil glass" style="left:{120 + i * 570}px;{fade_up(seg(t, .7 + i * .16, 1.0), 50, 10)}">'
               f'<div class="ico">{icon(ic)}</div><h3>{h3}</h3><p>{p}</p></div>')
    body = f"""<div class="ctr">{eyebrow(9, "Security", t)}<h1>{words("Safe <em>by</em> <em>default.</em>", t, 0.15)}</h1></div>{ph}"""
    return css, body, ""

def s_perf(t, d):
    css = """
    .ctr{position:absolute;left:120px;top:200px;width:1680px}
    .ctr h1{font-size:96px}
    .stats{position:absolute;left:120px;top:520px;width:1680px;display:grid;grid-template-columns:repeat(4,1fr);gap:24px}
    .stat{padding:34px 34px 30px}
    .stat .v{font:700 96px/1 "Source Sans 3";letter-spacing:-.02em}
    .stat .v small{font-size:36px;color:#A9A5FF;margin-left:6px;letter-spacing:0}
    .stat .l{font-size:23px;color:#A6A8D6;margin-top:14px}
    .stat .bar{height:4px;border-radius:2px;background:rgba(255,255,255,.08);margin-top:22px}
    .stat .bar i{display:block;height:4px;border-radius:2px;background:#7EE0B5}
    .fn{position:absolute;left:120px;top:880px;font:400 17px "Source Code Pro",monospace;color:#6E70A8;letter-spacing:.04em}
    """
    stats = [(25, 0, "ms", "script start-up, typical page", 25 / 50),
             (60, 0, "MiB", "memory for a scripted page", 60 / 80),
             (37, 0, "ms", "first paint, headless", 37 / 50),
             (1.6, 1, "ms", "per scroll frame", 1.6 / 8)]
    sh = ""
    for i, (v, dec, unit, lab, frac) in enumerate(stats):
        st = .6 + i * .14
        sh += (f'<div class="stat glass" style="{fade_up(seg(t, st, .9), 50, 10)}"><div class="v">{"~" if i < 2 else ""}{count(t, st, 1.6, v, dec)}<small>{unit}</small></div>'
               f'<div class="l">{lab}</div><div class="bar"><i style="width:{f(100 * frac * ease_in_out((t - st - .2) / 1.6), 1)}%"></i></div></div>')
    body = f"""<div class="ctr">{eyebrow(10, "Footprint", t)}<h1>{words("Light enough to <em>embed.</em>", t, 0.15)}</h1></div>
      <div class="stats">{sh}</div>
      <div class="fn" style="{fade_up(seg(t, 1.6, 1), 10, 0)}">Medians from the 1.0 measurements record · Ryzen 7 5800X, Windows 11, .NET 10 JIT · bars show share of each budget</div>"""
    return css, body, ""

def s_outro(t, d):
    css = """
    .center{position:absolute;left:0;top:0;width:1920px;height:1080px;display:flex;flex-direction:column;align-items:center;justify-content:center}
    .logo{width:168px;height:168px;border-radius:42px;overflow:hidden;box-shadow:0 30px 90px rgba(73,70,229,.55),0 0 0 1px rgba(255,255,255,.2)}
    .logo img{display:block;width:168px;height:168px}
    .word{font:700 120px/1 "Source Serif 4",serif;letter-spacing:-.03em;margin-top:40px}
    .tag{font-size:34px;color:#C9C8F0;margin-top:22px}
    .url{margin-top:52px;font:400 26px "Source Code Pro",monospace;color:#F2F2FF;padding:16px 30px;border-radius:999px;border:1px solid rgba(169,165,255,.4);background:rgba(108,108,255,.12)}
    .meta{margin-top:28px;font:400 17px "Source Code Pro",monospace;letter-spacing:.2em;text-transform:uppercase;color:#8C8FC8}
    """
    lp = seg(t, .1, 1.3)
    body = f"""<div class="center">
      <div class="logo" style="opacity:{f(lp)};transform:scale({f(lerp(.85, 1, lp))});filter:blur({f((1 - lp) * 16, 2)}px)"><img src="{LOGO}"></div>
      <div class="word">{words("Folio 1.0", t, .45, .1, 1.0)}</div>
      <div class="tag" style="{fade_up(seg(t, 1.0, 1))}">Render the web, without the browser.</div>
      <div class="url" style="{fade_up(seg(t, 1.35, 1), 20, 6)}">github.com/Yuuzulight/Folio</div>
      <div class="meta" style="{fade_up(seg(t, 1.6, 1), 12, 0)}">.NET 10 &nbsp;·&nbsp; Apache-2.0 &nbsp;·&nbsp; WinForms + headless</div>
    </div>"""
    return css, body, ""

SCENES = [
    ("Folio", 5.0, s_intro, False),
    ("Overview", 4.2, s_statement, False),
    ("Typography", 5.4, s_type, False),
    ("Layout", 5.8, s_layout, False),
    ("Charts", 5.8, s_charts, False),
    ("Diagrams", 6.2, s_diagrams, False),
    ("Canvas & SVG", 5.6, s_canvas, True),
    ("Scripting", 5.8, s_react, True),
    ("Headless", 6.6, s_report, False),
    ("Security", 5.2, s_safe, False),
    ("Footprint", 5.6, s_perf, False),
    ("Folio", 5.4, s_outro, False),
]
OUT_DUR = 0.55   # exit animation at the end of each scene
IN_LAG = 0.0

def frame_html(i):
    g = i / FPS
    total = sum(s[1] for s in SCENES)
    acc = 0.0
    for si, (label, dur, fn, wants_g) in enumerate(SCENES):
        if g < acc + dur or si == len(SCENES) - 1:
            break
        acc += dur
    t = g - acc
    css, body, scripts = fn(t, dur, g) if wants_g else fn(t, dur)
    # exit: everything in the scene lifts, softens and fades; the background keeps flowing
    last = si == len(SCENES) - 1
    if last:
        q = ease_in((t - (dur - 1.1)) / 1.1)
        out_style = f"opacity:{f(1 - q)};" if q > 0 else ""
    else:
        q = ease_in((t - (dur - OUT_DUR)) / OUT_DUR)
        out_style = (f"opacity:{f(1 - q)};transform:translateY({f(-q * 40, 1)}px);filter:blur({f(q * 10, 2)}px);" if q > 0.001 else "")
    # slow camera push across the scene
    z = 1 + 0.025 * ease_in_out(t / dur)
    cam = f"transform:scale({f(z, 4)});transform-origin:50% 50%;"
    # chrome visible from scene 2 to before the outro
    ca = 1.0
    if si == 0: ca = seg(t, dur - .6, .6)
    if last: ca = 1 - seg(t, 0, .5)
    # final fade to black-ish at the very end
    end_fade = ""
    if last:
        k = ease_in((t - (dur - .7)) / .7)
        if k > 0: end_fade = f'<div style="position:absolute;left:0;top:0;width:1920px;height:1080px;background:#05061A;opacity:{f(k)}"></div>'
    n_content = len(SCENES) - 2
    idx = clamp(si, 1, n_content)
    return f"""<!doctype html><html><head><meta charset="utf-8"><style>{CSS}{css}</style></head><body>
{background(g)}
<div class="cam" style="{cam}"><div class="scene" style="{out_style}">{body}</div></div>
{chrome(g, total, int(idx), n_content, label, ca if 0 < si < len(SCENES) - 1 or si == 0 else ca)}
{end_fade}
{scripts}
</body></html>"""

def main():
    out = sys.argv[1]
    os.makedirs(out, exist_ok=True)
    total = sum(s[1] for s in SCENES)
    n = int(round(total * FPS))
    only = None; step = 1; frames = None
    if "--only" in sys.argv:
        only = int(sys.argv[sys.argv.index("--only") + 1])
    if "--step" in sys.argv:
        step = int(sys.argv[sys.argv.index("--step") + 1])
    if "--frames" in sys.argv:
        frames = [int(x) for x in sys.argv[sys.argv.index("--frames") + 1].split(",")]
    starts = []; acc = 0
    for s in SCENES:
        starts.append(acc); acc += s[1]
    todo = range(0, n, step)
    if only is not None:
        a = int(starts[only] * FPS); b = int((starts[only] + SCENES[only][1]) * FPS)
        todo = range(a, b, step)
    if frames:
        todo = frames
    for i in todo:
        with open(os.path.join(out, f"f{i:05d}.html"), "w") as fh:
            fh.write(frame_html(i))
    print(f"{len(list(todo))} frames of {n} ({total:.1f}s)")

if __name__ == "__main__":
    main()
