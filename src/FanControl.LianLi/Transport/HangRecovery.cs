using System;
using System.Globalization;

namespace FanControl.LianLi.Transport;

/// <summary>
/// When the one gentle recovery of a Galahad II Vision LCD whose USB side may have hung is tried, and
/// which step of it: an experiment, whose point is as much the evidence in the log as the cure. A hang
/// begins with one write that fails with <c>ERROR_GEN_FAILURE</c>; from then on every write runs out its
/// time, through a reopen too. So after such a write nothing is sent for <see cref="QuietMilliseconds"/>
/// with every handle closed, and the first try after that asks for the status as always
/// (<see cref="Step.AfterQuiet"/>). When that brings no answer, the next try asks over the control
/// endpoint first (<see cref="Step.ControlEndpoint"/>). The tries themselves stay the
/// <see cref="ReopenSchedule"/>'s; once the steps are used up, or have become too old to say anything
/// about the failure, nothing is different from any other device. Worker-thread only.
/// </summary>
internal sealed class HangRecovery {
    /// <summary>What the next try at the device does besides opening it.</summary>
    public enum Step {
        /// <summary>Nothing.</summary>
        None,

        /// <summary>The quiet is over: ask for the status the ordinary way, with <c>WriteFile</c>.</summary>
        AfterQuiet,

        /// <summary>Ask with <c>HidD_SetOutputReport</c>, then once more with <c>WriteFile</c>.</summary>
        ControlEndpoint,
    }

    /// <summary><c>ERROR_GEN_FAILURE</c>, what the first write of every hang seen so far failed with.</summary>
    public const int ErrorGenFailure = 31;

    /// <summary>How long nothing at all is sent after the failure. Chosen, not measured.</summary>
    public const int QuietMilliseconds = 3000;

    /// <summary>
    /// A step not reached this long after the failure is not tried: the PC slept, or the device has worked
    /// or been restarted meanwhile.
    /// </summary>
    public const int ExpiresAfterMilliseconds = 30000;

    private readonly IDeviceCallClock _clock;

    // Shared by the transports the process opens on the device, so a cooler that keeps failing gets no
    // more than a few recoveries an hour, and then none until it has been quiet.
    private readonly ReopenSchedule.ReopenLog _recent;

    private Step _next;
    private long _failedAt;

    public HangRecovery(IDeviceCallClock clock, ReopenSchedule.ReopenLog recent) {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _recent = recent ?? throw new ArgumentNullException(nameof(recent));
    }

    /// <summary>A write has begun an outage with <see cref="ErrorGenFailure"/>: whether a recovery starts.</summary>
    public bool Begin() {
        _failedAt = _clock.NowMilliseconds;
        _next = _recent.Record(_failedAt) < 0 ? Step.None : Step.AfterQuiet;
        return _next != Step.None;
    }

    /// <summary>Whether nothing may be sent yet. A clock that stepped back ends the quiet.</summary>
    public bool IsQuiet {
        get {
            long since = SinceFailure;
            return _next == Step.AfterQuiet && since >= 0 && since < QuietMilliseconds;
        }
    }

    /// <summary>How long ago the write failed.</summary>
    public long SinceFailure => _clock.NowMilliseconds - _failedAt;

    /// <summary>The step the try about to be made is for. Each comes once, whatever becomes of the try.</summary>
    public Step Take() {
        Step step = _next;
        _next = step == Step.AfterQuiet ? Step.ControlEndpoint : Step.None;
        if (SinceFailure > ExpiresAfterMilliseconds) {
            _next = Step.None;
            return Step.None;
        }

        return step;
    }

    /// <summary>The device answered, or an outage began that is none of ours: no further step.</summary>
    public void End() => _next = Step.None;

    /// <summary>The start of a log line about <paramref name="step"/>.</summary>
    public string Describe(Step step)
        => string.Format(
            CultureInfo.InvariantCulture,
            step == Step.AfterQuiet
                ? "recovery step 1 of 2 (all handles closed and nothing sent; {0} ms after the failure)"
                : "recovery step 2 of 2 (control endpoint; {0} ms after the failure)",
            SinceFailure);
}
