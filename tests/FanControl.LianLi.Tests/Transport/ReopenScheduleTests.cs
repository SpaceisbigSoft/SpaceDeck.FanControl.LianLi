using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using FanControl.LianLi.Tests.Fakes;
using FanControl.LianLi.Transport;
using Xunit;

namespace FanControl.LianLi.Tests.Transport;

/// <summary>
/// The reopen schedule on a hand-set clock: when it tries, that an open alone never starts it afresh,
/// what condition it gives meanwhile, and how few lines an outage costs.
/// </summary>
public class ReopenScheduleTests {
    private readonly FakeDeviceCallClock _clock = new FakeDeviceCallClock();
    private readonly FakeLogger _log = new FakeLogger();
    private readonly ReopenSchedule _schedule;

    public ReopenScheduleTests() {
        _schedule = new ReopenSchedule("dev", _clock, _log);
    }

    // Offers a try every tenth of a second until the clock reads until, failing each with tried, and
    // returns when the tries were made.
    private List<long> Offer(long until, Action tried) {
        var times = new List<long>();
        for (; _clock.NowMilliseconds < until; _clock.NowMilliseconds += 100) {
            if (_schedule.ShouldAttempt()) {
                times.Add(_clock.NowMilliseconds);
                tried();
            }
        }

        return times;
    }

    private void OpensThenFails() {
        _schedule.Opened();
        Assert.True(_schedule.Faulted(DeviceFaultReason.ReadTimeout, "no answer"));
    }

    [Fact]
    public void Constructor_RejectsMissingDependencies() {
        Assert.Throws<ArgumentNullException>(() => new ReopenSchedule(null!, _clock, _log));
        Assert.Throws<ArgumentNullException>(() => new ReopenSchedule("dev", null!, _log));
        Assert.Throws<ArgumentNullException>(() => new ReopenSchedule("dev", _clock, null!));
    }

    [Fact]
    public void ADeviceThatOpensAndFailsAgain_IsTriedLessAndLessOften_NotOnEveryTransfer() {
        Assert.Equal(DeviceHealth.Ok, _schedule.Condition.Health);
        Assert.False(_schedule.Faulted(DeviceFaultReason.ReadTimeout, "no answer"));

        List<long> tries = Offer(600000, OpensThenFails);

        Assert.Equal(new long[] { 0, 5000, 15000, 35000, 65000, 95000 }, tries.Take(6));
        Assert.InRange(tries.Count, 20, 25);
    }

    [Fact]
    public void ADeviceThatWasReset_IsTriedAfterTheFirstGap_OrAtOnceWhenNotTriedYet() {
        _schedule.RetrySoon();
        Assert.False(_schedule.Faulted(DeviceFaultReason.ReadTimeout, "no answer"));
        _schedule.RetrySoon();
        Assert.Equal(new long[] { 0, 5000, 15000, 35000 }, Offer(36000, OpensThenFails));

        _schedule.RetrySoon();

        Assert.Equal(new long[] { 41000, 46000, 56000 }, Offer(60000, OpensThenFails));
    }

    // Its fans and pump hold their last speed between two tries, so one that takes a new speed at each
    // is not left waiting for half a minute.
    [Fact]
    public void ADeviceThatTakesWritesButFailsAfterThem_IsTriedEveryFiveSeconds_UntilItTakesNoneEither() {
        _schedule.Faulted(DeviceFaultReason.ReadTimeout, "no answer");

        List<long> tries = Offer(31000, () => {
            _schedule.Opened();
            _schedule.Succeeded(answered: false);
            Assert.True(_schedule.Faulted(DeviceFaultReason.ReadTimeout, "no answer"));
        });

        Assert.Equal(new long[] { 0, 5000, 10000, 15000, 20000, 25000, 30000 }, tries);
        Assert.Equal(DeviceHealth.NotAnswering, _schedule.Condition.Health);
        Assert.EndsWith("It is tried again every 5 s", Assert.Single(_log.Faults), StringComparison.Ordinal);
        Assert.Equal(new long[] { 35000, 40000, 50000, 70000, 100000 }, Offer(101000, OpensThenFails));
    }

    [Fact]
    public void ADeviceThatDropsOutAfterWorkingForAWhile_IsTriedAfterTheFirstGap() {
        _schedule.Faulted(DeviceFaultReason.ReadTimeout, "no answer");
        Offer(16000, OpensThenFails);
        _clock.NowMilliseconds = 35000;
        Assert.True(_schedule.ShouldAttempt());
        _schedule.Opened();
        _clock.NowMilliseconds = 43000;
        _schedule.Succeeded(answered: true);
        Assert.True(_schedule.Faulted(DeviceFaultReason.ReadTimeout, "no answer"));

        Assert.Equal(new long[] { 48000 }, Offer(48100, OpensThenFails)); // not after the gap of thirty seconds
    }

