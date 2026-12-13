using Folio.Scripting.Native;
using Folio.Scripting.Dom;
using Folio.Skia;

namespace Folio.Scripting.Tests;

public sealed class NativeLibraryProbeTests
{
    [Fact]
    public void ProbeD3Library()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../..", "tests", "conformance-cache", "files"));
        using var engine = new NativeJavaScriptEngine();
        engine.Evaluate(File.ReadAllText(Path.Combine(root, "d3.min.js")), "d3.min.js");
        Assert.Equal("object", engine.Evaluate("typeof d3").AsString());
    }

    [Fact]
    public void NativeD3SelectAppendsSvgCircle()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../..", "tests", "conformance-cache", "files"));
        using var document = Folio.Document.Parse("<svg id='plot' width='240' height='140'></svg>");
        using var engine = new NativeJavaScriptEngine();
        using var loop = new HtmlEventLoop(engine);
        DomBindings.Install(engine, document, eventLoop: loop);
        engine.Evaluate(File.ReadAllText(Path.Combine(root, "d3.min.js")), "d3.min.js");
        engine.Evaluate("if(window.d3){d3.select('#plot').append('circle').attr('cx',120).attr('cy',70).attr('r',40).attr('fill','#2563eb');}");
        Assert.Single(document.GetElementById("plot")!.Children);
        Assert.Equal("circle", document.GetElementById("plot")!.Children[0].LocalName);
        Assert.Equal("#2563eb", document.GetElementById("plot")!.Children[0].GetAttribute("fill"));
    }

    private static NativeJavaScriptEngine D3Engine()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../..", "tests", "conformance-cache", "files"));
        var engine = new NativeJavaScriptEngine();
        engine.Evaluate(File.ReadAllText(Path.Combine(root, "d3.min.js")), "d3.min.js");
        return engine;
    }

    [Fact]
    public void NativeD3ArcReturnsAnSvgPathString()
    {
        // d3-shape builds a d3-path Path and returns `buffer + ""`, which must call Path.prototype.toString.
        using var engine = D3Engine();
        // Expected strings are what the same d3 build produces in a browser engine (checked against Jint).
        var path = engine.Evaluate("String(d3.arc().innerRadius(10).outerRadius(50).startAngle(0).endAngle(1)())").AsString();
        Assert.Equal("M0,-50A50,50,0,0,1,42.074,-27.015L8.415,-5.403A10,10,0,0,0,0,-10Z", path);
        Assert.Equal("string", engine.Evaluate("typeof d3.arc().innerRadius(10).outerRadius(50).startAngle(0).endAngle(1)()").AsString());
        Assert.Equal("M0,0L10,10", engine.Evaluate("d3.line()([[0, 0], [10, 10]])").AsString());
    }

    [Fact]
    public void NativeD3ColorInterpolationStringifiesColors()
    {
        using var engine = D3Engine();
        Assert.Equal("rgb(91, 91, 240)", engine.Evaluate("d3.scaleLinear().range(['#5B5BF0', '#7FD4FF'])(0)").AsString());
        Assert.Equal("rgb(127, 212, 255)", engine.Evaluate("d3.scaleLinear().range(['#5B5BF0', '#7FD4FF'])(1)").AsString());
        Assert.Equal("rgb(91, 91, 240)", engine.Evaluate("String(d3.color('#5B5BF0'))").AsString());
        Assert.Equal("#5b5bf0", engine.Evaluate("d3.color('#5B5BF0').formatHex()").AsString());
    }

    [Fact]
    public void NativeD3FormatGroupsThousands()
    {
        using var engine = D3Engine();
        Assert.Equal("22,740", engine.Evaluate("d3.format(',')(22740)").AsString());
        Assert.Equal("1,234.57", engine.Evaluate("d3.format(',.2f')(1234.567)").AsString());
    }

    [Fact]
    public void NativeD3ScaleBandUsesInternMap()
    {
        using var engine = D3Engine();
        Assert.Equal("0,40,80", engine.Evaluate("var x = d3.scaleBand().domain(['a','b','c']).range([0,120]); [x('a'), x('b'), x('c')].join()").AsString());
        Assert.Equal(40, engine.Evaluate("d3.scaleBand().domain(['a','b','c']).range([0,120]).bandwidth()").AsNumber());
    }

    [Fact]
    public void NativeChartBridgeDrawsIntoAFolioCanvas()
    {
        using var document = Folio.Document.Parse("<canvas id='plot' width='640' height='220'></canvas>",
            new FolioOptions { Raster = new SkiaRasterBackend() });
        using var engine = new NativeJavaScriptEngine();
        using var loop = new HtmlEventLoop(engine);
        DomBindings.Install(engine, document, eventLoop: loop);
        ChartBindings.Install(engine);

        engine.Evaluate("new Chart(document.getElementById('plot'), { data: { labels: ['A','B','C'], datasets: [{ data: [2,4,3] }] } });");

        var canvasElement = document.Node.Descendants.OfType<Folio.Dom.ElementNode>().Single(element => element.GetAttribute("id") == "plot");
        var canvas = Assert.IsType<CanvasElementState>(canvasElement.CanvasSurface);
        Assert.NotNull(canvas.Context2D);
        Assert.NotNull(canvas.Snapshot());
    }
    [Fact]
    public void NativeCallHonorsThisReceiver()
    {
        using var engine = new NativeJavaScriptEngine();
        var function = engine.Evaluate("(function() { return this.value; })");
        var receiver = engine.Evaluate("({ value: 42 })");

        Assert.Equal(42, engine.Call(function, receiver, []).AsNumber());
    }

    [Fact]
    public void NativeClosuresKeepModuleBindingsThroughMethodCalls()
    {
        using var engine = new NativeJavaScriptEngine();
        Assert.Equal(42, engine.Evaluate("var g={current:null}; var d={useState:function(a){return [a,function(){}];}}; g.current=d; var c={useState:function(a){return g.current.useState(a);}}; c.useState(42)[0];").AsNumber());
    }

    [Fact]
    public void NativeVarDeclarationsAreHoistedAcrossBranches()
    {
        using var engine = new NativeJavaScriptEngine();
        Assert.Equal(2, engine.Evaluate("function choose(){if(false)var g=1;else g=2;return g;} choose();").AsNumber());
    }

    [Fact]
    public void NativeObjectReturnLinksRemainTraversable()
    {
        using var engine = new NativeJavaScriptEngine();
        Assert.Equal(5, engine.Evaluate("var root={tag:3},ul={tag:5,return:root},li={tag:5,return:ul}; function host(a){for(var b=a.return;b!==null;){if(b.tag===5||b.tag===3)return b.tag;b=b.return;}return 0;} host(li);").AsNumber());
    }

    [Fact]
    public void NativeLabeledBreakEscapesSwitch()
    {
        using var engine = new NativeJavaScriptEngine();
        var result = engine.Evaluate(@"
            var output = [];
            outer: for (var i = 0; i < 3; i++) {
                switch (i) {
                    case 0: output.push('before'); break outer;
                    default: output.push('other');
                }
                output.push('after');
            }
            output.join(',');");

        Assert.Equal("before", result.AsString());
    }

    [Fact]
    public void NativeHostMethodsHonorCallReceiver()
    {
        using var engine = new NativeJavaScriptEngine();
        using var document = Folio.Document.Parse("<div id='source'></div><div id='target'></div>");
        DomBindings.Install(engine, document);

        Assert.True(engine.Evaluate("document.getElementById('source').appendChild === document.getElementById('source').appendChild").AsBoolean());

        var append = engine.Evaluate("document.getElementById('source').appendChild");
        var target = engine.Evaluate("document.getElementById('target')");
        var child = engine.Evaluate("document.createElement('span')");

        engine.Call(append, target, [child]);

        Assert.Single(document.GetElementById("target")!.Children);
        Assert.Empty(document.GetElementById("source")!.Children);
    }

    [Fact]
    public void NativeDomTokenListIsIterable()
    {
        using var engine = new NativeJavaScriptEngine();
        using var document = Folio.Document.Parse("<div id='source' class='a b c'></div>");
        DomBindings.Install(engine, document);
        Assert.Equal("a|b|c", engine.Evaluate("var result=[]; for (const token of document.getElementById('source').classList) result.push(token); result.join('|');").AsString());
    }

    [Fact]
    public void NativeHostNodeListsExpandInArrayLiterals()
    {
        using var engine = new NativeJavaScriptEngine();
        using var document = Folio.Document.Parse("<!doctype html><html><body><div class='item'></div><div class='item'></div></body></html>");
        document.Paint(800, 600);
        DomBindings.Install(engine, document);
        Assert.Equal("2|object|2", engine.Evaluate("var nodes=document.querySelectorAll('.item'); [nodes.length,typeof nodes,[...nodes].length].join('|');").AsString());
    }

    [Fact]
    public void ProbeReactLibrary()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../..", "tests", "conformance-cache", "files"));
        var source = File.ReadAllText(Path.Combine(root, "react.production.min.js"));
        var domSource = File.ReadAllText(Path.Combine(root, "react-dom.production.min.js"));
        using var engine = new NativeJavaScriptEngine();
        Assert.Equal("object", engine.Evaluate("typeof this").AsString());
        Assert.Equal("object", engine.Evaluate("(function(c) { return typeof c; })(this)").AsString());
        try
        {
            engine.Evaluate(source, "react.production.min.js");
        }
        catch (Exception error)
        {
            throw new Xunit.Sdk.XunitException(error.ToString());
        }
        Assert.Equal("object", engine.Evaluate("typeof React").AsString());
        engine.Evaluate(domSource, "react-dom.production.min.js");
        Assert.Equal("object", engine.Evaluate("typeof ReactDOM").AsString());

    }

    [Fact]
    public void NativeReactSharedDispatcherCanBeSwappedAndReadThroughHooks()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../..", "tests", "conformance-cache", "files"));
        using var engine = new NativeJavaScriptEngine();
        engine.Evaluate(File.ReadAllText(Path.Combine(root, "react.production.min.js")), "react.production.min.js");
        Assert.Equal(7, engine.Evaluate("var dispatcher=React.__SECRET_INTERNALS_DO_NOT_USE_OR_YOU_WILL_BE_FIRED.ReactCurrentDispatcher; dispatcher.current={useState:function(){return 7;}}; React.useState();").AsNumber());
    }

    [Fact]
    public void NativeNodePrototypeMutationMethodsOperateOnTheReceiver()
    {
        using var engine = new NativeJavaScriptEngine();
        using var document = Folio.Document.Parse("<div id='root'></div>");
        using var loop = new HtmlEventLoop(engine);
        DomBindings.Install(engine, document, eventLoop: loop);
        engine.Evaluate("var p=document.createElement('i'); Node.prototype.appendChild.call(document.getElementById('root'),p); var attached=document.getElementById('root').children.length; Node.prototype.removeChild.call(document.getElementById('root'),p); var detached=document.getElementById('root').children.length;");
        Assert.Equal(1, engine.Evaluate("attached").AsNumber());
        Assert.Equal(0, engine.Evaluate("detached").AsNumber());
    }

    [Fact]
    public void NativeDocumentAndElementPrototypesExposeDomMethods()
    {
        using var engine = new NativeJavaScriptEngine();
        using var document = Folio.Document.Parse("<div id='root'></div>");
        DomBindings.Install(engine, document);
        Assert.Equal("function", engine.Evaluate("typeof Document.prototype.createElement").AsString());
        Assert.Equal("function", engine.Evaluate("typeof Element.prototype.setAttribute").AsString());
        engine.Evaluate("var made=Document.prototype.createElement.call(document,'span'); Element.prototype.setAttribute.call(made,'data-x','ok');");
        Assert.Equal("ok", engine.Evaluate("made.getAttribute('data-x')").AsString());
    }

    [Fact]
    public void ProbeNativeMessageChannelDelivery()
    {
        using var engine = new NativeJavaScriptEngine();
        using var document = Folio.Document.Parse("<div></div>");
        using var loop = new HtmlEventLoop(engine);
        DomBindings.Install(engine, document, eventLoop: loop);
        engine.Evaluate("var hit = 0; var mc = new MessageChannel(); mc.port1.onmessage = function() { hit++; }; mc.port2.start(); mc.port1.start(); mc.port2.postMessage('x');");
        for (var i = 0; i < 8 && engine.Evaluate("hit").AsNumber() == 0; i++) loop.RunOneTurn();
        Assert.Equal(1, engine.Evaluate("hit").AsNumber());
    }

    [Fact]
    public void NativeDomMediaAndCanvasMethodsAreReachable()
    {
        using var engine = new NativeJavaScriptEngine();
        using var document = Folio.Document.Parse("<video id='v'></video><canvas id='c'></canvas>", new FolioOptions { Capabilities = new FeatureCapabilities { Media = true } });
        using var loop = new HtmlEventLoop(engine);
        DomBindings.Install(engine, document, eventLoop: loop);
        Assert.Equal("function", engine.Evaluate("typeof document.getElementById('v').play").AsString());
        Assert.Equal("function", engine.Evaluate("typeof document.getElementById('v').pause").AsString());
        Assert.Equal("number", engine.Evaluate("typeof document.getElementById('v').currentTime").AsString());
        Assert.Equal("function", engine.Evaluate("typeof document.getElementById('c').getContext").AsString());
        Assert.Equal("function", engine.Evaluate("(function(){ with (document) { return typeof v.play; } })()").AsString());
    }

    [Fact]
    public void NativeJavaScriptHonorsLabeledContinue()
    {
        using var engine = new NativeJavaScriptEngine();
        Assert.Equal("0:0,1:0,2:0", engine.Evaluate("var hits=[]; outer: for(var i=0;i<3;i++){for(var j=0;j<3;j++){if(j===1)continue outer; hits.push(i+':'+j);}} hits.join(',');").AsString());
    }

    [Fact]
    public void NativeReactPlacementHonorsLabeledTraversal()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../..", "tests", "conformance-cache", "files"));
        using var document = Folio.Document.Parse("<div id='root'></div>", new FolioOptions { Scripting = ScriptingPolicy.ContentProcess });
        using var engine = new NativeJavaScriptEngine();
        using var loop = new HtmlEventLoop(engine);
        DomBindings.Install(engine, document, eventLoop: loop);
        engine.Evaluate(File.ReadAllText(Path.Combine(root, "react.production.min.js")), "react.production.min.js");
        engine.Evaluate(File.ReadAllText(Path.Combine(root, "react-dom.production.min.js")), "react-dom.production.min.js");
        engine.Evaluate("var rr=ReactDOM.createRoot(document.getElementById('root')); rr.render(React.createElement('span',null,'hello')); ");
        for (var i = 0; i < 12; i++) loop.RunOneTurn();
        Assert.Equal(1, engine.Evaluate("document.getElementById('root').childNodes.length").AsNumber());
        Assert.Equal("SPAN", engine.Evaluate("document.getElementById('root').firstChild.nodeName").AsString());
    }

}
