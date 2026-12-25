using System;
using System.Globalization;
using FanControl.LianLi.Logging;

namespace FanControl.LianLi.Transport;

/// <summary>
/// When a transport whose handle has faulted tries the device again, what its health is meanwhile, and
/// what the log says about it. The tries follow a <see cref="DoublingBackoff"/>, and an open that
/// succeeds does not end them: a device whose USB side hangs still opens, and then never completes a
/// transfer. So a reopened device is on trial, and only once it has answered a read does a transfer that succeeds
/// <see cref="HealthyAfterMilliseconds"/> or more after the open, with no fault in between, end the
/// outage and start the schedule afresh: one that takes writes and never replies has not recovered. A device that did some of its work before it failed is tried
/// again after the first gap every time: one that takes its speeds but does not answer, or drops out
/// every few seconds, goes on being driven, and only one that does nothing waits longer and longer.
/// An outage costs the log a few lines however long it lasts: the first reopen, one line when the device
/// is taken as not answering, a summary after ten minutes, after an hour and then hourly, and one when
/// it answers again. A device that keeps dropping out writes the first and the second only for
/// <see cref="LoggedPerHour"/> outages in any <see cref="RepeatWindowMilliseconds"/>, and the next one
/// written says how many went unlogged (the controller's loop sums such a run up once an hour); both are
/// counted in a <see cref="ReopenLog"/> the process keeps per device
/// (<see cref="DeviceCallGate.ReopenLogOf"/>), so a refresh, which opens every transport again, does not
/// start the count afresh. It also holds what every transport keeps for its handle: whether the handle is
/// faulted, and the generation the controller above watches. Shared by <see cref="HidTransport"/> and
/// <see cref="WinUsbConnection"/>. Worker-thread only, like the handles, apart from
/// <see cref="IsFaulted"/> and <see cref="Generation"/>, which are read across threads.
/// </summary>
internal sealed class ReopenSchedule {
    /// <summary>
    /// How long a reopened device must go on working before it counts as recovered. Not its first
    /// success: one that takes writes but never replies would pass that every time.
    /// </summary>
    public const int HealthyAfterMilliseconds = 10000;

    /// <summary>
    /// A faulted device not offered a try for this long was not being driven: the PC slept. The outage is
    /// then measured from now, so a wake never finds a device already given up on.
    /// </summary>
    public const int PausedAfterMilliseconds = 60000;

    /// <summary>How many outages in any <see cref="RepeatWindowMilliseconds"/> write their lines, as the controller's own lines are limited.</summary>
    public const int LoggedPerHour = LogVolume.RunsLoggedPerHour;

    /// <summary>The span over which <see cref="LoggedPerHour"/> is counted.</summary>
    public const long RepeatWindowMilliseconds = LogVolume.HourMilliseconds;

    private const int FirstSummaryMilliseconds = 10 * 60 * 1000;
    private const int SummaryIntervalMilliseconds = 60 * 60 * 1000;

    private readonly string _devicePath;
    private readonly IDeviceCallClock _clock;
    private readonly ILog _log;
    private readonly DoublingBackoff _backoff;
    private readonly ReopenLog _reopenLog;
    private readonly ReopenLog _silenceLog;

    // Written only by the worker thread, but read by others too (a stand-in's rebuild thread raising
    // its adoption asks a FLEX receiver which sensors it drives, which reads the generation).
    private volatile bool _faulted;
    private volatile int _generation;

    private long? _lastGoodAt;

    // The outage, from the first fault to the recovery; null while there is none.
    private long? _outageSince;
    private long? _openedAt;       // when the reopen now on trial succeeded; null while none is
    private bool _answered;        // a read has succeeded during this trial
    private bool _worked;          // any transfer has succeeded during this trial
    private long _lastUsedAt;      // when a transfer was last offered on the faulted handle, or ended on a reopened one
    private int _faultedTransfers; // offered since the fault
    private int _tries;
    private int _failedTries;
    private DeviceFaultReason _reason;
    private string _firstError = string.Empty;
    private string _lastError = string.Empty;
    private string _lastGood = string.Empty;
    private bool _reopenLogged;
    private bool _silenceSeen;     // the device was taken as not answering in this outage
    private bool _silenceLogged;   // and the log said so
    private bool _reopenWritten;   // the reopen line was written, not only counted
    private long _nextSummaryAfter;