    // A sleep during a trial: the fault after the wake is the first of a new outage, not one more failure
    // of the old one.
    [Fact]
    public void ATrialThatASleepInterrupts_StartsANewOutageAtTheWake() {
        _schedule.Faulted(DeviceFaultReason.WriteTimeout, "hung");
        Offer(6000, OpensThenFails);
        _clock.NowMilliseconds = 15000;
        Assert.True(_schedule.ShouldAttempt());
        _schedule.Opened();

        _clock.NowMilliseconds = 8 * 3600 * 1000;
        Assert.False(_schedule.Faulted(DeviceFaultReason.TransferFailed, "gone"));

        Assert.Equal(DeviceHealth.Recovering, _schedule.Condition.Health);
        Assert.Equal(0, _schedule.Condition.Seconds);
        Assert.Empty(_log.Faults);
        Assert.True(_schedule.ShouldAttempt());
    }

    [Fact]
    public void TheGapGrowsAcrossOpensThatFailAndTransfersThatFail() {
        _schedule.Faulted(DeviceFaultReason.WriteTimeout, "hung");
        int tries = 0;

        List<long> times = Offer(66000, () => {
            if (tries++ % 2 == 0) {
                _schedule.OpenFailed(DeviceFaultReason.OpenFailed, "refused");
            } else {
                OpensThenFails();
            }
        });

        Assert.Equal(new long[] { 0, 5000, 15000, 35000, 65000 }, times);
    }

    [Fact]
    public void OnlyASuccessTenSecondsAfterTheOpen_StartsTheScheduleAfresh() {
        _schedule.Faulted(DeviceFaultReason.WriteTimeout, "hung");
        Assert.True(_schedule.ShouldAttempt());
        _schedule.Opened();
        _clock.NowMilliseconds = 1000;
        _schedule.Succeeded(answered: true);
        _clock.NowMilliseconds = 3000;
        Assert.True(_schedule.Faulted(DeviceFaultReason.WriteTimeout, "hung"));
        Assert.False(_schedule.ShouldAttempt()); // the gap of the first try still runs

        _clock.NowMilliseconds = 5000;
        Assert.True(_schedule.ShouldAttempt());
        _schedule.Opened();
        _clock.NowMilliseconds = 14999;
        _schedule.Succeeded(answered: true);
        Assert.Equal(DeviceHealth.Recovering, _schedule.Condition.Health);
        _clock.NowMilliseconds = 15000;
        _schedule.Succeeded(answered: true);
        Assert.Same(DeviceCondition.Ok, _schedule.Condition);
        Assert.Equal(
            new[] { "  reopened dev after 1 faulted transfer(s)", "  dev works again after 15 s and 2 tries" }, _log.Messages);
        Assert.Empty(_log.Faults);

        Assert.False(_schedule.Faulted(DeviceFaultReason.WriteTimeout, "hung"));
        Assert.True(_schedule.ShouldAttempt());
    }

    [Fact]
    public void AFaultAfterHoursOfHealth_IsTriedAtOnce_AndARecoveryAtTheFirstTryCostsOneLine() {
        _clock.NowMilliseconds = 3 * 3600 * 1000;
        _schedule.Succeeded(answered: true);
        Assert.False(_schedule.Faulted(DeviceFaultReason.TransferFailed, "gone"));

        Assert.True(_schedule.ShouldAttempt());
        _schedule.Opened();
        _clock.NowMilliseconds += ReopenSchedule.HealthyAfterMilliseconds;
        _schedule.Succeeded(answered: true);

        Assert.Equal("  reopened dev after 1 faulted transfer(s)", Assert.Single(_log.Messages));
    }

    [Fact]
    public void AnHourOfHang_CostsAFewLines_AndADayOneAnHour() {
        _schedule.Succeeded(answered: true);
        _clock.NowMilliseconds = 700;
        _schedule.Faulted(DeviceFaultReason.WriteTimeout, "hung");
        Offer(3600000, OpensThenFails);

        Assert.Equal(
            new[] {
                "  reopened dev after 1 faulted transfer(s)",
                "  dev has not answered for 15 s, after 3 tries; first error: hung; latest: no answer; last good transfer: 700 ms before. It is tried again every 30 s",
                "  dev still not back after 600 s and 22 tries; latest error: no answer",
            },
            _log.Messages);
        Assert.Equal(_log.Messages[1], Assert.Single(_log.Faults));

        Offer(24 * 3600 * 1000, OpensThenFails);
        Assert.Equal(3 + 23, _log.Messages.Count);
    }

