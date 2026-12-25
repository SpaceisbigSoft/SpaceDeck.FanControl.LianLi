using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Logging;
using FanControl.LianLi.Transport;

namespace FanControl.LianLi.SpaceDeck;

/// <summary>
/// Sends the plugin's readings to the SpaceDeck collector over its plugin pipe, from a thread of its
/// own, never from FanControl's calls. It connects as a write-only client with a 250 ms timeout and,
/// before writing anything, checks that the pipe's server is the <c>SpaceDeckCollector</c> service's
/// own process; then it sends <c>hello</c>, the catalog, and the values once a second, and the
/// catalog again whenever the set of readings changes. While the collector is absent it tries again
/// after a gap that doubles from one second to thirty, whether its service is stopped or does not exist
/// at all: an update of SpaceDeck removes the service for a moment, and someone may install SpaceDeck
/// while FanControl runs. Once there is a catalog, it also says which of the coolers answer, when that
/// changes and every thirty seconds. A write that blocks for more than five
/// seconds drops the connection (the bound cancels it), and the next try reconnects. Readings only: nothing it does
/// reaches a device, and nothing that fails here leaves the thread, so fan control is the same with
/// or without it. Each run of failures is logged once, at its first failure, and each connection
/// once, as it is made, so a collector that stays away costs one line, not one every thirty seconds.
/// A run of failures ends only once a connection has lasted ten seconds, so a collector that takes
/// each connection and then turns the plugin away costs one line too, and tries that grow apart.
/// <see cref="Step"/> does one unit of work on the injected clock and says how long to wait for the
/// next; the thread only loops on it, so a test drives it without the thread.
/// </summary>
internal sealed class SpaceDeckPublisher : IDisposable {
    /// <summary>The collector's pipe, <c>\\.\pipe\SpaceDeck.Plugins</c>.</summary>
    public const string PipeName = "SpaceDeck.Plugins";

    /// <summary>The collector's Windows service, whose process must be the pipe's server.</summary>
    public const string ServiceName = "SpaceDeckCollector";

    /// <summary>How long a connect may wait for the pipe: the collector answers at once or is not there.</summary>
    public const int ConnectTimeoutMilliseconds = 250;

    /// <summary>The first gap between tries at a collector that is not there; it doubles from here.</summary>
    public const int FirstRetryMilliseconds = 1000;

    /// <summary>The longest gap between tries.</summary>
    public const int LongestRetryMilliseconds = 30000;

    /// <summary>How often the values are sent: about once a second, as the collector expects.</summary>
    public const int ValuesIntervalMilliseconds = 1000;

    /// <summary>How long one write may block before the connection is dropped.</summary>
    public const int WriteTimeoutMilliseconds = 5000;

    /// <summary>
    /// How old the last captured values may be before they are sent as nulls: FanControl stops
    /// updating the sensors while it refreshes, and a frozen value must not look like a reading.
    /// </summary>
    public const int StaleAfterMilliseconds = 5000;

    /// <summary>
    /// How often the devices' health is sent when nothing about it changes. A change goes out with the
    /// next values, so health adds at most a line a second to theirs, well inside the five a second the
    /// collector takes.
    /// </summary>
    public const int HealthIntervalMilliseconds = 30000;

    /// <summary>
    /// How long a connection must last before it counts as accepted: a collector that turns the plugin
    /// away (FanControl in a folder anyone can change) takes the connection, checks it, and closes it,
    /// so only one that lasts restarts the retry gap and lets the next failure be logged again.
    /// </summary>
    public const int AcceptedAfterMilliseconds = 10000;

    /// <summary>The name a write is bounded under, in the bound's own log line for a late failure.</summary>
    public const string WriteOperation = "SpaceDeck pipe write";

    // How long Dispose waits for the thread. FanControl waits for Close, and the thread is almost
    // always waiting between steps; one inside a write ends when its bound gives up on it.
    private const int StopTimeoutMilliseconds = 1000;

    private readonly SpaceDeckReadings _readings;
    private readonly INamedPipeApi _pipe;
    private readonly IServiceControlApi _services;
    private readonly IDeviceCallRunner _runner;
    private readonly IDeviceCallClock _clock;
    private readonly ILog _log;
    private readonly string _hello;
    private readonly IReadOnlyDictionary<string, IDeviceHealthSource> _health;
    private readonly Thread _thread;

