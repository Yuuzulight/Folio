"""Serial CDP comparison. See README for methodology."""
import argparse
import hashlib
import http.server
import io
import json
import os
import platform
import re
import statistics
import subprocess
import tempfile
import threading
import time
from importlib.metadata import version
from pathlib import Path

import psutil
from PIL import Image
from playwright.sync_api import sync_playwright

fixtures = {
    "static-article": ("<article><h1>Field notes</h1>" + "<p>Clouds above the valley.</p>" * 16 + "</article>",
                       "() => document.querySelector('h1').textContent + ':' + document.querySelectorAll('p').length", "Field notes:16"),
    "js-dom-compute": ("""<h1>Checksum</h1><div id="out"></div><script>
        var total = 0;
        for (var i = 1; i <= 2000; i++) { total += i; }
        document.getElementById('out').textContent = String(total);
        </script>""", "() => document.getElementById('out').textContent", "2001000"),
    "dashboard-layout": ("""<style>section{display:flex;width:900px}div{width:180px;height:80px;
        background:#afd8e9;margin:6px;padding:8px}</style><h1>Dashboard</h1>""" +
        "".join("<section>" + "".join(f"<div>Metric {4*i+j}</div>" for j in range(4)) + "</section>" for i in range(5)),
        "() => document.querySelectorAll('div').length + ':' + document.querySelectorAll('div')[19].textContent", "20:Metric 19"),
    "input": ("<input id='field' style='width:200px;height:40px'><h1>Hello</h1>",
              "() => document.querySelector('h1').textContent", "Hello"),
}


class Handler(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        if self.path[1:] not in fixtures:
            self.send_error(404)
            return
        if self.path == "/input" and (self.headers.get("X-Bench") != "smoke" or
                                      self.headers.get("Cookie") != "proof=present"):
            self.send_error(400)
            return
        body = ("<!doctype html><html><head><title>Bench</title></head><body>" +
                fixtures[self.path[1:]][0] + "</body></html>").encode()
        self.send_response(200)
        self.send_header("Content-Type", "text/html")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, *args):
        pass


class Monitor:
    def __init__(self, pid):
        self.root = psutil.Process(pid)
        self.cpu = {}
        self.peak = self.samples = 0
        self.stop = threading.Event()

    def sample(self):
        while True:
            rss = 0
            for proc in [self.root, *self.root.children(recursive=True)]:
                try:
                    with proc.oneshot():
                        t = proc.cpu_times()
                        self.cpu[proc.pid] = t.user + t.system
                        rss += proc.memory_info().rss
                except psutil.NoSuchProcess:
                    continue
            self.samples += 1
            self.peak = max(self.peak, rss)
            if self.stop.is_set():
                break
            self.stop.wait(.02)


def trial(pw, exe, folio, name, url, capture=None):
    with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as profile:
        flags = ["--remote-debugging-port=0"]
        flags += ["--allow-private-network"] if folio else [
            "--headless=new", "--disable-gpu", "--disable-webgl", "--disable-webgpu",
            "--no-first-run", "--no-default-browser-check", "--disable-background-networking",
            "--user-data-dir=" + profile, "--no-startup-window"]
        start = time.perf_counter()
        proc = subprocess.Popen([exe, *flags], stderr=subprocess.PIPE, env=dict(os.environ, FOLIO_GPU_WORKER="0"))
        watchdog = threading.Timer(45, proc.kill)
        watchdog.start()
        monitor = Monitor(proc.pid)
        thread = threading.Thread(target=monitor.sample, daemon=True)
        thread.start()
        try:
            for line in proc.stderr:
                match = re.search(rb"DevTools listening on (ws://127.0.0.1:\S+)", line)
                if match:
                    break
            else:
                raise RuntimeError("No DevTools endpoint")
            browser = pw.chromium.connect_over_cdp(match[1].decode(), timeout=10000)
            assert not any(c.pages for c in browser.contexts), "Unexpected startup page"
            page = browser.new_page(viewport={"width": 1280, "height": 720})
            page.set_default_timeout(6000)
            if name == "input":
                page.set_extra_http_headers({"X-Bench": "smoke"})
                page.context.add_cookies([{"name": "proof", "value": "present", "url": url}])
            ready = time.perf_counter()
            page.goto(url + name)
            value = page.evaluate(fixtures[name][1])
            evaluated = time.perf_counter()
            data = page.screenshot(type="png")
            captured = time.perf_counter()
            monitor.stop.set()
            thread.join()
            assert value == fixtures[name][2], (name, value)
            image = Image.open(io.BytesIO(data))
            assert image.format == "PNG" and image.size == (1280, 720), image.size
            gray = image.convert("L")
            assert gray.getextrema()[0] < gray.getextrema()[1]
            if name == "dashboard-layout":
                assert dict((color, n) for n, color in image.convert("RGB").getcolors(65536)).get((175, 216, 233), 0) > 10000
            if capture:
                capture.write_bytes(data)
            if name == "input":
                page.mouse.click(30, 20)
                page.keyboard.type("abc")
                typed = page.evaluate("() => document.getElementById('field').value")
                assert typed == "abc", typed
            page.close()
            browser.close()
            return dict(browser_version=browser.version, engine="Folio" if folio else "Chromium", fixture=name, value=value,
                        cold_ms=(ready-start)*1000, nav_eval_ms=(evaluated-ready)*1000,
                        png_ms=(captured-evaluated)*1000, peak_mib=monitor.peak/1048576,
                        cpu_ms=sum(monitor.cpu.values())*1000, samples=monitor.samples,
                        png_sha256=hashlib.sha256(data).hexdigest(), png_bytes=len(data))
        finally:
            watchdog.cancel()
            monitor.stop.set()
            thread.join()
            if proc.poll() is None:
                children = psutil.Process(proc.pid).children(recursive=True)
                proc.kill()
                proc.wait()
                for child in children:
                    try:
                        child.kill()
                    except psutil.NoSuchProcess:
                        pass
                psutil.wait_procs(children, timeout=2)
            proc.stderr.close()


