#if ENABLE_LIGHTING
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using FanControl.LianLi.Logging;
using FanControl.LianLi.Transport;

namespace FanControl.LianLi.OpenRgb;

/// <summary>
/// The OpenRGB SDK server for the coolers' screen rings: a TCP listener on <c>127.0.0.1:6743</c> (not
/// OpenRGB's own 6742, so OpenRGB can connect to it as a client), on a thread of its own, and a thread
/// per client, at most <see cref="MaximumClients"/>. It may run as LocalSystem, inside FanControl's
/// service, and any program on this PC can connect, so a client is taken for hostile: a packet is at
/// most 64 KiB, must arrive whole within <see cref="PacketTimeoutMilliseconds"/> of its first byte, and
/// must decode exactly (<see cref="OpenRgbSession"/>); anything else closes that client, and each kind
/// of failure is logged once for the life of the server. A client has <see cref="FirstPacketTimeoutMilliseconds"/>
/// to send its first packet, as every OpenRGB client does at once, so a connection that never says a
/// word does not hold a slot; after that one that sends nothing is left connected, as OpenRGB's clients
/// stay connected without a word. The names clients give are logged for the first
/// <see cref="MaximumClientNamesLogged"/> only, since any program can connect as often as it likes under
/// any name. A connection that fails before it is accepted costs only itself: the listener waits
/// <see cref="AcceptRetryMilliseconds"/> and listens on. No packet ever reaches a cooler: a command only
/// changes an <see cref="OpenRgbRing"/>, which hands the look to the cooler's own worker.
/// <see cref="Dispose"/> closes the listener and every client and waits a bounded time.
/// </summary>
internal sealed class OpenRgbServer : IDisposable {
    /// <summary>The port, beside OpenRGB's own 6742.</summary>
    public const int Port = 6743;

    /// <summary>The most clients at once; another is closed as soon as it connects.</summary>
    public const int MaximumClients = 4;

    /// <summary>How long a packet may take to arrive once its first byte has.</summary>
    public const int PacketTimeoutMilliseconds = 10000;

    /// <summary>How long a reply may wait for a client that does not read.</summary>
    public const int WriteTimeoutMilliseconds = 5000;

    /// <summary>How long a client may take to send its first packet once it has connected.</summary>
    public const int FirstPacketTimeoutMilliseconds = 10000;

    /// <summary>How many clients' names are logged for the life of the server.</summary>
    public const int MaximumClientNamesLogged = 8;

    /// <summary>
    /// How long the listener waits after a connection that failed before it was accepted; shorter than
    /// the stop's wait, so a stop during it still finds the thread gone.
    /// </summary>
    public const int AcceptRetryMilliseconds = 250;

    // How long Dispose waits for all the threads together; closing their sockets ends what they wait on.
    private const int StopTimeoutMilliseconds = 1000;

    private readonly IReadOnlyList<OpenRgbRing> _rings;
    private readonly OpenRgbLookFile _looks;
    private readonly string _version;
    private readonly ILoopbackListenerApi _api;
    private readonly IDeviceCallClock _clock;
    private readonly ITransferDelay _delay;
    private readonly ILog _log;
    private readonly Thread _thread;

    // Guards the listener, the clients and the log's record of what it has said.
    private readonly object _gate = new object();
    private readonly List<ILoopbackConnection> _clients = new List<ILoopbackConnection>();
    private readonly List<Thread> _clientThreads = new List<Thread>();
    private readonly HashSet<string> _logged = new HashSet<string>(StringComparer.Ordinal);
    private int _clientNamesLogged;
    private ILoopbackListener? _listener;
    private volatile bool _stop;
    private int _stopSignalled;
    private bool _started;

    // The listening thread's own: whether accepting has been failing since the last client accepted.
    private bool _acceptFailing;

    /// <summary>
    /// A server for <paramref name="rings"/>, by their OpenRGB index, that waits through
    /// <paramref name="delay"/> after a failed accept; <see cref="Start"/> starts it.
    /// </summary>
    public OpenRgbServer(
        IReadOnlyList<OpenRgbRing> rings,
        OpenRgbLookFile looks,
        string version,
        ILoopbackListenerApi api,
        IDeviceCallClock clock,
        ITransferDelay delay,
        ILog log) {
        _rings = rings ?? throw new ArgumentNullException(nameof(rings));
        _looks = looks ?? throw new ArgumentNullException(nameof(looks));
        _version = version ?? throw new ArgumentNullException(nameof(version));
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _delay = delay ?? throw new ArgumentNullException(nameof(delay));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _thread = new Thread(Listen) { IsBackground = true, Name = "LianLiOpenRgb" };
    }

