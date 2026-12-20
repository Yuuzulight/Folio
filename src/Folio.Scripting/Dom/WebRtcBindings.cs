using System.Text;
using Folio;
using Folio.Scripting.Rtc;
using Folio.Scripting.Ipc;

namespace Folio.Scripting.Dom;

internal sealed class WebRtcDocumentScope
{
    private readonly object _gate = new();
    private readonly int _maxConnections;
    private int _activeConnections;

    public RtcMediaBudget MediaBudget { get; }

    public WebRtcDocumentScope(int maxConnections, TimeProvider? time = null)
    {
        _maxConnections = Math.Max(0, maxConnections);
        MediaBudget = new RtcMediaBudget(time);
    }

    public bool TryAcquireConnection()
    {
        lock (_gate)
        {
            if (_activeConnections >= _maxConnections) return false;
            _activeConnections++;
            return true;
        }
    }

    public void ReleaseConnection()
    {
        lock (_gate)
        {
            _activeConnections = Math.Max(0, _activeConnections - 1);
        }
    }

    public int ActiveConnections { get { lock (_gate) return _activeConnections; } }
}

internal sealed class WebRtcBindingState : IDisposable
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<FolioOptions, WebRtcDocumentScope> DocumentScopes = new();

    // Scopes are keyed on FolioOptions identity: a root document and the child options IframeState builds for it
    // share one scope only because the child is explicitly associated via AssociateScope. The time and maxConnections
    // arguments apply only when the scope is first created for an options instance; later calls ignore them.
    internal static WebRtcDocumentScope GetOrCreateScope(FolioOptions options, TimeProvider? time = null, int? maxConnections = null) =>
        DocumentScopes.GetValue(options, opt => new WebRtcDocumentScope(maxConnections ?? opt.Limits.MaxWebRtcConnections, time));

    internal static void AssociateScope(FolioOptions options, WebRtcDocumentScope scope)
    {
        DocumentScopes.Remove(options);
        DocumentScopes.Add(options, scope);
    }

    private readonly IScriptEngine _engine;
    internal readonly DomContext _context;
    private readonly WebRtcDocumentScope _scope;
    private readonly object _gate = new();
    private readonly Dictionary<long, PeerLease> _peers = [];
    internal const int MaxDeliveryEvents = 256;
    internal const int MaxDeliveryBytes = 1024 * 1024;
    internal const double MaxMessagesPerSecond = 1000;
    internal const double BurstMessages = 256;
    internal TimeProvider Clock { get; set; } = TimeProvider.System;
    private readonly LinkedList<Delivery> _deliveries = new();
    private int _deliveryCount;
    private int _deliveryBytes;
    private bool _deliveryScheduled;
    private bool _deliveryStopped;
    private sealed record Delivery(PeerLease Peer, Action? Callback, int Bytes);
    private long _nextId;
    private bool _disposed;
    // Shared media budget across top-level document and all iframes.
    internal RtcMediaBudget MediaBudget => _scope.MediaBudget;
    private readonly object _audioGate = new();
    private readonly Dictionary<long, RemoteVideoSink> _videoSinks = [];
    private long _nextVideoId;

    /// <summary>The newest decoded frame of one remote video track. A media element polls it when it paints, like a capture frame.</summary>
    private sealed class RemoteVideoSink
    {
        private readonly object _gate = new();
        private MediaCaptureVideoFrame? _latest;
        internal void Set(MediaCaptureVideoFrame frame) { lock (_gate) _latest = frame; }
        internal MediaCaptureVideoFrame? Latest { get { lock (_gate) return _latest; } }
    }

    /// <summary>
    /// For a track script holds: whether it is a remote WebRTC video track (token in <c>_remoteVideoToken</c>) and its newest frame.
    /// A remote track without a frame yet presents black, never the compatibility gradient.
    /// </summary>
    internal (bool Remote, MediaCaptureVideoFrame? Frame) RemoteVideo(ScriptValue token)
    {
        if (!token.IsNumber) return (false, null);
        var number = token.AsNumber();
        if (!(number >= 1 && number < 1e15)) return (false, null);
        RemoteVideoSink? sink;
        lock (_gate) _videoSinks.TryGetValue((long)number, out sink);
        return sink is null ? (false, null) : (true, sink.Latest is { IsValid: true } frame ? frame : null);
    }

    private void RemoveVideoSinks(PeerLease lease)
    {
        lock (_gate) foreach (var id in lease.VideoSinkIds) _videoSinks.Remove(id);
    }
    internal int ActivePeerCount { get { lock (_gate) return _peers.Count; } }
    internal string GetDiagnostics()
    {
        PeerLease[] peers;
        lock (_gate) peers = _peers.Values.ToArray();
        return string.Join("; ", peers.Select(peer => $"peer={peer.Id},ice={peer.Controller.IceConnectionState},dtls={peer.Controller.Dtls.State},sctp=[{peer.Controller.Sctp.GetDiagnostics()}]"));
    }
    internal WebRtcBindingState(IScriptEngine engine, DomContext context, WebRtcDocumentScope? scope = null)
    {
        _engine = engine;
        _context = context;
        _scope = scope ?? (context.ParentOptions is { } options ? GetOrCreateScope(options, maxConnections: context.MaxWebRtcConnections) : new WebRtcDocumentScope(context.MaxWebRtcConnections));
    }
    private bool PermissionGranted() => !_disposed && _context.Capabilities.WebRtc && !_context.ScriptFeaturesDisposed;
    private void EnsurePermission() { if (!PermissionGranted()) { _context.CheckCapability("WebRTC", false); throw WebIdlException.DomException("NotSupportedError", "WebRTC is disabled by the host."); } }

    internal ScriptValue Acquire(ReadOnlySpan<ScriptValue> endpoints)
    {
        EnsurePermission();
        var servers = ValidateIceServers(endpoints);
        lock (_gate)
        {
            if (_disposed || _deliveryStopped) throw WebIdlException.DomException("InvalidStateError", "The document is closed.");
            if (!_scope.TryAcquireConnection()) throw WebIdlException.DomException("QuotaExceededError", "The WebRTC peer connection limit has been exceeded.");
            PeerLease? lease = null;
            try
            {
                lease = new PeerLease(this, ++_nextId, servers);
                _peers.Add(lease.Id, lease);
                return _engine.CreateHostObject(PeerTemplate, lease);
            }
            catch
            {
                if (lease is not null) _peers.Remove(lease.Id);
                _scope.ReleaseConnection();
                lease?.Dispose();
                throw;
            }
        }
    }

    private const int MaxTurnCredentialLength = 255;

    private string[] ValidateIceServers(ReadOnlySpan<ScriptValue> endpoints)
    {
        if (endpoints.Length > ContentHostPolicy.MaxOrigins)
            throw WebIdlException.DomException("QuotaExceededError", "Too many ICE servers.");
        var servers = new List<string>(endpoints.Length);
        var totalLength = 0;
        foreach (var value in endpoints)
        {
            var entry = value.AsString() ?? "";
            // TURN credentials travel after the URL; only the URL is matched against the host allowlist.
            var endpoint = IceAgent.UrlOf(entry);
            if (entry.Length > ContentHostPolicy.MaxOriginLength + 2 * MaxTurnCredentialLength + 2 ||
                (totalLength += endpoint.Length) > ContentHostPolicy.MaxOriginsLength || endpoint.Length > ContentHostPolicy.MaxOriginLength)
                throw WebIdlException.DomException("QuotaExceededError", "The ICE server list exceeds its size limit.");
            if (!_context.WebRtcAllowedOrigins.Any(origin => string.Equals(origin.TrimEnd('/'), endpoint, StringComparison.OrdinalIgnoreCase)))
                throw WebIdlException.DomException("SecurityError", "The ICE server is not allowed by the host.");
            // Credentials exist only on turn: entries; a separator anywhere in a stun: entry is a forged or confused one.
            if (entry.Length != endpoint.Length && endpoint.StartsWith("stun", StringComparison.OrdinalIgnoreCase))
                throw WebIdlException.DomException("SyntaxError", "STUN servers take no credentials.");
            if (IceAgent.TryParseTurnServer(entry, out _, out _, out var username, out var credential, out _))
            {
                if (Encoding.UTF8.GetByteCount(username) > MaxTurnCredentialLength || Encoding.UTF8.GetByteCount(credential) > MaxTurnCredentialLength)
                    throw WebIdlException.DomException("QuotaExceededError", "The TURN credentials exceed their size limit.");
            }
            else if (!IceAgent.TryParseStunServer(endpoint, out _, out _))
                throw WebIdlException.DomException("NotSupportedError", "Only IPv4 UDP STUN and TURN servers are supported by the document transport.");
            if (!servers.Contains(entry, IceAgent.ServerEntryComparer.Instance)) servers.Add(entry);
        }
        return servers.ToArray();
    }

    private void ConfigureIceServers(ScriptValue value, ReadOnlySpan<ScriptValue> endpoints)
    {
        if (!IsLive(value) || !_engine.TryGetHostTarget(value, out var target) || target is not PeerLease peer)
            throw WebIdlException.DomException("InvalidStateError", "The WebRTC connection is closed.");
        if (!peer.Controller.Ice.TrySetIceServers(ValidateIceServers(endpoints)))
            throw WebIdlException.DomException("InvalidModificationError", "Changing ICE servers after gathering requires an ICE restart.");
    }

    internal bool IsLive(ScriptValue value)
    {
        if (!_engine.TryGetHostTarget(value, out var target) || target is not PeerLease lease || !ReferenceEquals(lease.Owner, this)) return false;
        if (!_context.CheckCapability("WebRTC", PermissionGranted())) return false;
        lock (_gate) return IsDeliverable(lease);
    }

    internal void Register(ScriptValue value, ScriptValue callback)
    {
        if (!callback.IsFunction || !_engine.TryGetHostTarget(value, out var target) || target is not PeerLease lease || !ReferenceEquals(lease.Owner, this)) return;
        lock (_gate) if (!_disposed && _peers.TryGetValue(lease.Id, out var current) && PermissionGranted()) current.CloseCallback = callback;
    }

    internal void RegisterTransport(ScriptValue value, ScriptValue callback)
    {
        if (!callback.IsFunction || !_engine.TryGetHostTarget(value, out var target) || target is not PeerLease lease ||
            !ReferenceEquals(lease.Owner, this)) return;
        lock (_gate)
        {
            if (!PermissionGranted() || !_peers.ContainsKey(lease.Id) || lease.TransportRegistered) return;
            lease.TransportRegistered = true;
            lease.TransportCallback = callback;
        }
        lease.Controller.OnConnectionStateChange += state => QueueTransportState(lease, "connectionState", state);
        lease.Controller.OnIceConnectionStateChange += state => QueueTransportState(lease, "iceConnectionState", state);
        lease.Controller.OnIceGatheringStateChange += state =>
        {
            if (state == "complete") PublishLocalCandidates(lease);
        };
        lease.Controller.OnRemoteTrack += track =>
        {
            long videoId = 0;
            if (track.Kind == "video")
            {
                // Decoded remote video goes to a host-side sink; script only ever sees a token. Frames are shown only to a document that
                // holds the same Media grant a <video> element needs.
                var sink = new RemoteVideoSink();
                lock (_gate)
                    if (!_disposed && _peers.ContainsKey(lease.Id)) { videoId = ++_nextVideoId; _videoSinks[videoId] = sink; lease.VideoSinkIds.Add(videoId); }
                if (videoId != 0)
                {
                    track.VideoFrame += frame => { if (PermissionGranted() && _context.Capabilities.Media) sink.Set(frame); };
                    track.Ended += () => sink.Set(default);
                }
            }
            // Decoded remote audio goes straight to the host output, never through script. It needs the same grants as an
            // autoplaying media element, because no user gesture started it.
            track.AudioFrame += frame =>
            {
                if (_disposed || _context.MediaAudioOutput is not { } output || !_context.Capabilities.Media ||
                    !_context.Capabilities.Sound || !_context.Capabilities.AllowSoundAutoplay) return;
                lock (_audioGate) output.Submit(frame);
            };
            var kind = track.Kind; var trackMid = track.Mid ?? "";
            QueuePeer(lease, () => _engine.Call(lease.TransportCallback, ScriptValue.Undefined,
                [ScriptValue.FromString("track"), ScriptValue.FromString(kind), ScriptValue.FromString(trackMid), ScriptValue.FromNumber(videoId)]), 2 * (kind.Length + trackMid.Length) + 8);
        };
        lease.Controller.OnDataChannel += channel =>
        {
            var wrapped = new ChannelLease(this, lease, channel);
            QueuePeer(lease, () => _engine.Call(lease.TransportCallback, ScriptValue.Undefined,
                [ScriptValue.FromString("datachannel"), _engine.CreateHostObject(ChannelTemplate, wrapped)]),
                2 * (channel.Label.Length + channel.Protocol.Length));
        };
    }

    private void QueueTransportState(PeerLease lease, string kind, string state) => QueuePeer(lease, () =>
        _engine.Call(lease.TransportCallback, ScriptValue.Undefined,
            [ScriptValue.FromString(kind), ScriptValue.FromString(state)]), 2 * (kind.Length + state.Length));

    private void PublishLocalCandidates(PeerLease lease)
    {
        if (_context.OwnerEventLoop is null) return;
        lock (_gate)
        {
            // Offer/answer creation can finish gathering before a local description selects the transport.
            if (!IsDeliverable(lease) || lease.LocalCandidatesPublished ||
                lease.Controller.IceGatheringState != "complete" ||
                lease.Controller.LocalDescription is not { Type: "offer" or "answer" } description ||
                description.TransportMedia() is not { } media)
                return;

            lease.LocalCandidatesPublished = true;
            var mid = media.Mid;
            var index = description.Media.IndexOf(media);
            QueueTransportState(lease, "iceGatheringState", "gathering");
            foreach (var candidate in lease.Controller.Ice.LocalCandidates)
            {
                var sdp = candidate.ToSdp();
                var usernameFragment = candidate.UsernameFragment;
                QueuePeer(lease, () => _engine.Call(lease.TransportCallback, ScriptValue.Undefined,
                    [ScriptValue.FromString("icecandidate"), ScriptValue.FromString(sdp), ScriptValue.FromString(mid),
                        ScriptValue.FromNumber(index), ScriptValue.FromString(usernameFragment)]),
                    2 * (sdp.Length + (mid?.Length ?? 0) + (usernameFragment?.Length ?? 0)));
            }
            QueueTransportState(lease, "iceGatheringState", "complete");
            QueuePeer(lease, () => _engine.Call(lease.TransportCallback, ScriptValue.Undefined,
                [ScriptValue.FromString("icecandidate"), ScriptValue.Null]));
        }
    }

    private bool IsDeliverable(PeerLease peer) => PermissionGranted() && !_deliveryStopped &&
        !peer.DeliveryOverflow && _peers.ContainsKey(peer.Id);

    /// <summary>The bucket belongs to the peer, so a flooding peer exhausts and retires only itself. Called under <c>_gate</c>.</summary>
    private bool TryTakeMessageToken(PeerLease peer)
    {
        var now = Clock.GetTimestamp();
        if (!peer.HasMessageStamp)
        {
            peer.HasMessageStamp = true;
            peer.LastMessageStamp = now;
        }
        var seconds = (now - peer.LastMessageStamp) / (double)Clock.TimestampFrequency;
        peer.LastMessageStamp = now;
        peer.MessageTokens = Math.Min(BurstMessages, peer.MessageTokens + seconds * MaxMessagesPerSecond);
        if (peer.MessageTokens < 1) return false;
        peer.MessageTokens -= 1;
        return true;
    }

    private void QueuePeer(PeerLease peer, Action action, int bytes = 0, bool isMessage = false)
    {
        var loop = _context.OwnerEventLoop;
        if (loop is null) return;
        lock (_gate)
        {
            if (!IsDeliverable(peer)) return;
            if (_deliveryCount >= MaxDeliveryEvents || bytes > MaxDeliveryBytes - _deliveryBytes || (isMessage && !TryTakeMessageToken(peer)))
            {
                peer.DeliveryOverflow = true;
                RemoveDeliveries(peer);
                // One terminal notification per registered peer. Its slot is
                // released only when the owner loop processes it or closes the peer.
                _deliveries.AddLast(new Delivery(peer, null, 0));
            }
            else
            {
                _deliveries.AddLast(new Delivery(peer, action, bytes));
                _deliveryCount++;
                _deliveryBytes += bytes;
            }
            if (_deliveryScheduled) return;
            _deliveryScheduled = true;
        }
        ScheduleDelivery(loop);
    }

    private void ScheduleDelivery(HtmlEventLoop loop)
    {
        try { loop.QueueTask(TaskSource.Generic, () => DeliverOne(loop), "WebRTC delivery"); }
        catch (ObjectDisposedException)
        {
            lock (_gate)
            {
                _deliveryStopped = true;
                RemoveDeliveries(null);
                _deliveryScheduled = false;
            }
        }
    }

    private void DeliverOne(HtmlEventLoop loop)
    {
        Delivery delivery;
        bool deliver;
        lock (_gate)
        {
            if (_deliveries.First is not { } first)
            {
                _deliveryScheduled = false;
                return;
            }
            delivery = first.Value;
            _deliveries.RemoveFirst();
            if (delivery.Callback is null)
            {
                if (_peers.Remove(delivery.Peer.Id))
                {
                    _scope.ReleaseConnection();
                    deliver = PermissionGranted();
                }
                else deliver = false;
            }
            else deliver = IsDeliverable(delivery.Peer);
        }
        try
        {
            if (delivery.Callback is { } callback)
            {
                if (deliver) callback();
            }
            else
            {
                try
                {
                    if (deliver && delivery.Peer.CloseCallback.IsFunction)
                        _engine.Call(delivery.Peer.CloseCallback, ScriptValue.Undefined, []);
                }
                finally { delivery.Peer.Dispose(); }
            }
        }
        finally
        {
            bool schedule;
            lock (_gate)
            {
                ReleaseDelivery(delivery);
                schedule = _deliveryScheduled = _deliveries.Count != 0;
            }
            if (schedule) ScheduleDelivery(loop);
        }
    }

    private void ReleaseDelivery(Delivery delivery)
    {
        if (delivery.Callback is null) return;
        _deliveryCount--;
        _deliveryBytes -= delivery.Bytes;
    }

    private void RemoveDeliveries(PeerLease? peer)
    {
        var node = _deliveries.First;
        while (node is not null)
        {
            var next = node.Next;
            if (peer is null || node.Value.Peer == peer)
            {
                ReleaseDelivery(node.Value);
                _deliveries.Remove(node);
            }
            node = next;
        }
    }

    private ScriptValue CreateChannel(ScriptValue value, string label, string protocol)
    {
        EnsurePermission();
        if (_context.OwnerEventLoop is null || !_engine.TryGetHostTarget(value, out var target) || target is not PeerLease peer ||
            !ReferenceEquals(peer.Owner, this) || !IsLive(value))
            throw WebIdlException.DomException("InvalidStateError", "No live WebRTC transport.");
        var channel = peer.Controller.CreateDataChannel(label, protocol);
        return _engine.CreateHostObject(ChannelTemplate, new ChannelLease(this, peer, channel));
    }

    internal sealed class ChannelLease
    {
        internal WebRtcBindingState Owner { get; }
        internal PeerLease Peer { get; }
        internal SctpDataChannel.ChannelState Channel { get; }
        internal ScriptValue Callback;
        internal ChannelLease(WebRtcBindingState owner, PeerLease peer, SctpDataChannel.ChannelState channel)
        {
            Owner = owner; Peer = peer; Channel = channel;
            channel.OnOpen += () => Notify("open", null);
            channel.OnClose += () => Notify("close", null);
            channel.OnMessage += value => Notify("message", value);
            channel.OnBufferedAmountLow += () => Notify("bufferedamountlow", null);
        }
        internal void Notify(string kind, object? value) => Owner.QueuePeer(Peer, () =>
        {
            if (!Callback.IsFunction) return;
            var payload = value is string text ? ScriptValue.FromString(text)
                : value is byte[] bytes ? Owner._engine.CreateArrayBuffer(bytes) : ScriptValue.Undefined;
            Owner._engine.Call(Callback, ScriptValue.Undefined, [ScriptValue.FromString(kind), payload]);
        }, value switch { string text => 2 * text.Length, byte[] bytes => bytes.Length, _ => 0 }, isMessage: kind == "message");
        internal void Send(ScriptValue value)
        {
            lock (Owner._gate)
                if (!Owner.IsDeliverable(Peer))
                    throw WebIdlException.DomException("InvalidStateError", "WebRTC peer is closed.");
            if (value.IsString) { Channel.Send(value.AsString() ?? ""); return; }
            if (!Owner._engine.TryGetBufferSourceInfo(value, out var info))
                throw new ArgumentException("Data channel send requires a string or attached buffer source.");
            if (info.ByteLength > Channel.MaximumMessageSize)
                throw new ArgumentException("Data channel message exceeds the negotiated SCTP size.");
            var bytes = new byte[info.ByteLength];
            if (!Owner._engine.TryCopyBufferSource(value, 0, bytes))
                throw new ArgumentException("Cannot read data channel buffer source.");
            Channel.Send(bytes);
        }
    }

    private static readonly HostObjectTemplate ChannelTemplate = new HostObjectTemplate("RTCDataChannelTransport")
        .DefineProperty("label", (target, _) => ScriptValue.FromString(((ChannelLease)target).Channel.Label))
        .DefineProperty("protocol", (target, _) => ScriptValue.FromString(((ChannelLease)target).Channel.Protocol))
        .DefineProperty("id", (target, _) => ScriptValue.FromNumber(((ChannelLease)target).Channel.Id))
        .DefineProperty("readyState", (target, _) => ScriptValue.FromString(((ChannelLease)target).Channel.ReadyState))
        .DefineProperty("bufferedAmount", (target, _) => ScriptValue.FromNumber(((ChannelLease)target).Channel.BufferedAmount))
        .DefineProperty("bufferedAmountLowThreshold", (target, _) => ScriptValue.FromNumber(((ChannelLease)target).Channel.BufferedAmountLowThreshold),
            (target, _, value) => ((ChannelLease)target).Channel.BufferedAmountLowThreshold = (uint)value.AsNumber())
        .DefineMethod("register", (target, _, args) =>
        {
            var lease = (ChannelLease)target;
            if (args.Length > 0 && args[0].IsFunction)
            {
                lease.Callback = args[0];
                if (lease.Channel.ReadyState == "open") lease.Notify("open", null);
            }
            return ScriptValue.Undefined;
        })
        .DefineMethod("send", (target, _, args) => { ((ChannelLease)target).Send(args.Length > 0 ? args[0] : ScriptValue.Undefined); return ScriptValue.Undefined; })
        .DefineMethod("close", (target, _, _) => { ((ChannelLease)target).Channel.Close(); return ScriptValue.Undefined; });

    internal void Release(ScriptValue value)
    {
        if (!_engine.TryGetHostTarget(value, out var target) || target is not PeerLease lease || !ReferenceEquals(lease.Owner, this)) return;
        bool removed;
        lock (_gate)
        {
            removed = _peers.Remove(lease.Id);
            if (removed) _scope.ReleaseConnection();
            RemoveDeliveries(lease);
        }
        if (removed) lease.Dispose();
    }

    internal bool AllowOrigin(string value)
    {
        if (!PermissionGranted() || !Uri.TryCreate(value, UriKind.Absolute, out var uri)) return false;
        var origin = uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        return _context.WebRtcAllowedOrigins.Contains(origin) || _context.WebRtcAllowedOrigins.Contains(value.TrimEnd('/'));
    }

    internal string CreateOffer(ScriptValue value, bool hasDataChannels, int audioCount, int videoCount, int audioReceivers, int videoReceivers)
    {
        if (!_engine.TryGetHostTarget(value, out var target) || target is not PeerLease lease || !ReferenceEquals(lease.Owner, this))
            return "";
        return lease.Controller.CreateOfferAsync(hasDataChannels, audioCount, videoCount, audioReceivers, videoReceivers).GetAwaiter().GetResult();
    }

    /// <summary>Feeds a granted camera or microphone track to the next sender of this peer. The reader honours the track's enabled/muted/ended state.</summary>
    internal void AttachSender(ScriptValue value, ScriptValue captureToken, string? kind = null)
    {
        if (_context.OwnerEventLoop is null || !PermissionGranted() ||
            !_engine.TryGetHostTarget(value, out var target) || target is not PeerLease lease || !ReferenceEquals(lease.Owner, this)) return;
        if (kind == "video" || (kind is null && _context.CaptureState?.TrackKind(captureToken) == "video"))
        {
            if (_context.CaptureState?.OpenVideoReader(captureToken) is not { } videoReader) return;
            if (!lease.AttachVideoReader(videoReader)) videoReader.Dispose();
        }
        else
        {
            if (_context.CaptureState?.OpenAudioReader(captureToken) is not { } reader) return;
            if (!lease.AttachReader(reader)) reader.Dispose();
        }
    }

    internal string CreateAnswer(ScriptValue value, bool hasDataChannels, int audioCount, int videoCount)
    {
        if (!_engine.TryGetHostTarget(value, out var target) || target is not PeerLease lease || !ReferenceEquals(lease.Owner, this))
            return "";
        return lease.Controller.CreateAnswerAsync(hasDataChannels, audioCount, videoCount).GetAwaiter().GetResult();
    }

    internal void SetLocalDescription(ScriptValue value, string type, string sdp)
    {
        if (_engine.TryGetHostTarget(value, out var target) && target is PeerLease lease && ReferenceEquals(lease.Owner, this))
        {
            try { lease.Controller.SetLocalDescription(type, sdp); }
            catch (Exception error) when (error is InvalidDataException or NotSupportedException or InvalidOperationException or FormatException or ArgumentException)
            { throw WebIdlException.DomException("OperationError", "The session description could not be applied."); }
            PublishLocalCandidates(lease);
        }
    }

    internal void SetRemoteDescription(ScriptValue value, string type, string sdp)
    {
        if (_engine.TryGetHostTarget(value, out var target) && target is PeerLease lease && ReferenceEquals(lease.Owner, this))
            try { lease.Controller.SetRemoteDescription(type, sdp); }
            catch (Exception error) when (error is InvalidDataException or NotSupportedException or InvalidOperationException or FormatException or ArgumentException)
            { throw WebIdlException.DomException("OperationError", "The session description could not be applied."); }
    }

    internal void AddIceCandidate(ScriptValue value, string candidate)
    {
        if (_engine.TryGetHostTarget(value, out var target) && target is PeerLease lease && ReferenceEquals(lease.Owner, this))
            lease.Controller.AddIceCandidate(candidate);
    }

    internal void UpdateCapabilities() { if (!PermissionGranted()) CloseAll(); }

    internal void CloseAll()
    {
        PeerLease[] peers;
        lock (_gate)
        {
            peers = _peers.Values.ToArray();
            _peers.Clear();
            for (var i = 0; i < peers.Length; i++) _scope.ReleaseConnection();
            RemoveDeliveries(null);
            foreach (var peer in peers) peer.Released = true;
        }
        foreach (var peer in peers)
        {
            var cb = peer.CloseCallback;
            peer.CloseCallback = ScriptValue.Undefined;
            if (cb.IsFunction)
            {
                try { _engine.Call(cb, ScriptValue.Undefined, []); } catch { }
            }
            peer.Dispose();
        }
    }

    public void Dispose() { lock (_gate) _disposed = true; CloseAll(); }

    private static readonly HostObjectTemplate PeerTemplate = new("RTCPeerConnectionLease");
    internal sealed class PeerLease(WebRtcBindingState owner, long id, string[] servers) : IDisposable
    {
        internal WebRtcBindingState Owner { get; } = owner;
        internal long Id { get; } = id;
        internal bool Released { get; set; }
        internal bool DeliveryOverflow { get; set; }
        internal double MessageTokens { get; set; } = BurstMessages;
        internal long LastMessageStamp { get; set; }
        internal bool HasMessageStamp { get; set; }
        internal ScriptValue CloseCallback { get; set; } = ScriptValue.Undefined;
        internal bool TransportRegistered { get; set; }
        internal bool LocalCandidatesPublished { get; set; }
        internal List<long> VideoSinkIds { get; } = [];
        internal ScriptValue TransportCallback { get; set; } = ScriptValue.Undefined;
        internal RtcPeerConnectionController Controller { get; } = new(servers, owner.MediaBudget);
        private readonly List<CaptureAudioReader> _readers = [];
        // A video reader keeps the controller slot it was attached with, so removing one never moves another onto the wrong track.
        private readonly List<(CaptureVideoReader Reader, int Slot)> _videoReaders = [];
        private int _nextVideoSlot;
        private Timer? _pump;
        private const int MaxSenders = 4;

        internal bool AttachReader(CaptureAudioReader reader)
        {
            lock (_readers)
            {
                if (Released || _readers.Count >= MaxSenders) return false;
                _readers.Add(reader);
                // 20 ms pump: one RTP packet of audio per tick. Wall-clock by design; the media engine itself takes a TimeProvider.
                // One-shot timer re-armed after each run, so ticks can never overlap.
                _pump ??= new Timer(_ => { try { Pump(); } finally { Rearm(); } }, null, 20, Timeout.Infinite);
                return true;
            }
        }

        internal bool AttachVideoReader(CaptureVideoReader reader)
        {
            lock (_readers)
            {
                if (Released || _videoReaders.Count >= MaxSenders) return false;
                _videoReaders.Add((reader, _nextVideoSlot++));
                _pump ??= new Timer(_ => { try { Pump(); } finally { Rearm(); } }, null, 20, Timeout.Infinite);
                return true;
            }
        }

        private void Rearm()
        {
            lock (_readers) { if (!Released) try { _pump?.Change(20, Timeout.Infinite); } catch (ObjectDisposedException) { } }
        }

        private void Pump()
        {
            CaptureAudioReader[] audioReaders;
            (CaptureVideoReader Reader, int Slot)[] videoReaders;
            lock (_readers)
            {
                audioReaders = Released ? [] : _readers.ToArray();
                videoReaders = Released ? [] : _videoReaders.ToArray();
            }
            for (var index = 0; index < audioReaders.Length; index++)
            {
                var local = Controller.LocalAudioTrack(index);
                for (var reads = 0; reads < 12; reads++)
                {
                    if (!audioReaders[index].Read(0.02, out var frame)) break;
                    if (local is not null) Controller.Media.SendAudio(local, frame.Samples.Span, frame.SampleRate, frame.Channels);
                }
            }
            // The sender decides whether a frame is due (new capture sequence, at most 15 fps), so the pump just offers the latest one.
            foreach (var (reader, slot) in videoReaders)
            {
                if (!reader.IsLive)
                {
                    lock (_readers) _videoReaders.Remove((reader, slot));
                    reader.Dispose();
                    Controller.ReleaseLocalVideo(slot);
                    continue;
                }
                if (Controller.LocalVideoTrack(slot) is { } local && reader.Read(out var frame))
                    Controller.Media.SendVideo(local, frame.Rgba.Span, frame.Width, frame.Height, frame.CaptureSequence);
            }
        }

        public void Dispose()
        {
            Released = true;
            Owner.RemoveVideoSinks(this);
            lock (_readers)
            {
                _pump?.Dispose(); _pump = null;
                foreach (var reader in _readers) reader.Dispose();
                _readers.Clear();
                foreach (var (reader, _) in _videoReaders) reader.Dispose();
                _videoReaders.Clear();
            }
            CloseCallback = ScriptValue.Undefined;
            TransportCallback = ScriptValue.Undefined;
            Controller.Dispose();
        }
    }

    internal static WebRtcBindingState Install(IScriptEngine engine, DomContext context)
    {
        var state = new WebRtcBindingState(engine, context);
        var authority = new HostObjectTemplate("WebRtcAuthority")
            .DefineMethod("acquire", (_, _, args) => state.Acquire(args))
            .DefineMethod("configureIceServers", (_, _, args) =>
            {
                if (args.Length > 0) state.ConfigureIceServers(args[0], args[1..]);
                return ScriptValue.Undefined;
            })
            .DefineMethod("live", (_, _, a) => ScriptValue.FromBoolean(a.Length > 0 && state.IsLive(a[0])))
            .DefineMethod("register", (_, _, a) => { if (a.Length > 1) state.Register(a[0], a[1]); return ScriptValue.Undefined; })
            .DefineMethod("registerTransport", (_, _, a) => { if (a.Length > 1) state.RegisterTransport(a[0], a[1]); return ScriptValue.Undefined; })
            .DefineMethod("transportEnabled", (_, _, _) => ScriptValue.FromBoolean(context.OwnerEventLoop is not null))
            .DefineMethod("createChannel", (_, _, a) => state.CreateChannel(a[0], a[1].AsString() ?? "", a.Length > 2 ? a[2].AsString() ?? "" : ""))
            .DefineMethod("release", (_, _, a) => { if (a.Length > 0) state.Release(a[0]); return ScriptValue.Undefined; })
            .DefineMethod("allowOrigin", (_, _, a) => ScriptValue.FromBoolean(a.Length > 0 && state.AllowOrigin(a[0].AsString() ?? "")))
            .DefineMethod("createOffer", (_, _, a) => ScriptValue.FromString(a.Length > 0 ? state.CreateOffer(a[0], a.Length > 1 && a[1].AsBoolean(), a.Length > 2 ? (int)a[2].AsNumber() : 0, a.Length > 3 ? (int)a[3].AsNumber() : 0, a.Length > 4 ? (int)a[4].AsNumber() : 0, a.Length > 5 ? (int)a[5].AsNumber() : 0) : ""))
            .DefineMethod("attachSender", (_, _, a) => { if (a.Length > 2) state.AttachSender(a[0], a[1], a[2].AsString()); else if (a.Length > 1) state.AttachSender(a[0], a[1]); return ScriptValue.Undefined; })
            .DefineMethod("createAnswer", (_, _, a) => ScriptValue.FromString(a.Length > 0 ? state.CreateAnswer(a[0], a.Length > 1 && a[1].AsBoolean(), a.Length > 2 ? (int)a[2].AsNumber() : 0, a.Length > 3 ? (int)a[3].AsNumber() : 0) : ""))
            .DefineMethod("setLocalDescription", (_, _, a) => { if (a.Length > 2) state.SetLocalDescription(a[0], a[1].AsString() ?? "", a[2].AsString() ?? ""); return ScriptValue.Undefined; })
            .DefineMethod("setRemoteDescription", (_, _, a) => { if (a.Length > 2) state.SetRemoteDescription(a[0], a[1].AsString() ?? "", a[2].AsString() ?? ""); return ScriptValue.Undefined; })
            .DefineMethod("addIceCandidate", (_, _, a) => { if (a.Length > 1) state.AddIceCandidate(a[0], a[1].AsString() ?? ""); return ScriptValue.Undefined; });

        engine.SetGlobalProperty("__folio_webrtc_authority", engine.CreateHostObject(authority, state));
        try { engine.EvaluateHostScript(Script, "folio://webrtc-bindings"); }
        catch { state.Dispose(); throw; }
        finally { engine.SetGlobalProperty("__folio_webrtc_authority", ScriptValue.Undefined); }
        return state;
    }

