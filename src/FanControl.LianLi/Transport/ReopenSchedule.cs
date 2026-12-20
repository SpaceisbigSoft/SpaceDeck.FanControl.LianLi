using System;
using System.Globalization;
using FanControl.LianLi.Logging;

namespace FanControl.LianLi.Transport;

/// <summary>
/// When a transport whose handle has faulted tries the device again, what its health is meanwhile, and
/// what the log says about it. The tries follow a <see cref="DoublingBackoff"/>, and an open that
/// succeeds does not end them: a device whose USB side hangs still opens, and then never completes a
/// transfer. So a reopened device is on trial, and only a transfer that succeeds
/// <see cref="HealthyAfterMilliseconds"/> or more after the open, with no fault in between, ends the
/// outage and starts the schedule afresh. A device that did some of its work before it failed is tried
/// again after the first gap every time: one that takes its speeds but does not answer, or drops out
/// every few seconds, goes on being driven, and only one that does nothing waits longer and longer. An outage costs the log a few lines however long it lasts: the
/// first reopen, one line when the device is taken as not answering, a summary after ten minutes, after
/// an hour and then hourly, and one when it answers again. Shared by <see cref="HidTransport"/> and
/// <see cref="WinUsbTransport"/>. Worker-thread only, like the handles.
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

    private const int FirstSummaryMilliseconds = 10 * 60 * 1000;
    private const int SummaryIntervalMilliseconds = 60 * 60 * 1000;

    private readonly string _devicePath;
    private readonly IDeviceCallClock _clock;
    private readonly ILog _log;
    private readonly DoublingBackoff _backoff;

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
    private bool _silenceLogged;
    private long _nextSummaryAfter;

    /// <summary>Create the schedule of the device at <paramref name="devicePath"/>.</summary>
    public ReopenSchedule(string devicePath, IDeviceCallClock clock, ILog log) {
        _devicePath = devicePath ?? throw new ArgumentNullException(nameof(devicePath));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _backoff = new DoublingBackoff(DoublingBackoff.DeviceFirstGapMilliseconds, DoublingBackoff.DeviceMaximumGapMilliseconds, clock);
    }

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
        _openedAt = _clock.NowMilliseconds;
        _lastUsedAt = _clock.NowMilliseconds;
        _answered = false;
        _worked = false;
        if (!_reopenLogged) {
            _reopenLogged = true;
            _log.Write(string.Format(
                CultureInfo.InvariantCulture, "  reopened {0} after {1} faulted transfer(s)", _devicePath, _faultedTransfers));
        }

        _faultedTransfers = 0;
    }

    /// <summary>The reopen just tried failed.</summary>
    public void OpenFailed(DeviceFaultReason reason, string error) {
        _worked = false;
        Failed(reason, error, _clock.NowMilliseconds);
    }

    /// <summary>
    /// A transfer lost the handle. True when that ended a trial: the device was reopened and failed
    /// again before it had proved itself.
    /// </summary>
    public bool Faulted(DeviceFaultReason reason, string error) {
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
        if (now - opened >= HealthyAfterMilliseconds) {
            Recovered(now);
        }
    }

    private bool Paused(long now) => now - _lastUsedAt >= PausedAfterMilliseconds;

    private void BeginOutage(long now) {
        _outageSince = now;
        _tries = 0;
        _failedTries = 0;
        _reopenLogged = false;
        _silenceLogged = false;
        _nextSummaryAfter = FirstSummaryMilliseconds;
    }

    private void Failed(DeviceFaultReason reason, string error, long now) {
        _failedTries++;
        _reason = reason;
        _lastError = error;
        if (_silenceLogged || !Condition.IsSilent) {
            return;
        }

        _silenceLogged = true;
        _log.WriteFault(string.Format(
            CultureInfo.InvariantCulture,
            "  {0} {1} for {2} s, after {3} tries; first error: {4}; latest: {5}; last good transfer: {6}. It is tried again every {7} s",
            _devicePath,
            Condition.Health == DeviceHealth.Missing ? "has not been connected" : "has not answered",
            OutageSeconds(now),
            _tries,
            _firstError,
            _lastError,
            _lastGood,
            (_worked ? DoublingBackoff.DeviceFirstGapMilliseconds : DoublingBackoff.DeviceMaximumGapMilliseconds) / 1000));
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
        } else if (_tries > 1) {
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
}