    /// <summary>Whether the listening thread has finished (or never ran).</summary>
    public bool HasStopped => !_started || !_thread.IsAlive;

    /// <summary>Starts a client's thread; settable so a test can see one refused.</summary>
    internal Action<Thread> StartThread { get; set; } = thread => thread.Start();

    /// <summary>How many clients are connected now.</summary>
    public int ClientCount {
        get {
            lock (_gate) {
                return _clients.Count;
            }
        }
    }

    /// <summary>Start listening, on the server's own thread.</summary>
    public void Start() {
        _started = true;
        _thread.Start();
    }

    /// <summary>
    /// Talk to one client until it leaves, breaks a rule or the server stops, then close it. Runs on
    /// the client's own thread; nothing escapes it.
    /// </summary>
    public void Serve(ILoopbackConnection connection) {
        if (connection is null) {
            throw new ArgumentNullException(nameof(connection));
        }

        var session = new OpenRgbSession(_rings, _looks, _version, _log);
        bool first = true;
        bool named = false;
        try {
            var header = new byte[OpenRgbProtocol.HeaderLength];
            while (ReadPacketStart(connection, header, first)) {
                first = false;
                long deadline = _clock.NowMilliseconds + PacketTimeoutMilliseconds;
                ReadExactly(connection, header, 1, header.Length - 1, deadline);
                int size = OpenRgbProtocol.ReadHeader(header, out long deviceIndex, out long packetId);
                var payload = new byte[size];
                ReadExactly(connection, payload, 0, size, deadline);
                foreach (byte[] reply in session.Handle(deviceIndex, packetId, payload)) {
                    connection.Write(reply, WriteTimeoutMilliseconds);
                }

                if (!named && session.ClientName is string name) {
                    named = true;
                    LogClientName(name);
                }
            }
        }
#pragma warning disable CA1031 // resilience: this runs on a thread of the plugin's own, where an escaping exception ends FanControl's process; a client that misbehaves costs only its connection
        catch (Exception ex) {
#pragma warning restore CA1031
            if (!_stop) {
                LogOnce(ex is FormatException
                    ? "OpenRGB: a client sent " + ex.Message + ", so it was disconnected (logged once)"
                    : "OpenRGB: a client was disconnected: " + ex.Message + " (logged once)");
            }
        } finally {
            lock (_gate) {
                _ = _clients.Remove(connection);
            }

            connection.Dispose();
        }
    }

    /// <summary>
    /// Close the listener and every client, wait a bounded time for their threads, and write any ring
    /// look a client saved that is still kept for a later write. Idempotent.
    /// </summary>
    public void Dispose() {
        if (Interlocked.Exchange(ref _stopSignalled, 1) == 1) {
            return;
        }

        Thread[] threads;
        lock (_gate) {
            _stop = true;
            _listener?.Dispose();
            foreach (ILoopbackConnection client in _clients) {
                client.Dispose();
            }

            threads = _clientThreads.ToArray();
        }

        // They are waited for on a thread of its own, so one bounded wait covers them all: FanControl
        // waits for this, and four stuck clients must not cost it a wait each.
        var joiner = new Thread(() => {
            if (_started) {
                _thread.Join();
            }

            foreach (Thread thread in threads) {
                thread.Join();
            }
        }) {
            IsBackground = true,
            Name = "LianLiOpenRgbStop",
        };
        joiner.Start();
        if (!joiner.Join(StopTimeoutMilliseconds)) {
            _log.Write("OpenRGB: a thread of the SDK server was still running at Close; it stops when its socket call returns");
        }

        _looks.Flush(_log);
    }

    // The first byte of a packet, waited for as long as the client likes once it has sent one packet;
    // false when the client has closed its end, which ends the conversation without a word.
    private static bool ReadPacketStart(ILoopbackConnection connection, byte[] header, bool first)
        => connection.Read(header, 0, 1, first ? FirstPacketTimeoutMilliseconds : Timeout.Infinite) > 0;