    [Fact]
    public void TheSummary_SaysWhenTheErrorIsStillTheSame() {
        _schedule.Faulted(DeviceFaultReason.NotFound, "gone");
        Offer(601000, () => _schedule.OpenFailed(DeviceFaultReason.NotFound, "gone"));

        Assert.Equal(
            "  dev has not been connected for 15 s, after 3 tries; first error: gone; latest: gone; last good transfer: none. It is tried again every 30 s",
            _log.Messages[0]);
        Assert.EndsWith("latest error: the same", _log.Messages[1], StringComparison.Ordinal);
    }

    [Fact]
    public void Condition_IsRecoveringThenNotAnswering_UntilTheDeviceAnswersARead() {
        _schedule.Faulted(DeviceFaultReason.WriteTimeout, "hung");
        Offer(15000, OpensThenFails);
        Assert.Equal(DeviceHealth.Recovering, _schedule.Condition.Health);
        Offer(16000, OpensThenFails);
        Assert.Equal(DeviceHealth.NotAnswering, _schedule.Condition.Health);
        Assert.Equal(16, _schedule.Condition.Seconds);
        Assert.Equal(DeviceFaultReason.ReadTimeout, _schedule.Condition.Reason);

        // It opens and takes a write: no more than a hung device does.
        _clock.NowMilliseconds = 35000;
        Assert.True(_schedule.ShouldAttempt());
        _schedule.Opened();
        _schedule.Succeeded(answered: false);
        Assert.Equal(DeviceHealth.NotAnswering, _schedule.Condition.Health);
        _schedule.Succeeded(answered: true);
        Assert.Equal(DeviceHealth.Recovering, _schedule.Condition.Health);

        // Failing again before it has proved itself, it is not given another fifteen seconds.
        _schedule.Faulted(DeviceFaultReason.WriteTimeout, "hung");
        Assert.Equal(DeviceHealth.NotAnswering, _schedule.Condition.Health);

        _clock.NowMilliseconds = 65000;
        Assert.True(_schedule.ShouldAttempt());
        _schedule.Opened();
        _clock.NowMilliseconds = 75000;
        _schedule.Succeeded(answered: true);
        Assert.Equal(DeviceHealth.Ok, _schedule.Condition.Health);
        Assert.Equal(2, _log.Faults.Count);
        Assert.Equal("  dev works again after 75 s and 5 tries", _log.Faults[1]);
    }

    [Fact]
    public void Condition_OfADeviceWindowsDoesNotHave_IsMissing() {
        _schedule.Faulted(DeviceFaultReason.TransferFailed, "gone");
        Offer(16000, () => _schedule.OpenFailed(DeviceFaultReason.NotFound, "no device"));

        Assert.Equal(DeviceHealth.Missing, _schedule.Condition.Health);
        Assert.Equal(DeviceFaultReason.NotFound, _schedule.Condition.Reason);
    }

    // The monotonic clock runs on while the PC sleeps, and nothing is offered meanwhile.
    [Fact]
    public void AnOutageThatASleepInterrupts_IsMeasuredFromTheWake_WhichTriesAtOnce() {
        _schedule.Faulted(DeviceFaultReason.WriteTimeout, "hung");
        Offer(6000, OpensThenFails);

        _clock.NowMilliseconds = 8 * 3600 * 1000;
        Assert.True(_schedule.ShouldAttempt());
        OpensThenFails();

        Assert.Equal(DeviceHealth.Recovering, _schedule.Condition.Health);
        Assert.Equal(0, _schedule.Condition.Seconds);
        Assert.Empty(_log.Faults);
    }

    // The generation is moved on by the worker thread and read by others too: a stand-in's rebuild
    // thread raising its adoption asks a FLEX receiver which sensors it drives, which reads it. Like
    // the fault flag, it is volatile, so such a reader sees the worker's latest write. A field's
    // volatility cannot be raced into a failing test, so its declaration is what is checked.
    [Fact]
    public void Declaration_TheGenerationAndTheFaultFlagAreDeclaredVolatile() {
        foreach (string name in new[] { "_generation", "_faulted" }) {
            FieldInfo? field = typeof(ReopenSchedule).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(field);
            Assert.Contains(typeof(IsVolatile), field.GetRequiredCustomModifiers());
        }
    }

