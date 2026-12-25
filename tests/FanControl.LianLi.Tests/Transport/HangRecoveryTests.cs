using System;
using FanControl.LianLi.Tests.Fakes;
using FanControl.LianLi.Transport;
using Xunit;

namespace FanControl.LianLi.Tests.Transport;

/// <summary>When the recovery of a cooler that may have hung is tried, and that it ends.</summary>
public class HangRecoveryTests {
    private readonly FakeDeviceCallClock _clock = new FakeDeviceCallClock();
    private readonly ReopenSchedule.ReopenLog _recent = new ReopenSchedule.ReopenLog();
    private readonly HangRecovery _recovery;

    public HangRecoveryTests() {
        _recovery = new HangRecovery(_clock, _recent);
    }

    [Fact]
    public void EachStepComesOnce_AfterTheQuiet() {
        Assert.False(_recovery.IsQuiet);
        Assert.Equal(HangRecovery.Step.None, _recovery.Take());

        Assert.True(_recovery.Begin());
        _clock.NowMilliseconds += HangRecovery.QuietMilliseconds - 1;
        Assert.True(_recovery.IsQuiet);
        _clock.NowMilliseconds++;
        Assert.False(_recovery.IsQuiet);
        Assert.Equal(HangRecovery.Step.AfterQuiet, _recovery.Take());
        Assert.Equal(HangRecovery.Step.ControlEndpoint, _recovery.Take());
        Assert.Equal(HangRecovery.Step.None, _recovery.Take());
    }

    [Fact]
    public void AStepThatComesTooLate_IsNotTried() {
        Assert.True(_recovery.Begin());
        _ = _recovery.Take();
        _clock.NowMilliseconds += HangRecovery.ExpiresAfterMilliseconds + 1;
        Assert.Equal(HangRecovery.Step.None, _recovery.Take());
    }

    [Fact]
    public void AnAnswer_EndsIt() {
        Assert.True(_recovery.Begin());
        _ = _recovery.Take();
        _recovery.End();
        Assert.Equal(HangRecovery.Step.None, _recovery.Take());
    }

    [Fact]
    public void AClockThatStepsBack_EndsTheQuiet() {
        _clock.NowMilliseconds = 100000;
        Assert.True(_recovery.Begin());
        _clock.NowMilliseconds = 50000;
        Assert.False(_recovery.IsQuiet);
    }

    // Counted per device across the transports a refresh makes.
    [Fact]
    public void ACoolerThatKeepsFailing_GetsNoMoreThanAFewAnHour() {
        for (int i = 0; i < ReopenSchedule.LoggedPerHour; i++) {
            Assert.True(new HangRecovery(_clock, _recent).Begin());
        }

        Assert.False(_recovery.Begin());
        Assert.False(_recovery.IsQuiet);
        _clock.NowMilliseconds += ReopenSchedule.RepeatWindowMilliseconds;
        Assert.True(_recovery.Begin());
    }

    [Fact]
    public void ItsArgumentsAreRequired() {
        Assert.Throws<ArgumentNullException>(() => new HangRecovery(null!, _recent));
        Assert.Throws<ArgumentNullException>(() => new HangRecovery(_clock, null!));
    }
}