def compare(args, pw, url):
    engines = {"Folio": args.host.resolve(), "Chromium": Path(pw.chromium.executable_path)}
    if args.replay:
        path = Path(__file__).with_name("captures")
        path.mkdir(exist_ok=True)
        recorded = json.loads(path.with_name("results.json").read_text())["rows"]
        for engine, exe in engines.items():
            for name in list(fixtures)[:3]:
                target = path / f"{engine}-{name}.png"
                row = trial(pw, exe, engine == "Folio", name, url, target)
                hashes = {r["png_sha256"] for r in recorded if r["engine"] == engine and r["fixture"] == name}
                assert hashes == {row["png_sha256"]}, target
                print("Verified", target.name)
        return
    sizes = {k: sum(p.stat().st_size for p in exe.parent.rglob("*") if p.is_file())
             for k, exe in engines.items()}
    rows = []
    for i in range(args.runs):
        for index, name in enumerate(list(fixtures)[:3]):
            for engine in list(engines)[::(-1 if (i + index) % 2 else 1)]:
                row = trial(pw, engines[engine], engine == "Folio", name, url)
                rows.append(dict(repetition=i+1, **row))
                print(i+1, engine, name, row["value"], flush=True)
    result = dict(platform=platform.platform(), python=platform.python_version(),
                  packages={k: version(k) for k in ["playwright", "psutil", "Pillow"]},
                  bytes=sizes, rows=rows)
    path = Path(__file__).with_name("results")
    path.with_suffix(".json").write_text(json.dumps(result, indent=2) + "\n")
    table = [f"# Process-cold medians over {args.runs} trials per cell", "",
             "|Engine|Fixture|Distribution MiB|Cold ms|Nav + eval ms|PNG ms|Peak RSS MiB|CPU ms|",
             "|---|---|---:|---:|---:|---:|---:|---:|"]
    for name in list(fixtures)[:3]:
        for engine in engines:
            group = [r for r in rows if r["engine"] == engine and r["fixture"] == name]
            assert len({r["png_sha256"] for r in group}) == 1, (engine, name, "unstable PNG")
            values = [sizes[engine]/1048576] + [statistics.median(r[k] for r in group)
                      for k in ("cold_ms", "nav_eval_ms", "png_ms", "peak_mib", "cpu_ms")]
            table.append(f"|{engine}|{name}|" + "|".join(f"{v:.2f}" for v in values) + "|")
    path.with_suffix(".md").write_text("\n".join(table) + "\n")
    print("\n".join(table))


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("host", type=Path)
    parser.add_argument("--smoke", action="store_true")
    parser.add_argument("--replay", action="store_true")
    parser.add_argument("--runs", type=int, default=4)
    args = parser.parse_args()
    with http.server.HTTPServer(("127.0.0.1", 0), Handler) as server, sync_playwright() as pw:
        threading.Thread(target=server.serve_forever, daemon=True).start()
        url = f"http://127.0.0.1:{server.server_port}/"
        try:
            if args.smoke:
                print(trial(pw, args.host, True, "input", url))
                return
            compare(args, pw, url)
        finally:
            server.shutdown()


if __name__ == "__main__":
    main()