    // Set to end the wait between steps early: by Dispose to stop, by the first Offer to send at once.
    private readonly AutoResetEvent _signal = new AutoResetEvent(false);

    // Guards setting and disposing _signal: the thread disposes it as its last act.
    private readonly object _signalGate = new object();

    // Written by FanControl's thread (Offer), read by the publishing thread: a reference swap of an
    // immutable snapshot, so neither ever waits for the other.
    private volatile Snapshot? _latest;
    private volatile bool _stop;
    private int _stopSignalled;
    private bool _started;
    private bool _signalDisposed;

    // The publishing thread's own state (or the test's, calling Step).
    private INamedPipeConnection? _connection;
    private string? _sentCatalog;
    private long _nextValuesAt;
    private long _nextConnectAt;
    private int _retryGap = FirstRetryMilliseconds;
    private long _nextHealthAt;
    private List<KeyValuePair<string, DeviceCondition>>? _sentHealth;
    private bool _failing;
    private long _connectedAt;
    private int _server;

    /// <summary>
    /// Create a publisher of <paramref name="readings"/> and of the <paramref name="health"/> of the
    /// devices that measure it, by hardware id; <see cref="Start"/> starts its thread.
    /// </summary>
    public SpaceDeckPublisher(
        SpaceDeckReadings readings,
        INamedPipeApi pipe,
        IServiceControlApi services,
        IDeviceCallRunner runner,
        IDeviceCallClock clock,
        ILog log,
        string plugin,
        string version,
        Guid instance,
        IReadOnlyDictionary<string, IDeviceHealthSource> health) {
        _readings = readings ?? throw new ArgumentNullException(nameof(readings));
        _health = health ?? throw new ArgumentNullException(nameof(health));
        _pipe = pipe ?? throw new ArgumentNullException(nameof(pipe));
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _hello = SpaceDeckPipeEncoder.Hello(plugin, version, instance.ToString("D"));
        _thread = new Thread(Loop) { IsBackground = true, Name = "LianLiSpaceDeck" };
    }

    /// <summary>Whether the thread has finished (or never ran).</summary>
    public bool HasStopped => !_started || !_thread.IsAlive;

    /// <summary>Start the publishing thread.</summary>
    public void Start() {
        _started = true;
        _thread.Start();
    }

    /// <summary>
    /// Capture the readings' values now, for the thread to send. Called on FanControl's own thread
    /// from the plugin's <c>Update</c>: a property read per sensor and a reference swap, nothing that
    /// waits.
    /// </summary>
    public void Capture() => Offer(_readings.Catalog, _readings.Capture());

    /// <summary>
    /// Hand the thread <paramref name="values"/> for <paramref name="catalog"/>, one per reading. The
    /// first values handed over wake the thread, so the catalog goes out as soon as there are values
    /// to follow it.
    /// </summary>
    public void Offer(SpaceDeckCatalog catalog, IReadOnlyList<float?> values) {
        if (catalog is null) {
            throw new ArgumentNullException(nameof(catalog));
        }

        if (values is null) {
            throw new ArgumentNullException(nameof(values));
        }

        if (values.Count != catalog.Sensors.Count) {
            throw new ArgumentException("One value is needed for each reading in the catalog.", nameof(values));
        }

        bool first = _latest is null;
        _latest = new Snapshot(catalog, values, _clock.NowMilliseconds);
        if (first) {
            Signal();
        }
    }

    /// <summary>
    /// Do one unit of work - connect, or send what is due - and return how long to wait before the
    /// next. Nothing escapes it: this runs on a thread the plugin starts itself.
    /// </summary>
    public int Step() {
        long now = _clock.NowMilliseconds;
        if (_connection is null && now < _nextConnectAt) {
            return Wait(_nextConnectAt - now);
        }

        try {
            INamedPipeConnection? connection = _connection ?? Connect(now);
            if (connection is null) {
                return Wait(_nextConnectAt - now);
            }

            return Publish(now, connection);
        }
#pragma warning disable CA1031 // resilience: this runs on a thread of the plugin's own, where an escaping exception ends FanControl's process, and readings for SpaceDeck never matter more than the fans
        catch (Exception ex) {
#pragma warning restore CA1031
            Disconnect();
            Failed(ex.Message, now);
            return Wait(_nextConnectAt - now);
        }
    }

