using System.Security.Cryptography;
using Folio.Scripting.Rtc;

namespace Folio.Scripting.Tests;

public sealed class DtlsEpochTests
{
    [Theory]
    [InlineData(false, 0xc02b)]
    [InlineData(true, 0xc02c)]
    public void ReorderedFinishedCanRetryOnlyAfterValidCipherSpec(bool require256, int expected)
    {
        using var client = new DtlsTransport(TimeProvider.System, false) { RequireAes256 = require256 };
        using var server = new DtlsTransport(TimeProvider.System, false) { IsClient = false };
        client.RemoteFingerprint = server.Fingerprint;
        server.RemoteFingerprint = client.Fingerprint;
        var toServer = new Queue<byte[]>();
        var toClient = new Queue<byte[]>();
        client.OnDatagramToSend += toServer.Enqueue;
        server.OnDatagramToSend += toClient.Enqueue;
        server.StartHandshake();
        client.StartHandshake();
        server.ProcessIncomingDatagram(toServer.Dequeue());
        // An ignored high-sequence warning must not age the lower flight out of the window.
        byte[] warning = [21, 0xfe, 0xfd, 0, 0, 0, 0, 0, 0, 0, 100, 0, 2, 1, 90];
        client.ProcessIncomingDatagram(warning);
        foreach (var record in toClient.Reverse()) client.ProcessIncomingDatagram(record);
        toClient.Clear();
        while (toServer.Peek()[0] == 22 && toServer.Peek()[4] == 0)
            server.ProcessIncomingDatagram(toServer.Dequeue());
        var spec = toServer.Dequeue();
        var finished = toServer.Dequeue();
        Assert.Equal(20, spec[0]);
        var future = spec.ToArray();
        future[4] = 2;
        server.ProcessIncomingDatagram(future);
        var stale = spec.ToArray();
        stale[10]--;
        server.ProcessIncomingDatagram(stale);
        server.ProcessIncomingDatagram(finished);
        Assert.Equal("connecting", server.State);
        server.ProcessIncomingDatagram(warning);
        server.ProcessIncomingDatagram(spec);
        server.ProcessIncomingDatagram(spec);
        server.ProcessIncomingDatagram(finished);
        while (toClient.TryDequeue(out var response)) client.ProcessIncomingDatagram(response);
        Assert.Equal("connected", client.State);
        Assert.Equal("connected", server.State);
        Assert.Equal(expected, (int)client.CipherSuite);
        Assert.Equal(client.CipherSuite, server.CipherSuite);
        Assert.NotNull(client.SrtpLocalMasterKey);
        Assert.Equal(client.SrtpLocalMasterKey, server.SrtpRemoteMasterKey);

        var received = new List<byte[]>();
        server.OnApplicationDataReceived += received.Add;
        client.SendApplicationData([42]);
        server.ProcessIncomingDatagram(toServer.Dequeue());
        Assert.Equal(new byte[] { 42 }, Assert.Single(received));
        server.ProcessIncomingDatagram([21, 0xfe, 0xfd, 0, 0, 0, 0, 0, 0, 0, 99, 0, 2, 2, 40]);
        client.Close();
        var close = toServer.Dequeue();
        Assert.Equal(21, close[0]);
        Assert.Equal(1, close[4]);
        var damaged = close.ToArray();
        damaged[^1] ^= 1;
        server.ProcessIncomingDatagram(damaged);
        Assert.Equal("connected", server.State);
        server.ProcessIncomingDatagram(close);
        Assert.Equal("closed", server.State);
        Assert.Single(toClient);
    }

    [Fact]
    public void PlaintextHandshakeAndAlertShareAReplayWindow()
    {
        using var client = new DtlsTransport(TimeProvider.System, false);
        using var server = new DtlsTransport(TimeProvider.System, false) { IsClient = false };
        client.OnDatagramToSend += server.ProcessIncomingDatagram;
        server.StartHandshake();
        client.StartHandshake();
        byte[] fatal = [21, 0xfe, 0xfd, 0, 0, 0, 0, 0, 0, 0, 0, 0, 2, 2, 40];
        server.ProcessIncomingDatagram(fatal);
        Assert.Equal("connecting", server.State);
        fatal[10]++;
        server.ProcessIncomingDatagram(fatal);
        Assert.Equal("failed", server.State);
        server.StartHandshake();
        Assert.Equal("failed", server.State);
    }

    [Fact]
    public void RejectsMissingOrUnsupportedSuites()
    {
        var hello = new byte[40];
        hello[37] = 2;
        Assert.Throws<CryptographicException>(() => DtlsTransport.SelectCipherSuite(hello, false));
        hello[38] = 0xc0;
        hello[39] = 0x2b;
        Assert.Throws<CryptographicException>(() => DtlsTransport.SelectCipherSuite(hello, true));
        Assert.Throws<CryptographicException>(() => DtlsTransport.SelectCipherSuite(hello[..39], false));
    }
}
