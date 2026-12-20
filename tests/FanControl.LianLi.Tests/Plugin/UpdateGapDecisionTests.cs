using System;
using FanControl.LianLi.Plugin;
using Xunit;

namespace FanControl.LianLi.Tests.Plugin;

/// <summary>When a gap between two of FanControl's updates is worth a line, and how many an hour.</summary>
public class UpdateGapDecisionTests {
    private static readonly DateTime Start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly UpdateGapDecision _gaps = new UpdateGapDecision();

    [Fact]
    public void OnlyAGapOfMoreThanThreeSeconds_IsALine() {
        Assert.Null(_gaps.Updated(Start));
        Assert.Null(_gaps.Updated(Start.AddSeconds(1)));
        Assert.Null(_gaps.Updated(Start.AddSeconds(4)));
        Assert.Equal("FanControl did not update the plugin for 3001 ms", _gaps.Updated(Start.AddMilliseconds(7001)));
        Assert.Null(_gaps.Updated(Start.AddMilliseconds(7001)));
    }

    [Fact]
    public void AClockThatStepsBack_IsNoGap_AndStartsTheHourAgain() {
        _gaps.Updated(Start);
        Assert.NotNull(_gaps.Updated(Start.AddSeconds(10)));
        Assert.Null(_gaps.Updated(Start.AddHours(-2)));
        Assert.NotNull(_gaps.Updated(Start.AddHours(-2).AddSeconds(10)));
    }

    [Fact]
    public void AfterARefresh_TheNextUpdateHasNoGap() {
        _gaps.Updated(Start);
        _gaps.Restart();
        Assert.Null(_gaps.Updated(Start.AddSeconds(10)));
    }

    [Fact]
    public void AtMostTwentyLinesAnHour_AndTheNextSaysHowManyWereLeftOut() {
        DateTime now = Start;
        _gaps.Updated(now);
        int lines = 0;
        for (int i = 0; i < 25; i++) {
            now = now.AddSeconds(5);
            lines += _gaps.Updated(now) is null ? 0 : 1;
        }

        Assert.Equal(UpdateGapDecision.MostLinesAnHour, lines);
        now = now.AddHours(1);
        Assert.Equal("FanControl did not update the plugin for 3600000 ms (5 earlier gap(s) not logged)", _gaps.Updated(now));
        now = now.AddSeconds(4);
        Assert.Equal("FanControl did not update the plugin for 4000 ms", _gaps.Updated(now));
    }
}