    /// <summary>
    /// Create the schedule of the device at <paramref name="devicePath"/>, counting the lines it writes in
    /// <paramref name="reopens"/> and <paramref name="silences"/>, the device's from the process's gate, or
    /// in logs of its own when they are null.
    /// </summary>
    public ReopenSchedule(string devicePath, IDeviceCallClock clock, ILog log, ReopenLog? reopens = null, ReopenLog? silences = null) {
        _devicePath = devicePath ?? throw new ArgumentNullException(nameof(devicePath));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _backoff = new DoublingBackoff(DoublingBackoff.DeviceFirstGapMilliseconds, DoublingBackoff.DeviceMaximumGapMilliseconds, clock);
        _reopenLog = reopens ?? new ReopenLog();
        _silenceLog = silences ?? new ReopenLog();
    }

    /// <summary>Whether the handle no longer reaches the device and waits for a reopen.</summary>
    public bool IsFaulted => _faulted;

    /// <summary>
    /// Moved on by every fault - when the handle is lost, not when it is reopened - so the controller
    /// above sees it before its next transfer reopens the device inside its own call, and sets the
    /// device up again on the first tick after the reopen.
    /// </summary>
    public int Generation => _generation;

    /// <summary>
    /// The device's condition now. During a trial it stays what it was until the device has answered a
    /// read: an open, or a write it takes, says little about one that has hung.
    /// </summary>
    public DeviceCondition Condition {
        get {
            if (_outageSince is not long since) {
                return DeviceCondition.Ok;
            }

            return DeviceCondition.Failing(_clock.NowMilliseconds - since, _answered ? 0 : _failedTries, _reason);
        }
    }

    /// <summary>A transfer is offered on the faulted handle: whether to reopen the device for it now.</summary>
    public bool ShouldAttempt() {
        long now = _clock.NowMilliseconds;
        if (Paused(now)) {
            _backoff.Reset();
            BeginOutage(now);
        }

        _lastUsedAt = now;
        _faultedTransfers++;
        LogSummary(now);
        if (!_backoff.ShouldAttempt()) {
            return false;
        }

        _tries++;
        return true;
    }

    /// <summary>
    /// The device was reset: the next try comes after the first gap at the latest, not after the gap its
    /// failures had reached. One not tried yet in this outage is still tried at once.
    /// </summary>
    public void RetrySoon() {
        if (_tries > 0) {
            _backoff.Shorten();
        }
    }

    /// <summary>The device was opened again: it is on trial from now.</summary>
    public void Opened() {
        _faulted = false;
        _openedAt = _clock.NowMilliseconds;
        _lastUsedAt = _clock.NowMilliseconds;
        _answered = false;
        _worked = false;
        if (!_reopenLogged) {
            _reopenLogged = true;
            int unlogged = _reopenLog.Record(_clock.NowMilliseconds);
            _reopenWritten = unlogged >= 0;
            if (_reopenWritten) {
                _log.Write(string.Format(
                    CultureInfo.InvariantCulture,
                    "  reopened {0} after {1} faulted transfer(s){2}",
                    _devicePath,
                    _faultedTransfers,
                    Unlogged(unlogged, "reopen(s)")));
            }
        }

        _faultedTransfers = 0;
    }

    /// <summary>The reopen just tried failed.</summary>
    public void OpenFailed(DeviceFaultReason reason, string error) {
        _worked = false;
        Failed(reason, error, _clock.NowMilliseconds);
    }

    /// <summary>
    /// A transfer lost the handle: the fault is latched and the generation moves on. True when that ended a trial: the device was reopened and failed
    /// again before it had proved itself.
    /// </summary>
    public bool Faulted(DeviceFaultReason reason, string error) {
        _faulted = true;
        _generation++;
        long now = _clock.NowMilliseconds;
        bool paused = Paused(now);
        _lastUsedAt = now;
        _openedAt = null;
        _answered = false;
        if (_outageSince != null && !paused) {
            if (_worked) {
                _backoff.Shorten();
            }

            Failed(reason, error, now);
            return true;
        }

        // The first fault of an outage - or of a new one, when the PC slept during the last one's trial.
        _backoff.Reset();
        _firstError = error;
        _lastError = error;
        _reason = reason;
        _lastGood = _lastGoodAt is long good
            ? string.Format(CultureInfo.InvariantCulture, "{0} ms before", now - good)
            : "none";
        BeginOutage(now);
        return false;
    }

    /// <summary>A transfer succeeded; <paramref name="answered"/> when it brought something from the device.</summary>
    public void Succeeded(bool answered) {
        long now = _clock.NowMilliseconds;
        _lastGoodAt = now;
        if (_openedAt is not long opened) {
            return;
        }

        _lastUsedAt = now;
        _answered |= answered;
        _worked = true;
        if (_answered && now - opened >= HealthyAfterMilliseconds) {
            Recovered(now);
        }
    }