    /// <summary>
    /// Stop the thread and wait a bounded time for it; one still inside a write ends when the write's
    /// bound gives up on it, and closes the connection itself. Idempotent.
    /// </summary>
    public void Dispose() {
        if (Interlocked.Exchange(ref _stopSignalled, 1) == 1) {
            return;
        }

        _stop = true;
        Signal();
        if (!_started) {
            Disconnect();
            ReleaseSignal();
        } else if (!_thread.Join(StopTimeoutMilliseconds)) {
            _log.Write("SpaceDeck: the publisher was still inside a write at Close; it stops when the write returns");
        }
    }

    // The service first: its process is what the pipe's server must be, so with no service there is
    // nothing to connect to. Returns the connection, hello sent, or null.
    private INamedPipeConnection? Connect(long now) {
        int? collector = _services.QueryProcessId(ServiceName);
        if (collector is null) {
            Failed("there is no " + ServiceName + " service, so it is not installed", now);
            return null;
        }

        if (collector.Value == 0) {
            Failed("the " + ServiceName + " service is not running", now);
            return null;
        }

        INamedPipeConnection? connection = _pipe.TryConnect(PipeName, ConnectTimeoutMilliseconds);
        if (connection is null) {
            Failed(string.Format(CultureInfo.InvariantCulture, "its pipe took no connection within {0} ms", ConnectTimeoutMilliseconds), now);
            return null;
        }

        // The service is asked again once the server is known: its process id was read before the
        // connect, and a service that stopped in between can have left that id to another process,
        // whose pipe the connect then reached. The server is the collector only if the service still
        // runs in it after the connect.
        int server;
        int? collectorAfter;
        try {
            server = connection.ReadServerProcessId();
            collectorAfter = _services.QueryProcessId(ServiceName);
        } catch {
            connection.Dispose();
            throw;
        }

        if (server != collector.Value) {
            connection.Dispose();
            Failed(string.Format(
                CultureInfo.InvariantCulture,
                "the pipe's server is process {0}, not the {1} service's process {2}, so it was left without a word",
                server,
                ServiceName,
                collector.Value), now);
            return null;
        }

        if (collectorAfter != server) {
            connection.Dispose();
            Failed(string.Format(
                CultureInfo.InvariantCulture,
                "the {0} service no longer runs in process {1}, the pipe's server, so it was left without a word",
                ServiceName,
                server), now);
            return null;
        }

        _connection = connection;
        _sentCatalog = null;
        _nextValuesAt = now;
        _sentHealth = null;
        _connectedAt = now;
        _server = server;

        // During a run of failures a connection is said to be made only once it has lasted (Accepted).
        if (!_failing) {
            LogConnected();
        }

        Write(connection, _hello);
        return connection;
    }

    // A connection that has lasted ends the run of failures: the gap starts again from the first,
    // and the next failure is logged.
    private void Accepted(long now) {
        if (!_failing || now - _connectedAt < AcceptedAfterMilliseconds) {
            return;
        }

        _failing = false;
        _retryGap = FirstRetryMilliseconds;
        LogConnected();
    }

    private void LogConnected() => _log.Write(string.Format(
        CultureInfo.InvariantCulture,
        "SpaceDeck: connected to SpaceDeck's collector (process {0}); sending {1} reading(s) of {2} device(s) once a second",
        _server,
        _readings.Catalog.Sensors.Count,
        _readings.Catalog.Hardware.Count));

    // The catalog goes before any values for it, and again whenever the set of readings changes;
    // the values go once a second.
    private int Publish(long now, INamedPipeConnection connection) {
        Accepted(now);
        Snapshot? latest = _latest;
        if (latest is null) {
            return ValuesIntervalMilliseconds;
        }

        if (!string.Equals(latest.Catalog.Line, _sentCatalog, StringComparison.Ordinal)) {
            Write(connection, latest.Catalog.Line);
            _sentCatalog = latest.Catalog.Line;
        }

        // Asked again: connecting and the lines above can each have waited for a slow collector, and the
        // values must not go out as current when they have grown old meanwhile.
        now = _clock.NowMilliseconds;
        if (now >= _nextValuesAt) {
            IReadOnlyList<float?> values = now - latest.CapturedAt > StaleAfterMilliseconds
                ? new float?[latest.Values.Count]
                : latest.Values;
            Write(connection, SpaceDeckPipeEncoder.Values(values));
            _nextValuesAt = now + ValuesIntervalMilliseconds;
            PublishHealth(now, connection, latest.Catalog);
        }

        return Wait(_nextValuesAt - now);
    }