    [Fact]
    public void AFault_LatchesAndMovesTheGeneration_AndAReopenUnlatches() {
        var schedule = new ReopenSchedule("dev", _clock, _log);
        Assert.False(schedule.IsFaulted);

        schedule.Faulted(DeviceFaultReason.WriteTimeout, "lost");
        Assert.True(schedule.IsFaulted);
        Assert.Equal(1, schedule.Generation);

        Assert.True(schedule.ShouldAttempt());
        schedule.Opened();
        Assert.False(schedule.IsFaulted);
        Assert.Equal(1, schedule.Generation);
    }

    // The process keeps each device's logs (DeviceCallGate), so the transport a refresh opens again on
    // the device carries on the count: a fourth outage in the hour writes nothing, and the next one
    // logged says how many did not.
    [Fact]
    public void AFourthOutageInAnHour_IsNotLogged_ThoughARefreshMadeANewSchedule_AndALaterOneSaysHowMany() {
        var gate = new DeviceCallGate(new FakeDeviceCallRunner(), _clock, _log);
        void Outage() {
            var schedule = new ReopenSchedule("dev", _clock, _log, gate.ReopenLogOf("dev"), gate.SilenceLogOf("dev"));
            schedule.Faulted(DeviceFaultReason.WriteTimeout, "lost");
            for (int second = 0; second < 40; second++) {
                _clock.NowMilliseconds += 1000;
                if (schedule.ShouldAttempt()) {
                    schedule.OpenFailed(DeviceFaultReason.OpenFailed, "refused");
                }
            }

            _clock.NowMilliseconds += 30000;
            Assert.True(schedule.ShouldAttempt());
            schedule.Opened();
            _clock.NowMilliseconds += ReopenSchedule.HealthyAfterMilliseconds;
            schedule.Succeeded(answered: true);
            Assert.Same(DeviceCondition.Ok, schedule.Condition);
        }

        for (int refresh = 0; refresh < 5; refresh++) {
            Outage();
        }

        Assert.Equal(ReopenSchedule.LoggedPerHour * 2, _log.Faults.Count); // not answering, and back
        Assert.Equal(ReopenSchedule.LoggedPerHour * 3, _log.Messages.Count);

        _clock.NowMilliseconds += ReopenSchedule.RepeatWindowMilliseconds;
        Outage();
        Assert.EndsWith("; 2 such outage(s) since the last one logged", _log.Faults[6]);
        Assert.Contains(_log.Messages, m => m.EndsWith("; 2 reopen(s) since the last one logged", StringComparison.Ordinal));
    }

    // Taking writes says little about a device that has hung: it has recovered once it has answered too.
    [Fact]
    public void WritesAlone_DoNotEndAnOutage() {
        _schedule.Faulted(DeviceFaultReason.ReadTimeout, "no answer");
        Assert.True(_schedule.ShouldAttempt());
        _schedule.Opened();
        _clock.NowMilliseconds += ReopenSchedule.HealthyAfterMilliseconds * 3;
        _schedule.Succeeded(answered: false);
        Assert.NotEqual(DeviceHealth.Ok, _schedule.Condition.Health);

        _schedule.Succeeded(answered: true);
        Assert.Same(DeviceCondition.Ok, _schedule.Condition);
    }

    // The fourth quick outage in an hour that took more than one try: neither its reopen nor its end is written.
    [Fact]
    public void AShortOutageThatIsNotLogged_SaysNothingWhenItEndsEither() {
        for (int outage = 0; outage < 4; outage++) {
            _schedule.Faulted(DeviceFaultReason.WriteTimeout, "lost");
            Assert.True(_schedule.ShouldAttempt());
            _schedule.OpenFailed(DeviceFaultReason.OpenFailed, "refused");
            _clock.NowMilliseconds += DoublingBackoff.DeviceFirstGapMilliseconds;
            Assert.True(_schedule.ShouldAttempt());
            _schedule.Opened();
            _clock.NowMilliseconds += ReopenSchedule.HealthyAfterMilliseconds;
            _schedule.Succeeded(answered: true);
        }

        Assert.Equal(3, _log.Messages.Count(m => m.StartsWith("  reopened ", StringComparison.Ordinal)));
        Assert.Equal(3, _log.Messages.Count(m => m.Contains("works again", StringComparison.Ordinal)));
    }
}
