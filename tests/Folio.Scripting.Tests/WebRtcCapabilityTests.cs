using Folio.Dom;
using Folio.Scripting.Dom;
using Folio.Scripting.Jint;
using Folio.Scripting.Native;

namespace Folio.Scripting.Tests;

public sealed class WebRtcCapabilityTests
{
    [Fact]
    public void MixedIceListRejectsEntirePeerWithoutConsumingQuota()
    {
        using var fixture = new Fixture(true, 1, new HashSet<string> { "turn://allowed.example:3478" }, withLoop: false);
        var result = fixture.Engine.Evaluate("""
            try {
                new RTCPeerConnection({ iceServers: [
                    { urls: 'turn://allowed.example:3478' },
                    { urls: 'turn://allowed.example.evil:3478' }
                ] });
                'accepted';
            } catch (error) { error.name; }
            """);
        Assert.Equal("SecurityError", result.AsString());
        Assert.Equal(0, fixture.State.ActivePeerCount);
        fixture.Engine.Evaluate("new RTCPeerConnection()");
        Assert.Equal(1, fixture.State.ActivePeerCount);
    }

    [Fact]
    public void BufferThresholdCallbackCannotDeliverAfterReentrantRevocation()
    {
        using var fixture = new Fixture(true, 2);
        var control = new HostObjectTemplate("HostRtcControl").DefineMethod("revoke", (_, _, _) =>
        {
            fixture.Context.UpdateCapabilities(FeatureCapabilities.Default);
            fixture.State.UpdateCapabilities();
            fixture.Context.UpdateCapabilities(new FeatureCapabilities { WebRtc = true });
            return ScriptValue.Undefined;
        });
        fixture.Engine.SetGlobalProperty("hostControl", fixture.Engine.CreateHostObject(control, new object()));
        fixture.Connect();
        fixture.Engine.Evaluate("""
            var rejected=false;
            ch.onbufferedamountlow=function(){
                hostControl.revoke();
                try { ch.send('after-revoke'); } catch(e) { rejected=e.name==='InvalidStateError'; }
            };
            ch.send('trigger');
            """);
        fixture.WaitFor("rejected");
        Assert.True(fixture.Engine.Evaluate("got !== 'after-revoke'").AsBoolean());
        Assert.Equal(0, fixture.State.ActivePeerCount);
    }

    [Fact]
    public void DeniedConstructionReportsCapabilityAndDoesNotAcquirePeer()
    {
        using var fixture = new Fixture(false, 1);
        Assert.ThrowsAny<Exception>(() => fixture.Engine.Evaluate("new RTCPeerConnection()"));
        Assert.Equal(0, fixture.State.ActivePeerCount);
        Assert.Equal(1, fixture.Denials);
    }

    [Fact]
    public void QuotaIsReleasedByCloseAndRetainedReferencesDieOnRevocation()
    {
        using var fixture = new Fixture(true, 1);
        fixture.Engine.Evaluate("var first = new RTCPeerConnection(); first.close(); var second = new RTCPeerConnection();");
        Assert.Equal(1, fixture.State.ActivePeerCount);
        fixture.Context.UpdateCapabilities(new Folio.FeatureCapabilities { WebRtc = false });
        fixture.State.UpdateCapabilities();
        Assert.Equal(0, fixture.State.ActivePeerCount);
        AssertAsyncRejected(fixture, "first.createOffer()");
        AssertAsyncRejected(fixture, "second.createOffer()");
    }

    [Fact]
    public void RetainedConstructorCannotForgeAuthorityAfterRegrant()
    {
        using var fixture = new Fixture(true, 2);
        fixture.Engine.Evaluate("var Constructor = RTCPeerConnection; var first = new Constructor(); globalThis.__folio_webrtc_authority = { acquire: function() { throw new Error('forged'); } }; ");
        fixture.Context.UpdateCapabilities(new Folio.FeatureCapabilities { WebRtc = false });
        fixture.State.UpdateCapabilities();
        fixture.Context.UpdateCapabilities(new Folio.FeatureCapabilities { WebRtc = true });
        fixture.State.UpdateCapabilities();
        fixture.Engine.Evaluate("var second = new Constructor();");
        Assert.Equal(1, fixture.State.ActivePeerCount);
        AssertAsyncRejected(fixture, "first.createOffer()");
        Assert.True(fixture.Engine.Evaluate("second.connectionState === 'new'").AsBoolean());
    }

