using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Folio.Scripting.Tests;

public sealed class CdpBridgeTests
{
    [Theory]
    [InlineData("--remote-debugging-port=-1")]
    [InlineData("--remote-debugging-port=65536")]
    [InlineData("--remote-debugging-port=abc")]
    public async Task RejectsInvalidPort(string argument)
    {
        if (!OperatingSystem.IsWindows()) return;
        var start = new ProcessStartInfo(Path.ChangeExtension(ContentHostTestPaths.Resolve(), ".exe"), argument)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true
        };
        using var host = Process.Start(start)!;
        try
        {
            await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotEqual(0, host.ExitCode);
            Assert.DoesNotContain("DevTools listening", await host.StandardError.ReadToEndAsync());
        }
        finally
        {
            if (!host.HasExited) host.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public async Task DiscoveryAndFlatSession()
    {
        if (!OperatingSystem.IsWindows()) return;
        var start = new ProcessStartInfo(Path.ChangeExtension(ContentHostTestPaths.Resolve(), ".exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
            ArgumentList = { "--remote-debugging-port=0", "--allow-origin=https://example.test" },
            Environment = { ["FOLIO_GPU_WORKER"] = "0" }
        };
        using var host = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        try
        {
            var line = await host.StandardError.ReadLineAsync(token);
            Assert.StartsWith("DevTools listening on ws://127.0.0.1:", line);
            var ws = new Uri(line!.Split(' ')[^1]);
            Assert.True(Guid.TryParse(ws.Segments[^1], out _));
            using var http = new HttpClient { BaseAddress = new Uri($"http://{ws.Authority}") };
            var version = JsonNode.Parse(await http.GetStringAsync("/json/version", token))!;
            Assert.Equal(ws.ToString(), (string?)version["webSocketDebuggerUrl"]);
            using var denied = new HttpRequestMessage(HttpMethod.Get, "/json/new");
            denied.Headers.Add("Origin", "https://example.test");
            using var response = await http.SendAsync(denied, token);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal("[]", await http.GetStringAsync("/json", token));
            using var created = await http.PutAsync("/json/new", null, token);
            var id = JsonNode.Parse(await created.Content.ReadAsStringAsync(token))!["id"]!.ToString();
            Assert.Contains(id, await http.GetStringAsync("/json/list", token));
            using var socket = new ClientWebSocket();
            await socket.ConnectAsync(ws, token);
            var connection = new Connection(socket, token);
            var attached = await connection.Command("Target.attachToTarget", new JsonObject { ["targetId"] = id, ["flatten"] = true });
            var session = attached["result"]!["sessionId"]!.ToString();
            var eval = await connection.Command("Runtime.evaluate", new JsonObject { ["expression"] = "6*7", ["returnByValue"] = true }, session);
            Assert.Equal(42, (int)eval["result"]!["result"]!["value"]!);
            var result = await connection.Command("Runtime.callFunctionOn", new JsonObject { ["functionDeclaration"] = "function(x){return x+2;}",
                ["arguments"] = new JsonArray(new JsonObject { ["value"] = 8 }), ["returnByValue"] = true }, session);
            Assert.Equal(10, (int)result["result"]!["result"]!["value"]!);
            var selected = await connection.Command("DOM.querySelector", new JsonObject { ["nodeId"] = 1, ["selector"] = "body" }, session);
            var nodeId = (int)selected["result"]!["nodeId"]!;
            Assert.True(nodeId > 1);
            var html = await connection.Command("DOM.getOuterHTML", new JsonObject { ["nodeId"] = nodeId }, session);
            Assert.Contains("body", html["result"]!["outerHTML"]!.ToString());
            var refused = await connection.Command("Page.navigate", new JsonObject { ["url"] = "http://127.0.0.1:1/" }, session);
            Assert.NotNull(refused["error"]);
            var unknown = await connection.Command("Page.unsupported", new JsonObject(), session);
            Assert.Equal(-32601, (int)unknown["error"]!["code"]!);
            await connection.Command("Network.setCookie", new JsonObject { ["name"] = "a", ["value"] = "b", ["url"] = "https://example.test/" }, session);
            var cookies = await connection.Command("Storage.getCookies", new JsonObject());
            Assert.Equal("b", (string?)cookies["result"]!["cookies"]![0]!["value"]);
            await connection.Command("Storage.clearCookies", new JsonObject());
            Assert.Empty((await connection.Command("Storage.getCookies", new JsonObject()))["result"]!["cookies"]!.AsArray());
            await http.GetStringAsync("/json/close/" + id, token);
            Assert.Equal("[]", await http.GetStringAsync("/json", token));
            await connection.Command("Browser.close", new JsonObject());
            await host.WaitForExitAsync(token);
            Assert.Equal(0, host.ExitCode);
        }
        finally
        {
            if (!host.HasExited) host.Kill(entireProcessTree: true);
        }
    }

    private sealed class Connection(ClientWebSocket socket, CancellationToken token)
    {
        private int count;
        public List<JsonNode> Events { get; } = [];
        public async Task<JsonNode> Command(string method, JsonObject args, string? sessionId = null)
        {
            var bufferWriter = new System.Buffers.ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(bufferWriter))
            {
                writer.WriteStartObject();
                writer.WriteNumber("id", ++count);
                writer.WriteString("method", method);
                writer.WritePropertyName("params");
                args.WriteTo(writer);
                writer.WriteString("sessionId", sessionId);
                writer.WriteEndObject();
            }
            await socket.SendAsync(bufferWriter.WrittenMemory, WebSocketMessageType.Text, true, token);
            var buffer = new byte[32768];
            while (true)
            {
                var read = await socket.ReceiveAsync(buffer.AsMemory(), token);
                Assert.True(read.EndOfMessage);
                var message = JsonNode.Parse(buffer.AsSpan(0, read.Count))!;
                if ((int?)message["id"] == count) return message;
                Events.Add(message);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReconnectRespectsContextOwnership(bool disposeOnDetach)
    {
        await WithServer(async (ws, token) =>
        {
            using var first = new ClientWebSocket();
            await first.ConnectAsync(ws, token);
            var owner = new Connection(first, token);
            var created = await owner.Command("Target.createBrowserContext", new JsonObject { ["disposeOnDetach"] = disposeOnDetach });
            var browserContextId = created["result"]!["browserContextId"]!.ToString();
            var target = await owner.Command("Target.createTarget", new JsonObject { ["browserContextId"] = browserContextId, ["url"] = "about:blank" });
            var targetId = target["result"]!["targetId"]!.ToString();
            await first.CloseAsync(WebSocketCloseStatus.NormalClosure, "", token);

            using var second = new ClientWebSocket();
            await second.ConnectAsync(ws, token);
            var peer = new Connection(second, token);
            var contexts = await peer.Command("Target.getBrowserContexts", new JsonObject());
            var targets = await peer.Command("Target.getTargets", new JsonObject());
            Assert.Equal(!disposeOnDetach, contexts["result"]!["browserContextIds"]!.AsArray()
                .Any(id => (string?)id == browserContextId));
            Assert.Equal(!disposeOnDetach, targets["result"]!["targetInfos"]!.AsArray()
                .Any(info => (string?)info!["targetId"] == targetId));
            await peer.Command("Browser.close", new JsonObject());
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisablingAutoAttachPreservesManualSessionOnSameTarget(bool manualFirst)
    {
        await WithServer(async (ws, token) =>
        {
            using var socket = new ClientWebSocket();
            await socket.ConnectAsync(ws, token);
            var peer = new Connection(socket, token);
            var created = await peer.Command("Target.createTarget", new JsonObject { ["url"] = "about:blank" });
            var targetId = created["result"]!["targetId"]!.ToString();
            async Task<string> Manual() => (await peer.Command("Target.attachToTarget",
                new JsonObject { ["targetId"] = targetId, ["flatten"] = true }))["result"]!["sessionId"]!.ToString();
            var manual = manualFirst ? await Manual() : null;
            peer.Events.Clear();
            await peer.Command("Target.setAutoAttach", new JsonObject { ["autoAttach"] = true, ["flatten"] = true });
            var automatic = Assert.Single(peer.Events)["params"]!["sessionId"]!.ToString();
            manual ??= await Manual();
            Assert.NotEqual(manual, automatic);
            peer.Events.Clear();
            await peer.Command("Runtime.enable", new JsonObject(), manual);
            Assert.Equal(2, peer.Events.Count);
            Assert.All(peer.Events, e => Assert.Equal("Runtime.executionContextCreated", (string?)e["method"]));
            Assert.True(JsonNode.DeepEquals(peer.Events[0]["params"], peer.Events[1]["params"]));
            Assert.Contains(peer.Events, e => (string?)e["sessionId"] == manual);
            Assert.Contains(peer.Events, e => (string?)e["sessionId"] == automatic);
            peer.Events.Clear();
            await peer.Command("Target.setAutoAttach", new JsonObject { ["autoAttach"] = false, ["flatten"] = true });
            var detached = Assert.Single(peer.Events);
            Assert.Equal("Target.detachedFromTarget", (string?)detached["method"]);
            Assert.Equal(automatic, (string?)detached["params"]!["sessionId"]);
            Assert.Equal(targetId, (string?)detached["params"]!["targetId"]);
            Assert.NotNull((await peer.Command("Page.getFrameTree", new JsonObject(), automatic))["error"]);
            Assert.NotNull((await peer.Command("Page.getFrameTree", new JsonObject(), manual))["result"]!["frameTree"]);
            await peer.Command("Browser.close", new JsonObject());
        });
    }

    private static async Task WithServer(Func<Uri, CancellationToken, Task> test)
    {
        if (!OperatingSystem.IsWindows()) return;
        var start = new ProcessStartInfo(Path.ChangeExtension(ContentHostTestPaths.Resolve(), ".exe"), "--remote-debugging-port=0")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
            Environment = { ["FOLIO_GPU_WORKER"] = "0" }
        };
        using var host = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            var line = await host.StandardError.ReadLineAsync(timeout.Token);
            await test(new Uri(line!.Split(' ')[^1]), timeout.Token);
            await host.WaitForExitAsync(timeout.Token);
            Assert.Equal(0, host.ExitCode);
        }
        finally
        {
            if (!host.HasExited) host.Kill(entireProcessTree: true);
        }
    }
}