#if FOLIO_DISABLE_H264
    private const string VideoCapabilities = "var __folio_video_codecs = [{ mimeType: 'video/VP8', clockRate: 90000 }];";
#else
    private const string VideoCapabilities = "var __folio_video_codecs = [{ mimeType: 'video/VP8', clockRate: 90000 }, { mimeType: 'video/H264', clockRate: 90000 }];";
#endif

    private const string Script = @"
(function(host) {
  'use strict';
  var peers = new WeakMap();
  var retired = new WeakMap();
  var transportClosers = new WeakMap();
  function closeOwnedChannel(channel) { var nativeClose=apply(weakGet,transportClosers,[channel]);if(nativeClose){nativeClose();return;}try{channel.close();}finally{channel.readyState='closed';} }
  var channelOwners = new WeakMap(), channelClosed = new WeakMap(), channelRetiring = new WeakMap(), channelLists = new WeakMap(), channelPartners = new WeakMap();
  var apply = Reflect.apply, weakGet = WeakMap.prototype.get, weakSet = WeakMap.prototype.set, weakDelete = WeakMap.prototype.delete, arrayPush = Array.prototype.push;
  function denied() { throw new DOMException('The WebRTC connection is closed or disabled by the host.', 'InvalidStateError'); }
  function asyncDead(self) { try { token(self); return null; } catch (error) { return Promise.reject(error); } }
  function token(self) { var value=apply(weakGet,peers,[self]); if(!value || !host.live(value)) denied(); return value; }
  function dispatch(self,type,extra) { var event=extra||{}; event.type=type; if(event.target===undefined)event.target=self; var handler=self['on'+type]; if(typeof handler==='function')handler.call(self,event); (self._listeners[type]||[]).slice().forEach(function(listener){listener.call(self,event);}); }
  function retire(self,fromHost) { if(apply(weakGet,retired,[self]))return; apply(weakSet,retired,[self,true]); var channels=[]; try { channels=apply(weakGet,channelLists,[self]).slice(); } catch (_) {} channels.forEach(function(c){ apply(weakSet,channelRetiring,[c,true]); }); try { self._folioReleased=true; self.connectionState='closed'; } catch (_) {} channels.forEach(function(c){ try { closeOwnedChannel(c); } catch (_) {} apply(weakSet,channelClosed,[c,true]); apply(weakSet,channelRetiring,[c,false]); }); var lease=apply(weakGet,peers,[self]); if(!fromHost) try { host.release(lease); } catch (_) {} apply(weakDelete,peers,[self]); var retiredIndex=__folio_webrtc_peers.indexOf(self); if(retiredIndex>=0)__folio_webrtc_peers.splice(retiredIndex,1); try { dispatch(self,'connectionstatechange',{}); } catch (_) {} }
  function validate(configuration, endpoints) {
    configuration=configuration||{};
    var policy=configuration.iceTransportPolicy, bundle=configuration.bundlePolicy, mux=configuration.rtcpMuxPolicy;
    var iceTransportPolicy=policy===undefined?'all':String(policy);
    var bundlePolicy=bundle===undefined?'balanced':String(bundle);
    var rtcpMuxPolicy=mux===undefined?'require':String(mux);
    var documentTransport=host.transportEnabled();
    if(iceTransportPolicy!=='all'&&iceTransportPolicy!=='relay')throw new TypeError('Invalid iceTransportPolicy.');
    if(documentTransport&&iceTransportPolicy==='relay')throw new DOMException('TURN relay is not implemented.','NotSupportedError');
    if(bundlePolicy!=='balanced'&&bundlePolicy!=='max-compat'&&bundlePolicy!=='max-bundle')throw new TypeError('Invalid bundlePolicy.');
    if(rtcpMuxPolicy!=='require'&&rtcpMuxPolicy!=='negotiate')throw new TypeError('Invalid rtcpMuxPolicy.');
    var servers=configuration.iceServers||[];
    if(!Array.isArray(servers))throw new TypeError('iceServers must be an array.');
    for(var i=0;i<servers.length;i++) {
        var server=servers[i], urls=server?server.urls:undefined;
        urls=urls===undefined?[]:Array.isArray(urls)?urls:[urls];
        for(var j=0;j<urls.length;j++) {
            var endpoint=String(urls[j]);
            if(documentTransport) {
                if(endpoints.length>=65)throw new DOMException('Too many ICE servers.','QuotaExceededError');
                if(/^turns?:/i.test(endpoint))endpoint+='\u0001'+(server.username===undefined?'':String(server.username))+'\u0001'+(server.credential===undefined?'':String(server.credential));
                apply(arrayPush,endpoints,[endpoint]);
            } else if(!/^(stun|stuns|turn|turns):/i.test(endpoint)||!host.allowOrigin(endpoint)) {
                throw new DOMException('The WebRTC server URL is invalid or not allowed.','SecurityError');
            }
        }
    }
    return configuration;
  }
  var __folio_webrtc_peers=[];

globalThis.RTCPeerConnection = function(configuration) { var connection=this; var endpoints=[]; configuration=validate(configuration,endpoints); var lease=apply(host.acquire,host,endpoints); apply(weakSet,peers,[this,lease]); apply(weakSet,channelLists,[this,[]]); __folio_webrtc_peers.push(this); try { host.register(lease,function(){retire(connection,true);});
    host.registerTransport(lease,function(property,value,mid,index,usernameFragment) {
        token(connection);
        if(property==='track') {
            // A real remote track. In-document peers already received their tracks from the in-process pairing.
            if(connection._peer)return;
            var remoteTrack=new MediaStreamTrack(value);
            // A remote video track carries an opaque host token; the media element resolves it to the newest decoded frame.
            if(value==='video'&&index>0)Object.defineProperty(remoteTrack,'_remoteVideoToken',{value:index,enumerable:false});
            connection._dispatch('track',{track:remoteTrack,receiver:{track:remoteTrack},transceiver:{mid:mid,kind:value,direction:'recvonly',currentDirection:'recvonly',stopped:false,receiver:{track:remoteTrack},sender:{track:null}},streams:[new MediaStream([remoteTrack])]});
            return;
        }
        if(property==='datachannel') { var incoming=transportChannel(connection,value); connection._dispatch('datachannel',{channel:incoming}); return; }
        if(property==='icecandidate') {
            var candidate=value===null?null:new RTCIceCandidate({candidate:value,sdpMid:mid,sdpMLineIndex:index,usernameFragment:usernameFragment});
            connection._dispatch('icecandidate',{candidate:candidate});
            return;
        }
        if(connection[property]===value)return;
        connection[property]=value;
        var eventName=property==='connectionState'?'connectionstatechange':property==='iceConnectionState'?'iceconnectionstatechange':'icegatheringstatechange';
        connection._dispatch(eventName,{});
    });
    this.configuration = configuration; this.connectionState = 'new'; this.iceConnectionState = 'new'; this.iceGatheringState = 'new'; this.signalingState = 'stable'; this.onconnectionstatechange = null; this.onsignalingstatechange = null; this.onicegatheringstatechange = null; this.oniceconnectionstatechange = null; this.onicecandidate = null; this.ontrack = null; this.onnegotiationneeded = null; this._listeners = {};
    this.addEventListener = function(type, handler) { if (typeof handler !== 'function') return; var list = this._listeners[type] || (this._listeners[type] = []); if (list.indexOf(handler) < 0) list.push(handler); };
    this.removeEventListener = function(type, handler) { var list = this._listeners[type] || []; this._listeners[type] = list.filter(function(item) { return item !== handler; }); };
    this._dispatch = function(type, event) { event = event || {}; if (event.type === undefined) event.type = type; if (event.target === undefined) event.target = this; var handler = this['on' + type]; if (typeof handler === 'function') handler(event); (this._listeners[type] || []).slice().forEach(function(listener) { listener.call(this, event); }, this); };
    this.localDescription = null; this.remoteDescription = null; this._senders = []; this._transceivers = []; this._dataChannels = []; this._peer = null; this.ondatachannel = null; this._folioReleased = false; } catch (error) { host.release(lease); apply(weakDelete,peers,[this]); var failedIndex=__folio_webrtc_peers.indexOf(this); if(failedIndex>=0)__folio_webrtc_peers.splice(failedIndex,1); throw error; } if(!host.live(lease)) { host.release(lease); retire(this,true); denied(); }
};
globalThis.RTCRtpSender = function() {};
globalThis.RTCRtpReceiver = function() {};
var __folio_audio_codecs = [{ mimeType: 'audio/opus', clockRate: 48000, channels: 2 }];
" + VideoCapabilities + @"
RTCRtpSender.getCapabilities = function(kind) { var normalizedKind = String(kind); if (normalizedKind !== 'audio' && normalizedKind !== 'video') return null; return { codecs: (normalizedKind === 'video' ? __folio_video_codecs : __folio_audio_codecs).slice() }; };
RTCRtpReceiver.getCapabilities = function(kind) { var normalizedKind = String(kind); if (normalizedKind !== 'audio' && normalizedKind !== 'video') return null; return { codecs: (normalizedKind === 'video' ? __folio_video_codecs : __folio_audio_codecs).slice() }; };
globalThis.RTCIceCandidate = function(init) { init = init || {}; this.candidate = String(init.candidate || ''); this.sdpMid = init.sdpMid === undefined ? null : init.sdpMid; this.sdpMLineIndex = init.sdpMLineIndex === undefined ? null : init.sdpMLineIndex; this.usernameFragment = init.usernameFragment === undefined ? null : init.usernameFragment; };
globalThis.RTCSessionDescription = function(init) { init = init || {}; this.type = String(init.type || ''); this.sdp = String(init.sdp || ''); };
RTCIceCandidate.prototype.toJSON = function() { return { candidate: this.candidate, sdpMid: this.sdpMid, sdpMLineIndex: this.sdpMLineIndex, usernameFragment: this.usernameFragment }; };
RTCSessionDescription.prototype.toJSON = function() { return { type: this.type, sdp: this.sdp }; };
function __folio_sdp(connection, type) { var kinds=[]; connection._senders.forEach(function(sender){ if(sender.track && kinds.indexOf(sender.track.kind)<0) kinds.push(sender.track.kind); }); connection._transceivers.forEach(function(transceiver){ if(transceiver.kind && kinds.indexOf(transceiver.kind)<0) kinds.push(transceiver.kind); }); var sdp='v=0\\r\\n'+'o=- 0 0 IN IP4 127.0.0.1\\r\\n'+'s=-\\r\\n'+'t=0 0\\r\\n'; if(type==='offer' && connection._dataChannels.length) sdp+='m=application 9 DTLS/SCTP webrtc-datachannel\\r\\n'; kinds.forEach(function(kind,index){ sdp+='m='+kind+' 9 UDP/TLS/RTP/SAVPF 96\\r\\n'+'a=mid:'+index+'\\r\\n'+'a=sendrecv\\r\\n'; }); return sdp; }
RTCPeerConnection.prototype.createOffer = function() { var dead=asyncDead(this); if(dead)return dead; var lease=token(this); var offerSdp=host.createOffer(lease, this._dataChannels.length > 0, this._senders.filter(function(s){return s.track&&s.track.kind==='audio';}).length, this._senders.filter(function(s){return s.track&&s.track.kind==='video';}).length, this._transceivers.filter(function(t){return !t.stopped&&t.kind==='audio'&&!t.sender.track;}).length, this._transceivers.filter(function(t){return !t.stopped&&t.kind==='video'&&!t.sender.track;}).length); if(typeof offerSdp!=='string'||!offerSdp) offerSdp=__folio_sdp(this,'offer'); return Promise.resolve(new RTCSessionDescription({ type: 'offer', sdp: offerSdp })); };
RTCPeerConnection.prototype.createAnswer = function() { var dead=asyncDead(this); if(dead)return dead; var lease=token(this); var answerSdp=host.createAnswer(lease, this._dataChannels.length > 0, this._senders.filter(function(s){return s.track&&s.track.kind==='audio';}).length, this._senders.filter(function(s){return s.track&&s.track.kind==='video';}).length); if(typeof answerSdp!=='string'||!answerSdp) answerSdp=__folio_sdp(this,'answer'); return Promise.resolve(new RTCSessionDescription({ type: 'answer', sdp: answerSdp })); };
RTCPeerConnection.prototype.setLocalDescription = function(description) {
    var dead=asyncDead(this); if(dead)return dead;
    if(this.connectionState==='closed')return Promise.reject(new DOMException('The connection is closed.','InvalidStateError'));
    if(!description||(description.type!=='offer'&&description.type!=='answer'&&description.type!=='rollback'))
        return Promise.reject(new TypeError('The session description type is invalid.'));
    try { host.setLocalDescription(token(this),description.type,description.sdp||''); }
    catch(error) { return Promise.reject(error); }
    this.localDescription=description;
    if(description.type==='offer') { this.signalingState='have-local-offer'; this._dispatch('signalingstatechange',{}); }
    if(!host.transportEnabled()) {
        this.iceGatheringState='complete';
        this._dispatch('icegatheringstatechange',{});
        this._dispatch('icecandidate',{candidate:null});
    }
    return Promise.resolve();
};
RTCPeerConnection.prototype.setRemoteDescription = function(description) { var dead=asyncDead(this); if(dead)return dead; if (this.connectionState === 'closed') return Promise.reject(new DOMException('The connection is closed.', 'InvalidStateError')); if (!description || (description.type !== 'offer' && description.type !== 'answer' && description.type !== 'rollback')) return Promise.reject(new TypeError('The session description type is invalid.')); var lease=token(this); this.remoteDescription = description; host.setRemoteDescription(lease, description.type, description.sdp || ''); if (this.remoteDescription.type === 'answer') { this.signalingState = 'stable'; this._dispatch('signalingstatechange', {}); this.iceConnectionState = 'connected'; this._dispatch('iceconnectionstatechange', {}); this.connectionState = 'connected'; this._dispatch('connectionstatechange', {}); var peer = null; for (var peerIndex = 0; peerIndex < __folio_webrtc_peers.length; peerIndex++) { var candidate = __folio_webrtc_peers[peerIndex]; if (candidate !== this && candidate.connectionState !== 'closed' && ((this.localDescription && this.localDescription.type === 'offer' && candidate.remoteDescription && candidate.remoteDescription.type === 'offer') || (this.remoteDescription && this.remoteDescription.type === 'offer' && candidate.localDescription && candidate.localDescription.type === 'offer'))) { peer = candidate; break; } } if (peer) { this._peer = peer; peer._peer = this; __folio_pair_channels(this, peer); __folio_pair_channels(peer, this); peer._senders.forEach(function(sender) { if (sender.track && this.ontrack) this._dispatch('track', { type: 'track', target: this, track: sender.track, transceiver: null, streams: [new MediaStream([sender.track])] }); }, this); } if (this.ontrack && !(host.transportEnabled() && !this._peer)) this._transceivers.forEach(function(transceiver) { if (transceiver.stopped) return; var track = transceiver.receiver.track; this._dispatch('track', { type: 'track', target: this, track: track, transceiver: transceiver, streams: [new MediaStream([track])] }); }, this); } return Promise.resolve(); };
RTCPeerConnection.prototype.addIceCandidate = function(candidate) { var dead=asyncDead(this); if(dead)return dead; if (this.connectionState === 'closed') return Promise.reject(new DOMException('The connection is closed.', 'InvalidStateError')); if (candidate !== null && candidate !== undefined && typeof candidate !== 'string' && (!candidate || candidate.candidate === undefined || typeof candidate.candidate !== 'string')) return Promise.reject(new TypeError('The ICE candidate is invalid.')); var lease=token(this); var candStr = typeof candidate === 'string' ? candidate : (candidate && candidate.candidate ? candidate.candidate : ''); host.addIceCandidate(lease, candStr); this.iceConnectionState = 'connected'; this._dispatch('iceconnectionstatechange', {}); if (this.connectionState === 'new') { this.connectionState = 'connected'; this._dispatch('connectionstatechange', {}); } return Promise.resolve(); };
RTCPeerConnection.prototype.addTrack = function(track) { token(this); if (this.connectionState === 'closed') throw new DOMException('The connection is closed.', 'InvalidStateError'); if (!track || typeof track !== 'object' || (track.kind !== 'audio' && track.kind !== 'video')) throw new TypeError('The track is invalid.'); for (var i = 0; i < this._senders.length; i++) if (this._senders[i].track === track) throw new DOMException('The track is already attached to this connection.', 'InvalidAccessError'); var connection = this; var sender = { track: track, _parameters: { encodings: [] }, replaceTrack: function(next) { var dead=asyncDead(connection); if(dead)return dead; if (connection.connectionState === 'closed') return Promise.reject(new DOMException('The connection is closed.', 'InvalidStateError')); sender.track = next; return Promise.resolve(); }, getParameters: function() { token(connection); return sender._parameters; }, setParameters: function(parameters) { var dead=asyncDead(connection); if(dead)return dead; sender._parameters = parameters || { encodings: [] }; return Promise.resolve(sender._parameters); } }; this._senders.push(sender); if (track._captureToken && host.attachSender) { try { host.attachSender(token(this), track._captureToken, track.kind); } catch (_) {} } this._dispatch('negotiationneeded', { type: 'negotiationneeded', target: this }); if (this._peer && typeof this._peer.ontrack === 'function') this._peer._dispatch('track', { type: 'track', target: this._peer, track: track, transceiver: null, streams: [new MediaStream([track])] }); return sender; };
RTCPeerConnection.prototype.getSenders = function() { token(this); return this._senders.slice(); };
RTCPeerConnection.prototype.removeTrack = function(sender) { token(this); if (this.connectionState === 'closed') throw new DOMException('The connection is closed.', 'InvalidStateError'); var index = this._senders.indexOf(sender); if (index < 0) throw new TypeError('The sender does not belong to this connection.'); if (sender.track !== null) { sender.track = null; this._dispatch('negotiationneeded', { type: 'negotiationneeded', target: this }); } };
RTCPeerConnection.prototype.getReceivers = function() { token(this); return this._transceivers.map(function(transceiver) { return transceiver.receiver; }); };
RTCPeerConnection.prototype.addTransceiver = function(kindOrTrack, init) { token(this); var connection = this; var kind = typeof kindOrTrack === 'string' ? kindOrTrack : (kindOrTrack && kindOrTrack.kind) || ''; if (kind !== 'audio' && kind !== 'video') throw new TypeError('The transceiver kind must be audio or video.'); if (typeof kindOrTrack === 'object' && (!kindOrTrack || kindOrTrack.kind !== kind)) throw new TypeError('The transceiver track is invalid.'); init = init || {}; var direction = init.direction === undefined ? 'sendrecv' : String(init.direction); if (direction !== 'sendrecv' && direction !== 'sendonly' && direction !== 'recvonly' && direction !== 'inactive') throw new TypeError('The transceiver direction is invalid.'); var transceiver = { mid: null, kind: String(kind), sender: { track: typeof kindOrTrack === 'object' ? kindOrTrack : null, _parameters: { encodings: [] } }, receiver: { track: new MediaStreamTrack(kind) }, direction: direction, currentDirection: null, stopped: false, _codecs: [], stop: function() { token(connection); transceiver.stopped = true; transceiver.direction = 'inactive'; transceiver.currentDirection = null; }, setCodecPreferences: function(codecs) { token(connection); if (!Array.isArray(codecs)) throw new TypeError('The codec preferences must be an array.'); for (var i = 0; i < codecs.length; i++) { var mimeType = codecs[i] && codecs[i].mimeType; if (typeof mimeType !== 'string' || mimeType.toLowerCase().indexOf(kind + '/') !== 0) throw new TypeError('The codec preference does not match the transceiver kind.'); } transceiver._codecs = codecs.slice(); }, get codecPreferences() { return transceiver._codecs.slice(); } }; if (typeof kindOrTrack === 'object' && kindOrTrack && kindOrTrack._captureToken && host.attachSender) { try { host.attachSender(token(connection), kindOrTrack._captureToken, kindOrTrack.kind); } catch (_) {} } transceiver.sender.replaceTrack = function(next) { var dead=asyncDead(connection); if(dead)return dead; if (connection.connectionState === 'closed') return Promise.reject(new DOMException('The connection is closed.', 'InvalidStateError')); transceiver.sender.track = next; return Promise.resolve(); }; transceiver.sender.getParameters = function() { token(connection); return transceiver.sender._parameters; }; transceiver.sender.setParameters = function(parameters) { var dead=asyncDead(connection); if(dead)return dead; transceiver.sender._parameters = parameters || { encodings: [] }; return Promise.resolve(transceiver.sender._parameters); }; connection._transceivers.push(transceiver); this._dispatch('negotiationneeded', { type: 'negotiationneeded', target: this }); return transceiver; };
RTCPeerConnection.prototype.getTransceivers = function() { token(this); return this._transceivers.slice(); };
RTCPeerConnection.prototype.getConfiguration = function() { token(this); return this.configuration; };
RTCPeerConnection.prototype.setConfiguration = function(configuration) {
    var endpoints=[token(this)];
    var accepted=validate(configuration,endpoints);
    if(host.transportEnabled())apply(host.configureIceServers,host,endpoints);
    this.configuration=accepted;
};
RTCPeerConnection.prototype.getStats = function() { var dead=asyncDead(this); if(dead)return dead; var report = new Map(); report.set('pc', { type: 'peer-connection', id: 'pc', connectionState: this.connectionState, iceConnectionState: this.iceConnectionState, signalingState: this.signalingState }); report.set('data-channels', { type: 'data-channel', id: 'data-channels', dataChannelsOpened: this._dataChannels.length, dataChannelsClosed: this._dataChannels.filter(function(channel) { return channel.readyState === 'closed'; }).length }); this._senders.forEach(function(sender, index) { report.set('outbound-' + index, { type: 'outbound-rtp', id: 'outbound-' + index, kind: sender.track && sender.track.kind ? sender.track.kind : '' }); }); this._transceivers.forEach(function(transceiver, index) { report.set('inbound-' + index, { type: 'inbound-rtp', id: 'inbound-' + index, kind: transceiver.receiver && transceiver.receiver.track ? transceiver.receiver.track.kind : transceiver.kind }); }); return Promise.resolve(report); };
RTCPeerConnection.prototype.restartIce = function() { token(this); this.iceGatheringState = 'new'; this.iceConnectionState = 'new'; this._dispatch('icegatheringstatechange', {}); this._dispatch('iceconnectionstatechange', {}); };
function __folio_pair_channels(owner, recipient) { owner._dataChannels.forEach(function(channel) { if (channel._remote) return; channel._remote = __folio_make_remote_channel(recipient, channel); if (typeof recipient.ondatachannel === 'function') recipient.ondatachannel({ type: 'datachannel', target: recipient, channel: channel._remote }); }); }
function __folio_make_remote_channel(peer, source) { var remote = { label: source.label, protocol: source.protocol, id: source.id, negotiated: source.negotiated, readyState: 'open', bufferedAmount: 0, bufferedAmountLowThreshold: 0, binaryType: source.binaryType, ordered: source.ordered, maxPacketLifeTime: source.maxPacketLifeTime, maxRetransmits: source.maxRetransmits, onmessage: null, onopen: null, onclose: null, onerror: null, _listeners: {}, _source: source, addEventListener: function(type, handler) { if (typeof handler === 'function') { var list = this._listeners[type] || (this._listeners[type] = []); if (list.indexOf(handler) < 0) list.push(handler); } }, removeEventListener: function(type, handler) { var list = this._listeners[type] || []; this._listeners[type] = list.filter(function(item) { return item !== handler; }); }, _dispatch: function(event) { (remote._listeners[event.type] || []).slice().forEach(function(handler) { handler.call(remote, event); }); }, _deliver: function(data) { var event = { type: 'message', target: remote, data: data }; if (remote.onmessage) remote.onmessage(event); remote._dispatch(event); }, send: function(data) { token(peer); token(apply(weakGet,channelOwners,[source])); if (apply(weakGet,channelClosed,[remote]) || apply(weakGet,channelClosed,[source]) || remote.readyState !== 'open') throw new DOMException('Data channel is closed.', 'InvalidStateError'); source._deliver(data); }, close: function() { if (!apply(weakGet,channelClosed,[remote])) { apply(weakSet,channelClosed,[remote,true]); apply(weakSet,channelClosed,[source,true]); remote.readyState = 'closed'; source.readyState = 'closed'; var event = { type: 'close', target: remote }; if (remote.onclose) remote.onclose(event); remote._dispatch(event); } } }; apply(weakSet,channelPartners,[source,remote]); apply(weakSet,channelPartners,[remote,source]); apply(weakSet,channelOwners,[remote,peer]); apply(weakSet,channelClosed,[remote,false]); apply(weakGet,channelLists,[peer]).push(remote); return remote; }
RTCPeerConnection.prototype.createDataChannel = function(label, options) {
    token(this); options = options || {}; var channelLabel = String(label || ''); var protocol = options.protocol === undefined ? '' : String(options.protocol); var negotiated = options.negotiated === true; var channelId = options.id === undefined ? null : Number(options.id); var lifetime = options.maxPacketLifeTime === undefined ? null : Number(options.maxPacketLifeTime); var retransmits = options.maxRetransmits === undefined ? null : Number(options.maxRetransmits); if (channelLabel.length > 65535 || protocol.length > 65535) throw new TypeError('Data channel label and protocol must be at most 65535 bytes.'); if (options.maxPacketLifeTime !== undefined && options.maxRetransmits !== undefined) throw new TypeError('maxPacketLifeTime and maxRetransmits are mutually exclusive.'); if (lifetime !== null && (!Number.isInteger(lifetime) || lifetime < 0 || lifetime > 65535) || retransmits !== null && (!Number.isInteger(retransmits) || retransmits < 0 || retransmits > 65535)) throw new TypeError('Data channel retransmission limits must be integers from 0 through 65535.'); if (channelId !== null && (!Number.isInteger(channelId) || channelId < 0 || channelId > 65534)) throw new TypeError('Data channel id must be an integer from 0 through 65534.'); if (negotiated && channelId === null) throw new TypeError('Negotiated data channels require an id.'); var listeners = {}; var channel = { _connection: this, label: channelLabel, protocol: protocol, id: channelId, negotiated: negotiated, readyState: 'open', bufferedAmount: 0, bufferedAmountLowThreshold: 0, binaryType: 'blob', ordered: options.ordered !== false, maxPacketLifeTime: lifetime, maxRetransmits: retransmits, onmessage: null, _onopen: null, onclose: null, onerror: null, onbufferedamountlow: null,
        addEventListener: function(type, handler) { if (typeof handler === 'function') { var list = listeners[type] || (listeners[type] = []); if (list.indexOf(handler) < 0) list.push(handler); } },
        removeEventListener: function(type, handler) { var list = listeners[type] || []; listeners[type] = list.filter(function(item) { return item !== handler; }); },
        _dispatch: function(event) { (listeners[event.type] || []).slice().forEach(function(handler) { handler.call(channel, event); }); },
        _deliver: function(data) { var event = { type: 'message', target: channel, data: data }; if (channel.onmessage) channel.onmessage(event); channel._dispatch(event); },
        send: function(data) { var owner=apply(weakGet,channelOwners,[channel]); token(owner); if (apply(weakGet,channelClosed,[channel]) || channel.readyState !== 'open') throw new DOMException('Data channel is closed.', 'InvalidStateError'); var wasAboveThreshold = channel.bufferedAmount > channel.bufferedAmountLowThreshold; channel.bufferedAmount = 0; if (wasAboveThreshold && channel.onbufferedamountlow) channel.onbufferedamountlow({ type: 'bufferedamountlow', target: channel }); if (wasAboveThreshold) { token(owner); channel._dispatch({ type: 'bufferedamountlow', target: channel }); } token(owner); var partner=apply(weakGet,channelPartners,[channel]); if(partner)token(apply(weakGet,channelOwners,[partner])); if(apply(weakGet,channelClosed,[channel]) || partner && apply(weakGet,channelClosed,[partner]))throw new DOMException('Data channel is closed.','InvalidStateError'); if (partner) partner._deliver(data); else channel._deliver(data); },
        close: function() { if (!apply(weakGet,channelClosed,[channel]) || apply(weakGet,channelRetiring,[channel])) { apply(weakSet,channelClosed,[channel,true]); channel.readyState = 'closed'; var event = { type: 'close', target: channel }; if (channel.onclose) channel.onclose(event); channel._dispatch(event); } } };
    Object.defineProperty(channel, 'onopen', { get: function() { return channel._onopen; }, set: function(handler) { channel._onopen = handler; if (typeof handler === 'function') handler({ type: 'open', target: channel }); } });
    apply(weakSet,channelOwners,[channel,this]); apply(weakSet,channelClosed,[channel,false]); apply(weakSet,channelRetiring,[channel,false]); apply(weakGet,channelLists,[this]).push(channel); this._dataChannels.push(channel); if (this._peer) { channel._remote = __folio_make_remote_channel(this._peer, channel); if (typeof this._peer.ondatachannel === 'function') this._peer.ondatachannel({ type: 'datachannel', target: this._peer, channel: channel._remote }); } return channel;
};
RTCPeerConnection.prototype.close = function() { retire(this,false); };
function transportChannel(owner, nativeChannel) {
    var listeners={}, binaryType='arraybuffer', channel={label:nativeChannel.label,protocol:nativeChannel.protocol,ordered:true,__nativeChannel:nativeChannel};
    Object.defineProperty(channel,'binaryType',{get:function(){return binaryType;},set:function(value){value=String(value);if(value==='blob'||value==='arraybuffer')binaryType=value;}});
    Object.defineProperty(channel,'id',{get:function(){return nativeChannel.id;}});
    Object.defineProperty(channel,'readyState',{get:function(){return nativeChannel.readyState;}});
    Object.defineProperty(channel,'bufferedAmount',{get:function(){return nativeChannel.bufferedAmount;}});
    Object.defineProperty(channel,'bufferedAmountLowThreshold',{get:function(){return nativeChannel.bufferedAmountLowThreshold;},set:function(value){nativeChannel.bufferedAmountLowThreshold=Number(value)>>>0;}});
    channel.addEventListener=function(type,fn){if(typeof fn==='function')(listeners[type]||(listeners[type]=[])).push(fn);};
    channel.removeEventListener=function(type,fn){listeners[type]=(listeners[type]||[]).filter(function(item){return item!==fn;});};
    channel.send=function(data){token(owner);if(nativeChannel.readyState!=='open')throw new DOMException('Channel is not open.','InvalidStateError');nativeChannel.send(data);};
    channel.close=function(){nativeChannel.close();};
    apply(weakSet,transportClosers,[channel,function(){nativeChannel.close();}]);
    nativeChannel.register(function(type,data){token(owner);var event={type:type,target:channel};if(type==='message')event.data=binaryType==='blob'&&data instanceof ArrayBuffer&&typeof Blob==='function'?new Blob([data]):data;var handler=channel['on'+type];if(typeof handler==='function')handler.call(channel,event);(listeners[type]||[]).slice().forEach(function(fn){fn.call(channel,event);});});
    apply(weakSet,channelOwners,[channel,owner]);apply(weakGet,channelLists,[owner]).push(channel);
    return channel;
}
var legacyCreateChannel=RTCPeerConnection.prototype.createDataChannel;
RTCPeerConnection.prototype.createDataChannel=function(label,options) {
    if(!host.transportEnabled())return legacyCreateChannel.call(this,label,options);
    options=options||{};
    if(options.negotiated || options.id!==undefined || options.ordered===false || options.maxRetransmits!==undefined || options.maxPacketLifeTime!==undefined)throw new DOMException('Transport channel option is not implemented.','NotSupportedError');
    var channel=transportChannel(this,host.createChannel(token(this),String(label||''),String(options.protocol||'')));
    this._dataChannels.push(channel);return channel;
};
// The loopless compatibility mode still accepts empty descriptions.
// Document peers derive connectivity from transport events.
var legacyRemoteDescription=RTCPeerConnection.prototype.setRemoteDescription;
var legacyIceCandidate=RTCPeerConnection.prototype.addIceCandidate;
RTCPeerConnection.prototype.setRemoteDescription=function(description) {
    var dead=asyncDead(this);if(dead)return dead;
    try {
        if(!description)throw new TypeError('Invalid remote description.');
        var type=description.type;
        if(type!=='offer' && type!=='answer')throw new TypeError('Invalid remote description.');
        var value=description.sdp;
        if(!host.transportEnabled() && value==='')return legacyRemoteDescription.call(this,{type:type,sdp:value});
        var sdp=String(value||'');
        if(host.transportEnabled() && !sdp.trim())throw new TypeError('Remote SDP is empty.');
        host.setRemoteDescription(token(this),type,sdp);
        this.remoteDescription=new RTCSessionDescription({type:type,sdp:sdp});
        this.signalingState=type==='offer'?'have-remote-offer':'stable';
        this._dispatch('signalingstatechange',{});
        return Promise.resolve();
    } catch(error) { return Promise.reject(error); }
};
RTCPeerConnection.prototype.addIceCandidate=function(candidate) {
    if(!host.transportEnabled() && this.remoteDescription && this.remoteDescription.sdp==='')return legacyIceCandidate.call(this,candidate);
    var dead=asyncDead(this);if(dead)return dead;
    if(candidate!==null && candidate!==undefined && typeof candidate!=='string' && typeof candidate.candidate!=='string')return Promise.reject(new TypeError('Invalid ICE candidate.'));
    try {
        host.addIceCandidate(token(this),typeof candidate==='string'?candidate:(candidate&&candidate.candidate||''));
        return Promise.resolve();
    } catch(error) { return Promise.reject(error); }
};
})(__folio_webrtc_authority);
";
}

internal static class WebRtcBindings
{
    internal static WebRtcBindingState Install(IScriptEngine engine, DomContext context) => WebRtcBindingState.Install(engine, context);
}