    private void ReadExactly(ILoopbackConnection connection, byte[] buffer, int offset, int count, long deadline) {
        int read = 0;
        while (read < count) {
            long left = deadline - _clock.NowMilliseconds;
            if (left <= 0) {
                throw new TimeoutException(string.Format(
                    CultureInfo.InvariantCulture, "a packet did not arrive whole within {0} ms", PacketTimeoutMilliseconds));
            }

            int got = connection.Read(buffer, offset + read, count - read, (int)left);
            if (got <= 0) {
                throw new EndOfStreamException("the client closed its end in the middle of a packet");
            }

            read += got;
        }
    }

    private void Listen() {
        try {
            ILoopbackListener listener = _api.Listen(Port);
            lock (_gate) {
                if (_stop) {
                    listener.Dispose();
                    return;
                }

                _listener = listener;
            }

            _log.Write(string.Format(
                CultureInfo.InvariantCulture,
                "OpenRGB: SDK server listening on 127.0.0.1:{0} for {1} screen ring(s); in OpenRGB, add 127.0.0.1:{0} under Settings, SDK Client",
                Port,
                _rings.Count));
            while (true) {
                ILoopbackConnection connection;
                try {
                    connection = listener.Accept();
                } catch (SocketException ex) when (!_stop) {
                    // A connection reset before it was accepted, say: it costs only itself.
                    AcceptFailed(ex);
                    continue;
                }

                if (_acceptFailing) {
                    _acceptFailing = false;
                    _log.Write("OpenRGB: clients are accepted again");
                }

                Accept(connection);
            }
        }
#pragma warning disable CA1031 // resilience: this runs on a thread of the plugin's own, where an escaping exception ends FanControl's process; without the server only the ring's OpenRGB control is lost
        catch (Exception ex) {
#pragma warning restore CA1031
            if (!_stop) {
                _log.Write("OpenRGB: the SDK server on 127.0.0.1:" + Port.ToString(CultureInfo.InvariantCulture) + " stopped: " + ex.Message);
            }
        }
    }

    /// <summary>
    /// Take <paramref name="connection"/>, just accepted, as a client on a thread of its own, or close it
    /// at once when the server is stopping or has as many clients as it takes.
    /// </summary>
    internal void Accept(ILoopbackConnection connection) {
        if (connection is null) {
            throw new ArgumentNullException(nameof(connection));
        }

        lock (_gate) {
            if (_stop || _clients.Count >= MaximumClients) {
                connection.Dispose();
                if (!_stop) {
                    LogOnce(string.Format(
                        CultureInfo.InvariantCulture, "OpenRGB: a client was turned away: {0} are connected already, the most taken (logged once)", MaximumClients));
                }

                return;
            }

            _clients.Add(connection);
            var thread = new Thread(() => Serve(connection)) { IsBackground = true, Name = "LianLiOpenRgbClient" };
            _ = _clientThreads.RemoveAll(t => !t.IsAlive);
            try {
                StartThread(thread);
            }
#pragma warning disable CA1031 // resilience: a process that cannot have another thread just now costs this client alone, not its slot or the server
            catch (Exception ex) {
#pragma warning restore CA1031
                _ = _clients.Remove(connection);
                connection.Dispose();
                LogOnce("OpenRGB: a client was turned away: no thread could be started for it: " + ex.Message + " (logged once)");
                return;
            }

            _clientThreads.Add(thread); // only once started: Dispose joins every thread in the list
        }
    }

    // On the listening thread: say once that accepting fails, and wait a moment before listening on.
    private void AcceptFailed(SocketException ex) {
        if (!_acceptFailing) {
            _acceptFailing = true;
            _log.Write(string.Format(
                CultureInfo.InvariantCulture,
                "OpenRGB: a client could not be accepted ({0}); the server listens on, waiting {1} ms after each failure (logged once until one is accepted)",
                ex.Message,
                AcceptRetryMilliseconds));
        }

        _delay.Wait(AcceptRetryMilliseconds);
    }

    // A client's name, for the first few clients that give one; one line more says the rest are not logged.
    private void LogClientName(string name) {
        string line;
        lock (_gate) {
            if (_clientNamesLogged > MaximumClientNamesLogged) {
                return;
            }

            _clientNamesLogged++;
            line = _clientNamesLogged <= MaximumClientNamesLogged
                ? "OpenRGB: client \"" + name + "\" connected"
                : "OpenRGB: more clients connected; their names are not logged until the next refresh";
        }

        _log.Write(line);
    }

    private void LogOnce(string line) {
        lock (_gate) {
            if (!_logged.Add(line)) {
                return;
            }
        }

        _log.Write(line);
    }
}
#endif