    [Fact]
    public void OriginAllowlistIsCheckedByNativeAuthority()
    {
        using var fixture = new Fixture(true, 2, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "turn://allowed.example:3478" }, withLoop: false);
        fixture.Engine.Evaluate("new RTCPeerConnection({ iceServers: [{ urls: 'turn://allowed.example:3478' }] })");
        Assert.ThrowsAny<Exception>(() => fixture.Engine.Evaluate("new RTCPeerConnection({ iceServers: [{ urls: 'turn://denied.example:3478' }] })"));
        Assert.Equal(1, fixture.State.ActivePeerCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LoopbackPeerNegotiationDeliversDataAndStats(bool native)
    {
        using var fixture = new Fixture(true, 2, native: native);
        fixture.Connect();
        fixture.Engine.Evaluate("""
            var stats=null;
            ch.send('hello');
            a.getStats().then(function(report){ stats=report; });
            """);
        fixture.WaitFor("got==='hello' && stats!==null");
        Assert.True(fixture.Engine.Evaluate("stats.get('pc').connectionState==='connected' && stats.get('data-channels').dataChannelsOpened===1").AsBoolean());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnswerAndCandidateCannotConnectWithoutOwnerEventLoop(bool native)
    {
        using var fixture = new Fixture(true, 1, withLoop: false, native: native);
        fixture.Engine.Evaluate("""
            var peer=new RTCPeerConnection(), changes=0, channelError='';
            peer.onconnectionstatechange=peer.oniceconnectionstatechange=function(){ changes++; };
            try { peer.createDataChannel('local'); } catch(e) { channelError=e.name; }
            """);
        AssertAsyncRejected(fixture, "peer.setRemoteDescription({type:'answer',sdp:''})");
        AssertAsyncRejected(fixture, "peer.setRemoteDescription({type:'answer',sdp:'v=0'})");
        fixture.Engine.Evaluate("peer.addIceCandidate(null)");
        fixture.Engine.PerformMicrotaskCheckpoint();
        Assert.Equal("InvalidStateError", fixture.Engine.Evaluate("channelError").AsString());
        Assert.True(fixture.Engine.Evaluate("changes===0 && peer.remoteDescription===null && peer.connectionState==='new' && peer.iceConnectionState==='new'").AsBoolean());
    }

    [Fact]
    public void OffersContainAStableSessionDescription()
    {
        using var fixture = new Fixture(true, 1);
        fixture.Engine.Evaluate("var peer=new RTCPeerConnection();peer.createDataChannel('chat');var offerSdp='';peer.createOffer().then(o=>offerSdp=o.sdp);");
        fixture.Engine.PerformMicrotaskCheckpoint();
        var sdp = fixture.Engine.Evaluate("offerSdp").AsString();
        Assert.Contains("v=0", sdp);
        Assert.Contains("m=application", sdp);
    }

    [Fact]
    public void ClosingRecipientInvalidatesOwnedChannels()
    {
        using var fixture = new Fixture(true, 2);
        fixture.Connect();
        fixture.Engine.Evaluate("""
            var second=a.createDataChannel('second'), reply=null;
            ch.onmessage=function(e){ reply=e.data; };
            incoming.send('return');
            """);
        fixture.WaitFor("reply==='return' && second.readyState==='open' && other!==null");
        fixture.Engine.Evaluate("b.close()");
        Assert.True(fixture.Engine.Evaluate("incoming.readyState==='closed' && other.readyState==='closed'").AsBoolean());
        Assert.ThrowsAny<Exception>(() => fixture.Engine.Evaluate("incoming.send('after-close')"));
        Assert.ThrowsAny<Exception>(() => fixture.Engine.Evaluate("other.send('after-close')"));
        fixture.Engine.Evaluate("a.close()");
        Assert.True(fixture.Engine.Evaluate("ch.readyState==='closed' && second.readyState==='closed'").AsBoolean());
        Assert.Equal(0, fixture.State.ActivePeerCount);
    }

    [Fact]
    public void NativeRevocationClosesDespiteScriptMonkeypatches()
    {
        using var fixture = new Fixture(true, 1);
        fixture.Engine.Evaluate("var peer=new RTCPeerConnection(); var channel=peer.createDataChannel('x'); peer.close=function(){}; channel.close=function(){};");
        fixture.Context.UpdateCapabilities(new Folio.FeatureCapabilities { WebRtc = false });
        fixture.State.UpdateCapabilities();
        Assert.True(fixture.Engine.Evaluate("peer.connectionState === 'closed' && channel.readyState === 'closed'").AsBoolean());
        Assert.Equal(0, fixture.State.ActivePeerCount);
    }

    [Fact]
    public void ChannelOwnershipAndRetirementArePrivate()
    {
        using var fixture = new Fixture(true, 2);
        fixture.Engine.Evaluate("var owner=new RTCPeerConnection(), other=new RTCPeerConnection(); var channel=owner.createDataChannel('x'); channel._connection=other; owner._dataChannels=[]; channel.close=function(){}; WeakMap.prototype.get=function(){return null;};");
        fixture.Context.UpdateCapabilities(new Folio.FeatureCapabilities { WebRtc = false });
        fixture.State.UpdateCapabilities();
        Assert.True(fixture.Engine.Evaluate("(function(){ try { channel.send('forged'); return false; } catch (_) { return owner.connectionState === 'closed' && channel.readyState === 'closed'; } })()").AsBoolean());
        Assert.Equal(0, fixture.State.ActivePeerCount);
    }

    private sealed class Fixture : IDisposable
    {
        public IScriptEngine Engine { get; }
        private readonly HtmlEventLoop? _loop;
        public Document Document { get; }
        public DomContext Context { get; }
        public WebRtcBindingState State { get; }
        public int Denials { get; private set; }

        public Fixture(bool granted, int maxPeers, IReadOnlySet<string>? origins = null, bool withLoop = true, bool native = false)
        {
            Engine = native ? new NativeJavaScriptEngine() : new JintScriptEngine();
            _loop = withLoop ? new HtmlEventLoop(Engine) : null;
            Document = Document.Parse("<html></html>", new Folio.FolioOptions());
            DomBindings.Install(Engine, Document, eventLoop: _loop);
            var capabilities = new Folio.FeatureCapabilities { WebRtc = granted };
            Context = new DomContext(Engine, Document.Node, capabilities: capabilities, maxWebRtcConnections: maxPeers, webRtcAllowedOrigins: origins) { OwnerEventLoop = _loop };
            Document.Node.DiagnosticSink = diagnostic => { if (diagnostic.Code == DiagnosticCode.CapabilityDenied) Denials++; };
            State = WebRtcBindings.Install(Engine, Context);
        }

        public void Connect()
        {
            Engine.Evaluate("""
                var a=new RTCPeerConnection(), b=new RTCPeerConnection(), ch=a.createDataChannel('chat');
                var incoming=null, other=null, got=null, error='';
                b.ondatachannel=function(e){
                    if(e.channel.label==='chat') incoming=e.channel;
                    else other=e.channel;
                    e.channel.onmessage=function(event){ got=event.data; };
                };
                a.createOffer().then(function(o){return a.setLocalDescription(o).then(function(){return b.setRemoteDescription(o);});})
                  .then(function(){return b.createAnswer();})
                  .then(function(answer){return b.setLocalDescription(answer).then(function(){return a.setRemoteDescription(answer);});})
                  .catch(function(e){error=String(e);});
                """);
            WaitFor("a.connectionState==='connected' && b.connectionState==='connected' && ch.readyState==='open' && incoming!==null");
        }

        public void WaitFor(string condition)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromSeconds(5))
            {
                Engine.PerformMicrotaskCheckpoint();
                _loop!.RunOneTurn();
                Assert.Equal("", Engine.Evaluate("error").AsString());
                if (Engine.Evaluate(condition).AsBoolean()) return;
                Thread.Sleep(10);
            }
            Assert.Fail($"Timed out waiting for {condition}");
        }

        public void Dispose()
        {
            State.Dispose();
            DomBindings.Dispose(Engine);
            _loop?.Dispose();
            Engine.Dispose();
            Document.Dispose();
        }
    }

    private static void AssertAsyncRejected(Fixture fixture, string expression)
    {
        fixture.Engine.Evaluate($"asyncRejected=false; Promise.resolve().then(function(){{ return {expression}; }}).then(function(){{ asyncRejected=false; }}, function(){{ asyncRejected=true; }});");
        fixture.Engine.PerformMicrotaskCheckpoint();
        fixture.Engine.PerformMicrotaskCheckpoint();
        Assert.True(fixture.Engine.Evaluate("asyncRejected").AsBoolean());
    }
}
