using System.Reflection;
using Folio.Scripting.Rtc;

namespace Folio.Scripting.Tests;

public sealed class DtlsShutdownTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TerminalAlertRetiresActivePlanesBeforeNotification(bool fatal)
    {
        using var a = new RtcPeerConnectionController();
        using var b = new RtcPeerConnectionController();
        b.Dtls.IsClient = false;
        a.Dtls.RemoteFingerprint = b.Dtls.Fingerprint;
        b.Dtls.RemoteFingerprint = a.Dtls.Fingerprint;
        var wire = new Queue<(DtlsTransport Target, byte[] Packet)>();
        a.Dtls.OnDatagramToSend += bytes => wire.Enqueue((b.Dtls, bytes));
        b.Dtls.OnDatagramToSend += bytes => wire.Enqueue((a.Dtls, bytes));
        void Drain()
        {
            var count = 0;
            while (wire.TryDequeue(out var item))
            {
                Assert.True(++count < 100);
                item.Target.ProcessIncomingDatagram(item.Packet);
            }
        }
        b.Dtls.StartHandshake();
        a.Dtls.StartHandshake();
        Drain();
        var channel = a.CreateDataChannel("live");
        Drain();
        Assert.Equal("open", channel.ReadyState);
        Assert.NotNull(a.Srtp);
        var track = Assert.IsType<RtcLocalTrack>(a.Media.AddLocalAudio());
        const string audio = "v=0\r\na=group:BUNDLE 0\r\nm=audio 9 UDP/TLS/RTP/SAVPF 0\r\na=mid:0\r\na=sendrecv\r\na=rtcp-mux\r\na=rtpmap:0 PCMU/8000\r\n";
        a.Media.Apply(RtcSdp.Parse(audio), null);
        a.Media.Apply(null, RtcSdp.Parse(audio));
        var samples = new float[800];
        Assert.True(a.Media.SendAudio(track, samples, 8000, 1) > 0);
        channel.Send("unacknowledged");
        Assert.NotEmpty(wire);
        wire.Clear();

        var gate = typeof(DtlsTransport).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(a.Dtls)!;
        var notifications = new List<string>();
        a.OnConnectionStateChange += state =>
        {
            Assert.False(Monitor.IsEntered(gate));
            Assert.Equal("closed", a.Sctp.State);
            Assert.Equal("closed", channel.ReadyState);
            Assert.True(track.Released);
            Assert.Equal("closed", a.Ice.ConnectionState);
            notifications.Add(state);
        };
        if (fatal)
        {
            var writer = (DtlsRecordCipher)typeof(DtlsTransport)
                .GetField("_handshakeWriter", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(b.Dtls)!;
            a.Dtls.ProcessIncomingDatagram(writer.Protect(21, 1, 100, [2, 40]));
            Assert.Empty(wire);
        }
        else
        {
            b.Close();
            var close = wire.Dequeue();
            a.Dtls.ProcessIncomingDatagram(close.Packet);
            a.Dtls.ProcessIncomingDatagram(close.Packet);
            Assert.Single(wire); // reciprocal close is delayed until both owners have closed
        }
        Assert.Equal(fatal ? "failed" : "closed", Assert.Single(notifications));
        Assert.Equal(notifications[0], a.ConnectionState);
        Assert.Equal(0, a.Media.SendAudio(track, samples, 8000, 1));
        // Model the final SCTP packet crossing the terminal transition after dequeue.
        a.Dtls.SendApplicationData([1], discardAfterShutdown: true);
        a.Sctp.RetryDueHandshake();
        a.Sctp.RetryDueData();
        a.Media.Tick();
        channel.Close();
        a.Close();
        Drain();
        Assert.Single(notifications);
        Assert.Empty(wire);
    }
}
