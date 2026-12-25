#if ENABLE_LIGHTING
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using FanControl.LianLi.Devices;
using FanControl.LianLi.OpenRgb;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Tests.Fakes;
using Xunit;

namespace FanControl.LianLi.Tests.OpenRgb;

/// <summary>
/// The server on fake sockets: each client served packet by packet, every way a client can misbehave
/// closing only that client (each kind logged once), at most four clients, the listener on its own
/// thread, and everything closed at Dispose.
/// </summary>
public sealed class OpenRgbServerTests : IDisposable {
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "lianli-openrgb-server-" + Guid.NewGuid().ToString("N"));
    private readonly FakeLoopbackListenerApi _api = new FakeLoopbackListenerApi();
    private readonly FakeLogger _log = new FakeLogger();
    private readonly CoolerHandoff _cooler = new CoolerHandoff(new FakeClock());
    private readonly OpenRgbLookFile _looks;

    public OpenRgbServerTests() {
        _looks = new OpenRgbLookFile(_directory, new FakeDeviceCallClock());
    }

    public void Dispose() {
        if (Directory.Exists(_directory)) {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private OpenRgbServer NewServer(FakeDeviceCallClock? clock = null, FakeTransferDelay? delay = null)
        => new OpenRgbServer(
            new[] { new OpenRgbRing("LianLi/0", _cooler) }, _looks, "2.0.9", _api, clock ?? new FakeDeviceCallClock(), delay ?? new FakeTransferDelay(), _log);

    private static byte[] U32(long value) => new OpenRgbWriter().UInt32(value).ToArray();

    [Fact]
    public void AClient_IsAnsweredPacketByPacket_UntilItLeaves() {
        using OpenRgbServer server = NewServer();
        var client = new FakeLoopbackConnection();
        byte[] version = OpenRgbProtocol.Packet(0, 40, U32(5));
        client.Send(version.Take(5).ToArray());
        client.Send(version.Skip(5).ToArray());
        client.Send(OpenRgbProtocol.Packet(0, 50, System.Text.Encoding.ASCII.GetBytes("OpenRGB\0")));
        client.Send(OpenRgbProtocol.Packet(0, 0, Array.Empty<byte>()));
        client.Send(OpenRgbProtocol.Packet(0, 50, System.Text.Encoding.ASCII.GetBytes("OpenRGB\0")));

        server.Serve(client);

        Assert.Equal(new[] { OpenRgbProtocol.Packet(0, 40, U32(6)), OpenRgbProtocol.Packet(0, 0, U32(1)) }, client.Writes);
        Assert.True(client.Disposed);
        Assert.Equal(OpenRgbServer.FirstPacketTimeoutMilliseconds, client.Timeouts[0]); // a first packet is due at once
        Assert.Contains(System.Threading.Timeout.Infinite, client.Timeouts); // after it, a client may idle
        Assert.All(client.Timeouts.Skip(1).Where(t => t != System.Threading.Timeout.Infinite), t => Assert.InRange(t, 1, 10000));
        Assert.Equal(new[] { "OpenRGB: client \"OpenRGB\" connected" }, _log.Messages);
    }

    // Any program can connect as often as it likes under any name: the names of the first few are
    // logged, then one line says the rest are not.
    [Fact]
    public void ClientNames_AreLoggedForTheFirstFewClientsOnly() {
        using OpenRgbServer server = NewServer();
        for (int i = 0; i < OpenRgbServer.MaximumClientNamesLogged + 3; i++) {
            var client = new FakeLoopbackConnection();
            client.Send(OpenRgbProtocol.Packet(0, 50, System.Text.Encoding.ASCII.GetBytes("client " + i + "\0")));
            server.Serve(client);
        }

        Assert.Equal(
            Enumerable.Range(0, OpenRgbServer.MaximumClientNamesLogged)
                .Select(i => "OpenRGB: client \"client " + i + "\" connected")
                .Append("OpenRGB: more clients connected; their names are not logged until the next refresh"),
            _log.Messages);
    }

    // A connection that fails before it is accepted costs only itself: the listener says so once,
    // waits a moment after each failure and listens on.
    [Fact]
    public void AFailedAccept_IsLoggedOnce_AndTheServerListensOn() {
        var delay = new FakeTransferDelay();
        delay.OnWait = () => {
            if (delay.Waits.Count == 3) {
                _api.Listener.AcceptFails = null;
            }
        };
        _api.Listener.AcceptFails = new SocketException((int)SocketError.ConnectionReset);
        using OpenRgbServer server = NewServer(delay: delay);
        var client = new FakeLoopbackConnection { BlockWhenEmpty = true };
        client.Send(OpenRgbProtocol.Packet(0, 40, U32(6)));
        _api.Listener.Connect(client);

        server.Start();

        Assert.True(SpinWait.SpinUntil(() => client.Writes.Count == 1, TimeSpan.FromSeconds(10)));
        Assert.Equal(new[] { 250, 250, 250 }, delay.Waits.ToArray());
        Assert.Single(_log.Messages, m => m.StartsWith("OpenRGB: a client could not be accepted (", StringComparison.Ordinal)
            && m.EndsWith("); the server listens on, waiting 250 ms after each failure (logged once until one is accepted)", StringComparison.Ordinal));
        Assert.Contains("OpenRGB: clients are accepted again", _log.Messages);
        Assert.False(server.HasStopped);
    }

    [Fact]
    public void AFailedAccept_AsTheServerStops_EndsTheListenerQuietly() {
        var delay = new FakeTransferDelay();
        OpenRgbServer server = NewServer(delay: delay);
        server.Start();
        Assert.True(_api.Listener.Accepting.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        _api.Listener.AcceptFails = new SocketException((int)SocketError.Interrupted);

        server.Dispose();

        Assert.True(server.HasStopped);
        Assert.Empty(delay.Waits);
        Assert.DoesNotContain(_log.Messages, m => m.Contains("accepted") || m.Contains("stopped"));
    }

    [Fact]
    public void AMalformedPacket_ClosesTheClient_AndEachKindIsLoggedOnce() {
        using OpenRgbServer server = NewServer();
        for (int i = 0; i < 2; i++) {
            var client = new FakeLoopbackConnection();
            byte[] packet = OpenRgbProtocol.Packet(0, 0, Array.Empty<byte>());
            packet[0] = (byte)'X';
            client.Send(packet);
            client.Send(OpenRgbProtocol.Packet(0, 0, Array.Empty<byte>()));

            server.Serve(client);

            Assert.Empty(client.Writes);
            Assert.True(client.Disposed);
        }

        Assert.Equal(new[] { "OpenRGB: a client sent a packet that does not start with ORGB, so it was disconnected (logged once)" }, _log.Messages);
    }

    [Fact]
    public void ACommandTheRingCannotTake_ClosesTheClient() {
        using OpenRgbServer server = NewServer();
        var client = new FakeLoopbackConnection();
        client.Send(OpenRgbProtocol.Packet(3, 1, Array.Empty<byte>()));

        server.Serve(client);

        Assert.Equal(new[] { "OpenRGB: a client sent a controller the server does not have, so it was disconnected (logged once)" }, _log.Messages);
    }

    [Fact]
    public void APacketThatDoesNotArriveWholeInTenSeconds_ClosesTheClient() {
        using OpenRgbServer server = NewServer(new FakeDeviceCallClock(stepMilliseconds: 20000));
        var client = new FakeLoopbackConnection();
        client.Send(OpenRgbProtocol.Packet(0, 0, Array.Empty<byte>()));

        server.Serve(client);

        Assert.Equal(new[] { "OpenRGB: a client was disconnected: a packet did not arrive whole within 10000 ms (logged once)" }, _log.Messages);
    }

    [Fact]
    public void AClientThatLeavesMidPacket_OrCannotBeWrittenTo_IsClosed() {
        using OpenRgbServer server = NewServer();
        var leaving = new FakeLoopbackConnection();
        leaving.Send(OpenRgbProtocol.Packet(0, 40, U32(5)).Take(18).ToArray());
        server.Serve(leaving);

        var deaf = new FakeLoopbackConnection { WriteFails = new IOException("An existing connection was forcibly closed.") };
        deaf.Send(OpenRgbProtocol.Packet(0, 40, U32(5)));
        server.Serve(deaf);

        Assert.Equal(
            new[] {
                "OpenRGB: a client was disconnected: the client closed its end in the middle of a packet (logged once)",
                "OpenRGB: a client was disconnected: An existing connection was forcibly closed. (logged once)",
            },
            _log.Messages);
        Assert.True(deaf.Disposed);
    }

    [Fact]
    public void TheServer_ListensOn6743_ServesItsClientsOnTheirOwnThreads_AndClosesEverythingAtDispose() {
        var server = NewServer();
        var client = new FakeLoopbackConnection { BlockWhenEmpty = true };
        client.Send(OpenRgbProtocol.Packet(0, 40, U32(6)));

        server.Start();
        _api.Listener.Connect(client);

        Assert.True(SpinWait.SpinUntil(() => client.Writes.Count == 1, TimeSpan.FromSeconds(10)));
        Assert.Equal(1, server.ClientCount);
        Assert.Equal(new[] { 6743 }, _api.Ports);
        Assert.Contains(
            "OpenRGB: SDK server listening on 127.0.0.1:6743 for 1 screen ring(s); in OpenRGB, add 127.0.0.1:6743 under Settings, SDK Client",
            _log.Messages);

        server.Dispose();

        Assert.True(server.HasStopped);
        Assert.True(client.Disposed);
        Assert.True(_api.Listener.Disposed);
        Assert.True(SpinWait.SpinUntil(() => server.ClientCount == 0, TimeSpan.FromSeconds(10)));
        Assert.DoesNotContain(_log.Messages, m => m.Contains("disconnected") || m.Contains("stopped"));
        server.Dispose();
    }

    [Fact]
    public void AFifthClient_IsTurnedAway_AndThatIsLoggedOnce() {
        using OpenRgbServer server = NewServer();
        FakeLoopbackConnection[] clients = Enumerable.Range(0, 6).Select(_ => new FakeLoopbackConnection { BlockWhenEmpty = true }).ToArray();

        foreach (FakeLoopbackConnection client in clients) {
            server.Accept(client);
        }

        Assert.Equal(4, server.ClientCount);
        Assert.False(clients[3].Disposed);
        Assert.True(clients[4].Disposed);
        Assert.True(clients[5].Disposed);
        Assert.Single(_log.Messages, m => m == "OpenRGB: a client was turned away: 4 are connected already, the most taken (logged once)");
    }

    [Fact]
    public void AClientWhoseThreadCannotStart_IsClosed_AndKeepsNoSlot() {
        using OpenRgbServer server = NewServer();
        Action<Thread> start = server.StartThread;
        server.StartThread = _ => throw new ThreadStateException("no thread");
        for (int i = 0; i < OpenRgbServer.MaximumClients; i++) {
            var refused = new FakeLoopbackConnection();
            server.Accept(refused);
            Assert.True(refused.Disposed);
        }

        Assert.Equal(0, server.ClientCount);
        Assert.Equal(new[] { "OpenRGB: a client was turned away: no thread could be started for it: no thread (logged once)" }, _log.Messages);

        server.StartThread = start;
        var client = new FakeLoopbackConnection { BlockWhenEmpty = true };
        server.Accept(client);
        Assert.Equal(1, server.ClientCount);
        Assert.False(client.Disposed);
    }

    [Fact]
    public void AClientAcceptedAsTheServerStops_IsClosed() {
        OpenRgbServer server = NewServer();
        server.Dispose();
        var client = new FakeLoopbackConnection();

        server.Accept(client);

        Assert.True(client.Disposed);
        Assert.Empty(_log.Messages);
    }

    [Fact]
    public void APortThatCannotBeHad_IsLogged_AndTheServerStops() {
        _api.ListenFails = new IOException("Only one usage of each socket address is normally permitted.");
        using OpenRgbServer server = NewServer();

        server.Start();

        Assert.True(SpinWait.SpinUntil(() => server.HasStopped, TimeSpan.FromSeconds(10)));
        Assert.Equal(new[] { "OpenRGB: the SDK server on 127.0.0.1:6743 stopped: Only one usage of each socket address is normally permitted." }, _log.Messages);
    }

    [Fact]
    public void AListenerThatFails_IsLogged_AndTheServerStops() {
        _api.Listener.AcceptFails = new IOException("The network went away.");
        using OpenRgbServer server = NewServer();

        server.Start();

        Assert.True(SpinWait.SpinUntil(() => server.HasStopped, TimeSpan.FromSeconds(10)));
        Assert.Contains("OpenRGB: the SDK server on 127.0.0.1:6743 stopped: The network went away.", _log.Messages);
    }

    [Fact]
    public void AListenerThatOpensAfterDispose_IsClosedAtOnce_AndTheSlowStopIsLogged() {
        using var gate = new ManualResetEventSlim(false);
        _api.ListenGate = gate;
        var server = NewServer();
        server.Start();
        Assert.True(SpinWait.SpinUntil(() => _api.Ports.Count == 1, TimeSpan.FromSeconds(10)));

        server.Dispose();
        gate.Set();

        Assert.True(SpinWait.SpinUntil(() => server.HasStopped, TimeSpan.FromSeconds(10)));
        Assert.True(_api.Listener.Disposed);
        Assert.Equal(new[] { "OpenRGB: a thread of the SDK server was still running at Close; it stops when its socket call returns" }, _log.Messages);
    }

    // FanControl waits for the stop, so clients that do not end cost it one wait together, not one each.
    [Fact]
    public void ClientsThatDoNotStop_AreWaitedForTogether() {
        using var hold = new ManualResetEventSlim(false);
        OpenRgbServer server = NewServer();
        var clients = new List<FakeLoopbackConnection>();
        for (int i = 0; i < OpenRgbServer.MaximumClients; i++) {
            var client = new FakeLoopbackConnection { HoldGate = hold };
            clients.Add(client);
            server.Accept(client);
            Assert.True(client.Reading.Wait(TestWait.Eventually, TestContext.Current.CancellationToken));
        }

        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        server.Dispose();
        elapsed.Stop();
        hold.Set();

        Assert.InRange(elapsed.ElapsedMilliseconds, 900, 2900); // one after another they took four seconds
        Assert.Equal(new[] { "OpenRGB: a thread of the SDK server was still running at Close; it stops when its socket call returns" }, _log.Messages);
        Assert.All(clients, client => Assert.True(client.Disposed));
        Assert.True(SpinWait.SpinUntil(() => server.ClientCount == 0, TestWait.Eventually));
    }

    // A look a client saved too soon after the last write is kept for a later one; the server's stop
    // is the last chance, so it is written then.
    [Fact]
    public void Dispose_WritesALookStillKept() {
        var log = new FakeLogger();
        OpenRgbServer server = NewServer();
        _looks.Save("LianLi/0", Galahad2RingLook.DirectOf(new RgbColor(1, 2, 3)), log);
        _looks.Save("LianLi/0", Galahad2RingLook.DirectOf(new RgbColor(4, 5, 6)), log);
        Assert.Equal(new RgbColor(1, 2, 3), new OpenRgbLookFile(_directory, new FakeDeviceCallClock()).Load(log)["LianLi/0"].Colors[0]);

        server.Dispose();

        Assert.Equal(new RgbColor(4, 5, 6), new OpenRgbLookFile(_directory, new FakeDeviceCallClock()).Load(log)["LianLi/0"].Colors[0]);
        Assert.Equal("OpenRGB: the screen ring looks saved meanwhile are written to " + _looks.FilePath, _log.Messages[^1]);
    }

    [Fact]
    public void AServerNeverStarted_HasStopped()
        => Assert.True(NewServer().HasStopped);

    [Fact]
    public void NullArguments_AreRejected() {
        var rings = Array.Empty<OpenRgbRing>();
        OpenRgbLookFile looks = _looks;
        var clock = new FakeDeviceCallClock();
        var delay = new FakeTransferDelay();
        Assert.Throws<ArgumentNullException>(() => new OpenRgbServer(null!, looks, "v", _api, clock, delay, _log));
        Assert.Throws<ArgumentNullException>(() => new OpenRgbServer(rings, null!, "v", _api, clock, delay, _log));
        Assert.Throws<ArgumentNullException>(() => new OpenRgbServer(rings, looks, null!, _api, clock, delay, _log));
        Assert.Throws<ArgumentNullException>(() => new OpenRgbServer(rings, looks, "v", null!, clock, delay, _log));
        Assert.Throws<ArgumentNullException>(() => new OpenRgbServer(rings, looks, "v", _api, null!, delay, _log));
        Assert.Throws<ArgumentNullException>(() => new OpenRgbServer(rings, looks, "v", _api, clock, null!, _log));
        Assert.Throws<ArgumentNullException>(() => new OpenRgbServer(rings, looks, "v", _api, clock, delay, null!));
        using OpenRgbServer server = NewServer();
        Assert.Throws<ArgumentNullException>(() => server.Serve(null!));
        Assert.Throws<ArgumentNullException>(() => server.Accept(null!));
    }
}
#endif
