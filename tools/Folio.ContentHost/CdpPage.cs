using System.Text.Json;
using System.Text.Json.Nodes;
using System.Diagnostics;

namespace Folio.ContentHost;

internal sealed class CdpPage(string context, HeadlessContentBroker broker,
    Func<string, JsonObject, string?, Task> emit) : IAsyncDisposable
{
    public string Context => context;
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public Dictionary<string, bool> Sessions { get; } = []; // session ID -> automatic attachment
    public string Url { get; private set; } = "about:blank";
    public JsonObject Description => new JsonObject { ["id"] = Id, ["type"] = "page", ["title"] = Url, ["url"] = Url };
    public JsonObject Info => new JsonObject { ["targetId"] = Id, ["type"] = "page", ["title"] = Url, ["url"] = Url,
        ["attached"] = Sessions.Count != 0, ["browserContextId"] = context, ["canAccessOpener"] = false };
    private string loader = "";
    private int width = 1280, height = 720, execution, nextHandle;
    private readonly Dictionary<int,string> nodes = new() { [1] = "document" };
    private int nextNode = 1;
    private readonly HashSet<string> worlds = [];
    private readonly Dictionary<string,string> handles = [];
    private readonly string registry = "__cdp" + Guid.NewGuid().ToString("N");
    private JsonObject Frame => new JsonObject { ["id"] = Id, ["loaderId"] = loader, ["url"] = Url, ["mimeType"] = "text/html",
        ["securityOrigin"] = new Uri(Url).GetLeftPart(UriPartial.Authority), ["domainAndRegistry"] = "", ["secureContextType"] = "InsecureScheme" };
    private async Task Event(string method, JsonObject args)
    {
        foreach (var session in Sessions.Keys) await emit(method, args, session);
    }
    private static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
    public ValueTask DisposeAsync() => broker.DisposeAsync();

    public async Task Load(string url)
    {
        var frame = (BrokerFrameResponse)(string.IsNullOrEmpty(url) || url == "about:blank"
            ? await broker.Command("load", new JsonObject { ["html"] = "<html><body></body></html>" })
            : await broker.Command("navigate", new JsonObject { ["url"] = url }));
        Url = frame.Url;
        loader = Guid.NewGuid().ToString("N");
        handles.Clear();
        nodes.Clear();
        nodes[1] = "document";
    }

    private async Task<int> World(string name)
    {
        int id = ++execution;
        await Event("Runtime.executionContextCreated", new JsonObject { ["context"] = new JsonObject { ["id"] = id, ["name"] = name, ["origin"] = Url,
            ["uniqueId"] = Guid.NewGuid().ToString(), ["auxData"] = new JsonObject { ["frameId"] = Id, ["isDefault"] = name == "",
                ["type"] = name == "" ? "default" : "isolated" } } });
        return id;
    }

    private async Task<JsonObject> Navigate(string url)
    {
        await Event("Page.frameStartedLoading", new JsonObject { ["frameId"] = Id });
        try { await Load(url); }
        catch
        {
            await Event("Page.frameStoppedLoading", new JsonObject { ["frameId"] = Id });
            throw;
        }
        await Event("Runtime.executionContextsCleared", new JsonObject());
        await Lifecycle("init");
        await Event("Page.frameNavigated", new JsonObject { ["frame"] = Frame, ["type"] = "Navigation" });
        await World("");
        foreach (var name in worlds) await World(name);
        await Event("Page.domContentEventFired", new JsonObject { ["timestamp"] = Now });
        await Lifecycle("DOMContentLoaded");
        await Event("Page.loadEventFired", new JsonObject { ["timestamp"] = Now });
        await Lifecycle("load");
        await Event("Page.frameStoppedLoading", new JsonObject { ["frameId"] = Id });
        return new JsonObject { ["frameId"] = Id, ["loaderId"] = loader };
    }

    private Task Lifecycle(string name) => Event("Page.lifecycleEvent",
        new JsonObject { ["frameId"] = Id, ["loaderId"] = loader, ["name"] = name, ["timestamp"] = Now });

    private async Task<JsonNode> Eval(string expression)
    {
        var frame = (BrokerFrameResponse)await broker.Command("evaluate",
            new JsonObject { ["expression"] = "JSON.stringify((" + expression + "\n))" });
        return JsonNode.Parse(frame.Value ?? "")!;
    }

    private string Argument(JsonNode? arg) => arg?["objectId"] is { } key ? handles[key.ToString()]
        : arg?["unserializableValue"]?.ToString() is "NaN" or "Infinity" or "-Infinity" or "-0"
            ? arg["unserializableValue"]!.ToString() : arg?.AsObject().ContainsKey("value") == true ? arg["value"]?.ToJsonString() ?? "null" : "undefined";

    private async Task<JsonObject> Runtime(JsonObject p)
    {
        string expression;
        if (p["functionDeclaration"] is { } fn)
        {
            var parameters = p["arguments"]?.AsArray() ?? [];
            var values = parameters.Select(Argument).ToArray();
            // Folio has no global eval. Compile the supplied expression in the same
            // sandbox as the utility call and retain Playwright's own argument codec.
            if (fn.ToString().Contains("utilityScript.evaluate(...args)", StringComparison.Ordinal)
                && parameters.Count >= 4 && parameters[3]?["value"] is { } source)
            {
                var code = source.ToString().Trim().TrimEnd(';');
                // Playwright uses waitForFunction to read the viewport when the
                // default CDP context has no explicit device metrics.
                if (code.Contains("globalThis.eval(expression3)", StringComparison.Ordinal)
                    && parameters.Count > 6 && parameters[6]?["value"]?["o"] is JsonArray fields
                    && fields.FirstOrDefault(x => (string?)x?["k"] == "expression")?["v"] is { } predicate)
                    code = $"(injected, options) => ({{result: ({predicate}\n)(options.arg), abort: () => {{}}}})";
                values[3] = "(" + code + "\n)";
            }
            var args = string.Join(",", values);
            var receiver = p["objectId"] == null ? "window" : Argument(p);
            expression = $"({fn}\n).apply({receiver},[{args}])";
        }
        else
        {
            expression = p["expression"]!.ToString().Trim().TrimEnd(';');
            if (expression.Contains("module.exports.InjectedScript()", StringComparison.Ordinal))
                expression = "({utils:{builtins:window},document:document})";
            if (expression.Contains("module.exports.UtilityScript()", StringComparison.Ordinal))
                expression = expression.Replace("this.global.eval(expression)", "expression", StringComparison.Ordinal);
        }
        var key = (++nextHandle).ToString();
        var byValue = (bool?)p["returnByValue"] == true;
        var result = await Eval($$"""
            (function(){
              try {
                var v = ({{expression}}
                ), t = typeof v;
                if (v === null) return {type:'object',subtype:'null',value:null};
                if (t === 'undefined') return {type:t};
                if (t === 'number' && !isFinite(v)) return {type:t,unserializableValue:String(v)};
                if ({{(byValue ? "false" : "true")}} && (t === 'object' || t === 'function')) {
                  window.{{registry}} = window.{{registry}} || {};
                  window.{{registry}}[{{key}}] = v;
                  return {type:t,objectId:'{{key}}',description:t};
                }
                return {type:t,value:v};
              } catch(e) { return {error:e.message || String(e)}; }
            })()
            """);
        if (result["error"] is { } error)
            return new JsonObject { ["result"] = new JsonObject { ["type"] = "undefined" }, ["exceptionDetails"] = new JsonObject { ["text"] = error.ToString(),
                ["exceptionId"] = nextHandle, ["lineNumber"] = 0, ["columnNumber"] = 0 } };
        if (result["objectId"] != null) handles[key] = $"window.{registry}[{key}]";
        return new JsonObject { ["result"] = result };
    }

    public async Task<JsonObject> Command(string method, JsonObject p)
    {
        switch (method)
        {
            case "Page.getFrameTree": return new JsonObject { ["frameTree"] = new JsonObject { ["frame"] = Frame } };
            case "Page.navigate": return await Navigate(p["url"]!.ToString());
            case "Page.reload": return await Navigate(Url);
            case "Page.setLifecycleEventsEnabled":
                if ((bool)p["enabled"]!) { await Lifecycle("DOMContentLoaded"); await Lifecycle("load"); }
                break;
            case "Page.createIsolatedWorld":
                var name = (string?)p["worldName"] ?? "utility";
                worlds.Add(name);
                return new JsonObject { ["executionContextId"] = await World(name) };
            case "Page.addScriptToEvaluateOnNewDocument":
                if (p["worldName"] is { } world) worlds.Add(world.ToString());
                return new JsonObject { ["identifier"] = Guid.NewGuid().ToString() };
            case "Page.captureScreenshot":
                if (p["clip"] is JsonObject clip && ((double?)clip["x"] != 0 || (double?)clip["y"] != 0 ||
                    (double?)clip["width"] != width || (double?)clip["height"] != height))
                    throw new NotSupportedException("Only full viewport capture is supported");
                if (p["format"]?.ToString() is not (null or "png")) throw new NotSupportedException("PNG only");
                return new JsonObject { ["data"] = ((BrokerScreenshotResponse)await broker.Command("screenshot", new JsonObject())).Data };
            case "Page.getLayoutMetrics":
                var layout = new JsonObject { ["pageX"] = 0, ["pageY"] = 0, ["clientWidth"] = width, ["clientHeight"] = height };
                var visual = new JsonObject { ["pageX"] = 0, ["pageY"] = 0, ["offsetX"] = 0, ["offsetY"] = 0, ["clientWidth"] = width, ["clientHeight"] = height, ["scale"] = 1 };
                var size = new JsonObject { ["x"] = 0, ["y"] = 0, ["width"] = width, ["height"] = height };
                return new JsonObject { ["layoutViewport"] = layout, ["visualViewport"] = visual, ["contentSize"] = size,
                    ["cssLayoutViewport"] = layout.DeepClone(), ["cssVisualViewport"] = visual.DeepClone(), ["cssContentSize"] = size.DeepClone() };
            case "Runtime.enable": await World(""); break;
            case "Runtime.evaluate": case "Runtime.callFunctionOn": return await Runtime(p);
            case "Runtime.releaseObject":
                if (handles.Remove(p["objectId"]!.ToString(), out var handle)) await Eval("delete " + handle);
                break;
            case "Emulation.clearDeviceMetricsOverride": case "Emulation.setDeviceMetricsOverride":
                var w = (int?)p["width"] ?? 1280;
                var h = (int?)p["height"] ?? 720;
                if (w is < 1 or > 8192 || h is < 1 or > 8192) throw new ArgumentException("Invalid viewport");
                await broker.Command("viewport", new JsonObject { ["width"] = w, ["height"] = h });
                (width, height) = (w, h);
                break;
            case "Network.setExtraHTTPHeaders":
                var headers = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
                foreach (var pair in p["headers"]!.AsObject())
                {
                    if (!pair.Key.StartsWith("X-", StringComparison.OrdinalIgnoreCase) &&
                        !pair.Key.Equals("Accept-Language", StringComparison.OrdinalIgnoreCase))
                        throw new NotSupportedException("Only X-* and Accept-Language are supported");
                    headers.Add(pair.Key, pair.Value!.ToString());
                }
                broker.ExtraHeaders = headers;
                break;
            case "DOM.getDocument": return new JsonObject { ["root"] = new JsonObject { ["nodeId"] = 1, ["backendNodeId"] = 1, ["nodeType"] = 9,
                ["nodeName"] = "#document", ["localName"] = "", ["nodeValue"] = "", ["documentURL"] = Url, ["baseURL"] = Url } };
            case "DOM.querySelector":
                var root = nodes[(int)p["nodeId"]!];
                var nodeId = ++nextNode;
                var reference = $"window.{registry}Node{nodeId}";
                var found = await Eval($"({reference} = {root}.querySelector({p["selector"]!.ToJsonString()})) != null");
                if (!found.GetValue<bool>()) return new JsonObject { ["nodeId"] = 0 };
                nodes[nodeId] = reference;
                return new JsonObject { ["nodeId"] = nodeId };
            case "DOM.getOuterHTML":
                var node = nodes[(int?)p["nodeId"] ?? (int?)p["backendNodeId"] ?? 1];
                return new JsonObject { ["outerHTML"] = await Eval((node == "document" ? "document.documentElement" : node) + ".outerHTML") };
            case "Input.insertText": await broker.Command("type", p); break;
            case "Input.dispatchKeyEvent":
                if (p["text"]?.ToString().Length > 0 && p["type"]!.ToString() != "keyUp") await broker.Command("type", p);
                else if (p["type"]!.ToString() != "keyUp") await broker.Command("press", p);
                break;
            case "Input.dispatchMouseEvent":
                var action = p["type"]!.ToString() switch { "mouseReleased" => "click-at", "mouseMoved" => "move-at",
                    "mouseWheel" => "scroll", "mousePressed" => null, _ => throw new ArgumentException("Invalid mouse event") };
                if (action != null) await broker.Command(action, p);
                break;
            case "Page.enable": case "Page.bringToFront": case "Page.setInterceptFileChooserDialog":
            case "Runtime.runIfWaitingForDebugger": case "Runtime.disable": case "Network.enable":
            case "Network.setCacheDisabled": case "Network.setBypassServiceWorker": case "Log.enable":
            case "DOM.enable": case "Performance.enable": case "Security.enable": case "Inspector.enable":
            case "Emulation.setFocusEmulationEnabled": case "Emulation.setEmulatedMedia":
            case "Emulation.setTouchEmulationEnabled": case "Emulation.setAutoDarkModeOverride":
            case "Emulation.setLocaleOverride":
            case "Emulation.setUserAgentOverride": case "Emulation.setDefaultBackgroundColorOverride":
                break;
            default: throw new NotSupportedException(method);
        }
        return new JsonObject();
    }
}