    // Beside the values, so at most once a second: on a connection's first, when a device's state or the
    // reason for it has changed, and every half minute, which keeps the seconds current. Only devices
    // the collector knows from the catalog are named.
    private void PublishHealth(long now, INamedPipeConnection connection, SpaceDeckCatalog catalog) {
        var health = new List<KeyValuePair<string, DeviceCondition>>();
        foreach (SpaceDeckHardware hardware in catalog.Hardware) {
            if (_health.TryGetValue(hardware.Id, out IDeviceHealthSource? source)) {
                health.Add(new KeyValuePair<string, DeviceCondition>(hardware.Id, source.Condition));
            }
        }

        if (health.Count == 0 || (now < _nextHealthAt && SaysTheSame(health, _sentHealth))) {
            return;
        }

        Write(connection, SpaceDeckPipeEncoder.Health(health));
        _sentHealth = health;
        _nextHealthAt = now + HealthIntervalMilliseconds;
    }

    private static bool SaysTheSame(
        List<KeyValuePair<string, DeviceCondition>> health, List<KeyValuePair<string, DeviceCondition>>? sent) {
        if (sent is null || sent.Count != health.Count) {
            return false;
        }

        for (int i = 0; i < health.Count; i++) {
            if (health[i].Key != sent[i].Key || health[i].Value.Health != sent[i].Value.Health || health[i].Value.Reason != sent[i].Value.Reason) {
                return false;
            }
        }

        return true;
    }

    // One line, bounded: a collector that stops reading fills the pipe and the write blocks, so after
    // the bound the connection is closed and the write cancelled, and the failure reconnects.
    private void Write(INamedPipeConnection connection, string line) {
        byte[] bytes = Encoding.UTF8.GetBytes(line);
        if (!_runner.TryRun(WriteOperation, _ => connection.Write(bytes), WriteTimeoutMilliseconds, connection.Dispose, NothingToRelease)) {
            _connection = null;
            throw new TimeoutException(string.Format(
                CultureInfo.InvariantCulture, "a write blocked for more than {0} ms, so the connection was dropped", WriteTimeoutMilliseconds));
        }
    }

    private static void NothingToRelease() {
    }

    // The first failure of a run is logged; the next try waits a gap that doubles up to the longest.
    private void Failed(string reason, long now) {
        if (!_failing) {
            _failing = true;
            _log.Write(string.Format(
                CultureInfo.InvariantCulture,
                "SpaceDeck: not connected to SpaceDeck's collector ({0}); trying again in the background, at most every {1} s",
                reason,
                LongestRetryMilliseconds / 1000));
        }

        _nextConnectAt = now + _retryGap;
        _retryGap = Math.Min(_retryGap * 2, LongestRetryMilliseconds);
    }

    private void Disconnect() {
        _connection?.Dispose();
        _connection = null;
    }

    private static int Wait(long milliseconds) => (int)Math.Max(0, Math.Min(milliseconds, LongestRetryMilliseconds));

    private void Signal() {
        lock (_signalGate) {
            if (!_signalDisposed) {
                _ = _signal.Set();
            }
        }
    }

    private void ReleaseSignal() {
        lock (_signalGate) {
            _signalDisposed = true;
            _signal.Dispose();
        }
    }

    private void Loop() {
        try {
            while (!_stop) {
                _ = _signal.WaitOne(Step());
            }
        } finally {
            Disconnect();
            ReleaseSignal();
        }
    }

    // What FanControl's thread hands the publishing thread: never changed once made.
    private sealed class Snapshot {
        public Snapshot(SpaceDeckCatalog catalog, IReadOnlyList<float?> values, long capturedAt) {
            Catalog = catalog;
            Values = values;
            CapturedAt = capturedAt;
        }

        public SpaceDeckCatalog Catalog { get; }

        public IReadOnlyList<float?> Values { get; }

        public long CapturedAt { get; }
    }
}