    private bool Paused(long now) => now - _lastUsedAt >= PausedAfterMilliseconds;

    private void BeginOutage(long now) {
        _outageSince = now;
        _tries = 0;
        _failedTries = 0;
        _reopenLogged = false;
        _silenceSeen = false;
        _silenceLogged = false;
        _reopenWritten = false;
        _nextSummaryAfter = FirstSummaryMilliseconds;
    }

    private void Failed(DeviceFaultReason reason, string error, long now) {
        _failedTries++;
        _reason = reason;
        _lastError = error;
        if (_silenceSeen || !Condition.IsSilent) {
            return;
        }

        _silenceSeen = true;
        int unlogged = _silenceLog.Record(now);
        if (unlogged < 0) {
            return;
        }

        _silenceLogged = true;
        _log.WriteFault(string.Format(
            CultureInfo.InvariantCulture,
            "  {0} {1} for {2} s, after {3} tries; first error: {4}; latest: {5}; last good transfer: {6}. It is tried again every {7} s{8}",
            _devicePath,
            Condition.Health == DeviceHealth.Missing ? "has not been connected" : "has not answered",
            OutageSeconds(now),
            _tries,
            _firstError,
            _lastError,
            _lastGood,
            (_worked ? DoublingBackoff.DeviceFirstGapMilliseconds : DoublingBackoff.DeviceMaximumGapMilliseconds) / 1000,
            Unlogged(unlogged, "such outage(s)")));
    }

    private void LogSummary(long now) {
        long lasted = now - _outageSince.GetValueOrDefault();
        if (!_silenceLogged || lasted < _nextSummaryAfter) {
            return;
        }

        // After ten minutes, then on each hour of the outage; an hour passed over is not made up for.
        _nextSummaryAfter = ((lasted / SummaryIntervalMilliseconds) + 1) * SummaryIntervalMilliseconds;
        _log.Write(string.Format(
            CultureInfo.InvariantCulture,
            "  {0} still not back after {1} s and {2} tries; latest error: {3}",
            _devicePath,
            OutageSeconds(now),
            _tries,
            string.Equals(_lastError, _firstError, StringComparison.Ordinal) ? "the same" : _lastError));
    }

    private void Recovered(long now) {
        // A device that came back at the first try, as after a wake, has its reopened line already.
        if (_silenceLogged) {
            _log.WriteFault(RecoveredLine(now));
        } else if (_tries > 1 && _reopenWritten && !_silenceSeen) {
            _log.Write(RecoveredLine(now));
        }

        _outageSince = null;
        _openedAt = null;
        _answered = false;
        _backoff.Reset();
    }

    private string RecoveredLine(long now)
        => string.Format(CultureInfo.InvariantCulture, "  {0} works again after {1} s and {2} tries", _devicePath, OutageSeconds(now), _tries);

    private long OutageSeconds(long now) => (now - _outageSince.GetValueOrDefault()) / 1000;

    private static string Unlogged(int count, string what) => count > 0
        ? string.Format(CultureInfo.InvariantCulture, "; {0} {1} since the last one logged", count, what)
        : string.Empty;

    /// <summary>
    /// When one device's last reopens happened, up to <see cref="LoggedPerHour"/> of them, and how many
    /// have gone unlogged since the last line. Shared by the transports a process opens on the device,
    /// one after another, so it is locked.
    /// </summary>
    internal sealed class ReopenLog {
        private readonly object _gate = new object();

        // Oldest at _oldest once all are filled.
        private readonly long[] _recent = new long[LoggedPerHour];
        private int _count;
        private int _oldest;
        private int _unlogged;

        /// <summary>
        /// Record a reopen at <paramref name="nowMilliseconds"/>: -1 when it is not to be logged, or
        /// how many went unlogged since the last one that was.
        /// </summary>
        public int Record(long nowMilliseconds) {
            lock (_gate) {
                bool repeat = false;
                if (_count < LoggedPerHour) {
                    _recent[_count++] = nowMilliseconds;
                } else {
                    repeat = nowMilliseconds - _recent[_oldest] < RepeatWindowMilliseconds;
                    _recent[_oldest] = nowMilliseconds;
                    _oldest = (_oldest + 1) % LoggedPerHour;
                }

                if (repeat) {
                    _unlogged++;
                    return -1;
                }

                int unlogged = _unlogged;
                _unlogged = 0;
                return unlogged;
            }
        }
    }
}
