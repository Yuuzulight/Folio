using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Folio.Scripting.Dom;

namespace Folio.ContentHost;

// One controlling client. HTTP discovery and commands share the same page registry.
internal sealed class CdpServer(string[] origins, bool allowPrivate)
{
    private readonly Dictionary<string, CdpPage> pages = [];
    private readonly Dictionary<string, BrokerMemoryStorage> contexts = new() { ["default"] = new() };
    private readonly SemaphoreSlim gate = new(1);
    private readonly CancellationTokenSource stop = new();
    private readonly string path = "/devtools/browser/" + Guid.NewGuid();
    private readonly Dictionary<string, WebSocket> detachOwners = [];
    private WebSocket? client;
    private bool discover, auto;
    private string endpoint = "";
    private string[] Origins => origins;
    private bool AllowPrivate => allowPrivate;

    public static async Task RunAsync(string[] args)
    {
        const string flag = "--remote-debugging-port=";
        if (!ushort.TryParse(args.Single(a => a.StartsWith(flag, StringComparison.Ordinal))[flag.Length..], out var port)
            || args.Any(a => a != "--allow-private-network" && !a.StartsWith(flag, StringComparison.Ordinal)
                && !a.StartsWith("--allow-origin=", StringComparison.Ordinal)))
            throw new ArgumentException("Expected --remote-debugging-port=0..65535 and optional network permissions.");
        var server = new CdpServer(args.Where(a => a.StartsWith("--allow-origin=", StringComparison.Ordinal))
            .Select(a => a[15..]).ToArray(), args.Contains("--allow-private-network"));
        foreach (var origin in server.Origins) HeadlessContentBroker.ParseAllowedOrigin(origin, server.AllowPrivate);
        using var listener = new HttpListener();
        if (port == 0)
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            port = (ushort)((IPEndPoint)probe.LocalEndpoint).Port;
        }
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        server.endpoint = $"ws://127.0.0.1:{port}";
        Console.Error.WriteLine("DevTools listening on " + server.endpoint + server.path);
        try
        {
            while (!server.stop.IsCancellationRequested)
                _ = server.Handle(await listener.GetContextAsync().WaitAsync(server.stop.Token));
        }
        catch (OperationCanceledException) when (server.stop.IsCancellationRequested) { }
        finally
        {
            await server.gate.WaitAsync();
            foreach (var page in server.pages.Values) await page.DisposeAsync();
            server.gate.Release();
        }
    }

    private async Task Handle(HttpListenerContext http)
    {
        var req = http.Request;
        var res = http.Response;
        var upgraded = false;
        try
        {
            var route = req.Url!.AbsolutePath.TrimEnd('/');
            if (req.Headers["Origin"] != null || req.Headers["Sec-Fetch-Site"] == "cross-site" || req.Headers["Host"] != endpoint[5..])
            {
                res.StatusCode = 403;
                return;
            }
            if (route == path && req.IsWebSocketRequest)
            {
                using var socket = (await http.AcceptWebSocketAsync(null)).WebSocket;
                upgraded = true;
                if (Interlocked.CompareExchange(ref client, socket, null) != null) return;
                try { await Serve(socket); }
                finally
                {
                    await gate.WaitAsync();
                    try
                    {
                        discover = auto = false;
                        foreach (var page in pages.Values) page.Sessions.Clear();
                        foreach (var id in detachOwners.Where(entry => entry.Value == socket).Select(entry => entry.Key).ToArray())
                            await DisposeContext(id);
                    }
                    finally
                    {
                        client = null;
                        gate.Release();
                    }
                    // A completed close handshake is a safe point for immediate reconnect.
                    if (socket.State == WebSocketState.CloseReceived)
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", default);
                }
                return;
            }
            await gate.WaitAsync();
            JsonNode result;
            try
            {
                switch (route)
                {
                    case "/json/version":
                        result = new JsonObject { ["Browser"] = "Folio/1.0", ["Protocol-Version"] = "1.3",
                            ["webSocketDebuggerUrl"] = endpoint + path };
                        break;
                    case "/json":
                    case "/json/list": result = new JsonArray(pages.Values.Select(p => p.Description).ToArray()); break;
                    case "/json/new" when req.HttpMethod is "PUT" or "GET":
                        result = (await Create("default", Uri.UnescapeDataString(req.Url.Query.TrimStart('?')))).Description;
                        break;
                    case string r when r.StartsWith("/json/close/", StringComparison.Ordinal):
                        result = await Close(r[12..]);
                        break;
                    default: res.StatusCode = 404; return;
                }
            }
            finally { gate.Release(); }
            res.ContentType = "application/json";
            await res.OutputStream.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(result, CdpJson.Default.JsonNode));
        }
        catch (Exception e)
        {
            if (!upgraded) res.StatusCode = 400;
            if (e is not WebSocketException) Console.Error.WriteLine(e.Message);
        }
        finally { if (!upgraded) res.Close(); }
    }

    private async Task Serve(WebSocket socket)
    {
        var buffer = new byte[16384];
        while (socket.State == WebSocketState.Open && !stop.IsCancellationRequested)
        {
            using var data = new MemoryStream();
            WebSocketReceiveResult part;
            do
            {
                part = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), default);
                if (part.MessageType == WebSocketMessageType.Close) return;
                if (data.Length + part.Count > 8388608) return;
                data.Write(buffer, 0, part.Count);
            } while (!part.EndOfMessage);
            var msg = JsonNode.Parse(data.ToArray())!;
            var id = msg["id"]!.GetValue<int>();
            var method = msg["method"]!.ToString();
            var sid = (string?)msg["sessionId"];
            await gate.WaitAsync();
            try
            {
                var result = await Dispatch(method, msg["params"]?.AsObject() ?? new(), sid);
                await Send(new JsonObject { ["id"] = id, ["result"] = result, ["sessionId"] = sid });
                if (method == "Browser.close") stop.Cancel();
            }
            catch (Exception ex)
            {
                await Send(new JsonObject { ["id"] = id, ["error"] = new JsonObject { ["code"] = ex is NotSupportedException ? -32601 : -32000,
                    ["message"] = ex.Message }, ["sessionId"] = sid });
            }
            finally { gate.Release(); }
        }
    }

    private Task Send(JsonObject value) => client!.SendAsync(new ArraySegment<byte>(JsonSerializer.SerializeToUtf8Bytes(value, CdpJson.Default.JsonNode)),
        WebSocketMessageType.Text, true, default);

    private Task Event(string method, JsonObject args, string? sessionId = null) =>
        Send(new JsonObject { ["method"] = method, ["params"] = args.Parent == null ? args : args.DeepClone(), ["sessionId"] = sessionId });

    private async Task<CdpPage> Create(string context, string url)
    {
        var page = new CdpPage(context, new HeadlessContentBroker(0, origins, allowPrivate, storage: contexts[context]), Event);
        try { await page.Load(url); }
        catch { await page.DisposeAsync(); throw; }
        pages.Add(page.Id, page);
        if (discover) await Event("Target.targetCreated", new JsonObject { ["targetInfo"] = page.Info });
        if (auto) await Attach(page);
        return page;
    }

    private async Task DisposeContext(string context)
    {
        if (context == "default") throw new ArgumentException("Default context");
        foreach (var item in pages.Values.Where(x => x.Context == context).ToArray()) await Close(item.Id);
        contexts.Remove(context);
        detachOwners.Remove(context);
    }

    private async Task<JsonObject> Attach(CdpPage page, bool automatic = true)
    {
        if (automatic && page.Sessions.ContainsValue(true)) return new JsonObject();
        var sessionId = Guid.NewGuid().ToString("N");
        page.Sessions.Add(sessionId, automatic);
        await Event("Target.attachedToTarget", new JsonObject { ["sessionId"] = sessionId, ["targetInfo"] = page.Info, ["waitingForDebugger"] = false });
        return new JsonObject { ["sessionId"] = sessionId };
    }

    private async Task Detach(CdpPage page, string sessionId)
    {
        page.Sessions.Remove(sessionId);
        await Event("Target.detachedFromTarget", new JsonObject { ["sessionId"] = sessionId, ["targetId"] = page.Id });
    }

    private async Task<JsonObject> Close(string targetId)
    {
        if (!pages.Remove(targetId, out var page)) return new JsonObject { ["success"] = false };
        await page.DisposeAsync();
        foreach (var session in page.Sessions.Keys.ToArray()) await Detach(page, session);
        if (discover) await Event("Target.targetDestroyed", new JsonObject { ["targetId"] = targetId });
        return new JsonObject { ["success"] = true };
    }

    private async Task<JsonObject> Dispatch(string method, JsonObject p, string? sid)
    {
        var context = (string?)p["browserContextId"] ?? "default";
        var target = (string?)p["targetId"];
        var page = sid == null ? null : pages.Values.First(x => x.Sessions.ContainsKey(sid));
        switch (method)
        {
            case "Browser.getWindowForTarget": return new JsonObject { ["windowId"] = 1, ["bounds"] = new JsonObject { ["windowState"] = "normal" } };
            case "Browser.getVersion": return new JsonObject { ["protocolVersion"] = "1.3", ["product"] = "Folio/1.0",
                ["revision"] = "Folio", ["userAgent"] = "Folio/1.0", ["jsVersion"] = "Folio" };
            case "Browser.close": case "Browser.setDownloadBehavior": case "Browser.setDockTile": case "Browser.setWindowBounds": break;
            case "Target.getBrowserContexts": return new JsonObject { ["browserContextIds"] = new JsonArray(contexts.Keys.Where(k => k != "default").Select(k => JsonValue.Create(k)).ToArray()) };
            case "Target.createBrowserContext":
                var browserContextId = Guid.NewGuid().ToString("N");
                var disposeOnDetach = (bool?)p["disposeOnDetach"] ?? false;
                contexts.Add(browserContextId, new());
                if (disposeOnDetach) detachOwners.Add(browserContextId, client!);
                return new JsonObject { ["browserContextId"] = browserContextId };
            case "Target.disposeBrowserContext":
                await DisposeContext(context);
                break;
            case "Target.createTarget": return new JsonObject { ["targetId"] = (await Create(context, (string?)p["url"] ?? "")).Id };
            case "Page.close": case "Target.closeTarget": return await Close(target ?? page!.Id);
            case "Target.getTargets": return new JsonObject { ["targetInfos"] = new JsonArray(pages.Values.Select(x => x.Info).ToArray()) };
            case "Target.getTargetInfo": return new JsonObject { ["targetInfo"] = target != null ? pages[target].Info :
                page?.Info ?? new JsonObject { ["targetId"] = "browser", ["type"] = "browser", ["title"] = "", ["url"] = "", ["attached"] = true } };
            case "Target.setDiscoverTargets":
                discover = (bool)p["discover"]!;
                if (discover) foreach (var item in pages.Values) await Event("Target.targetCreated", new JsonObject { ["targetInfo"] = item.Info });
                break;
            case "Target.setAutoAttach":
                if (page != null) break;
                auto = (bool)p["autoAttach"]!;
                foreach (var item in pages.Values)
                {
                    if (auto) await Attach(item);
                    else foreach (var attachment in item.Sessions.Where(pair => pair.Value).ToArray())
                        await Detach(item, attachment.Key);
                }
                break;
            case "Target.attachToTarget": return await Attach(pages[target!], automatic: false);
            case "Target.detachFromTarget":
                var session = p["sessionId"]!.ToString();
                await Detach(pages.Values.First(x => x.Sessions.ContainsKey(session)), session);
                break;
            case "Target.activateTarget": break;
            case "Storage.getCookies": case "Network.getCookies": case "Network.getAllCookies":
            case "Storage.setCookies": case "Network.setCookies": case "Network.setCookie":
            case "Storage.clearCookies": case "Network.clearBrowserCookies":
                return Cookies(contexts[page?.Context ?? context], method, p, page?.Url);
            default:
                if (page == null) throw new NotSupportedException(method);
                var result = await page.Command(method, p);
                if (discover && method == "Page.navigate") await Event("Target.targetInfoChanged", new JsonObject { ["targetInfo"] = page.Info });
                return result;
        }
        return new JsonObject();
    }

    private static JsonObject Cookies(BrokerMemoryStorage store, string method, JsonObject p, string? url)
    {
        if (method.Contains(".clear", StringComparison.Ordinal))
        {
            foreach (var key in store.Keys(CookieJar.KeyPrefix).ToArray()) store.Delete(key);
            return new JsonObject();
        }
        if (method.Contains(".set", StringComparison.Ordinal))
        {
            foreach (var cookie in p["cookies"]?.AsArray() ?? new JsonArray(p.DeepClone()))
            {
                Uri.TryCreate((string?)cookie!["url"] ?? url, UriKind.Absolute, out var uri);
                var parsed = CookieJar.ParseJsonArray(JsonSerializer.SerializeToElement(new JsonArray(cookie?.DeepClone()), CdpJson.Default.JsonNode), uri);
                if (parsed.Count == 0) throw new ArgumentException("Invalid cookie");
                CookieJar.UpsertCookies(store, "", parsed, uri);
            }
            return new JsonObject { ["success"] = true };
        }
        var all = method == "Network.getCookies"
            ? (p["urls"]?.AsArray() ?? new JsonArray(JsonValue.Create(url))).SelectMany(u =>
                CookieJar.GetMatchingCookies(store, "", new Uri(u!.ToString()), true)).Distinct()
            : CookieJar.GetAllCookies(store, "");
        return new JsonObject { ["cookies"] = new JsonArray(all.Select(c => new JsonObject { ["name"] = c.Name, ["value"] = c.Value, ["domain"] = c.Domain,
            ["path"] = c.Path, ["expires"] = c.ExpiresUnixSeconds ?? -1, ["session"] = c.ExpiresUnixSeconds == null,
            ["secure"] = c.Secure, ["httpOnly"] = c.HttpOnly, ["sameSite"] = c.SameSite ?? "Lax", ["size"] = c.Name.Length + c.Value.Length }).ToArray()) };
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(JsonNode))]
internal partial class CdpJson : System.Text.Json.Serialization.JsonSerializerContext;
