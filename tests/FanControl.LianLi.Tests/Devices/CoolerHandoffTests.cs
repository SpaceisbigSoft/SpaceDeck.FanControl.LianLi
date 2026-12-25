using System;
using FanControl.LianLi.Devices;
#if ENABLE_LIGHTING
using FanControl.LianLi.Protocol;
#endif
using FanControl.LianLi.Tests.Fakes;
using Xunit;

namespace FanControl.LianLi.Tests.Devices;

/// <summary>The screen frame slot: replaced not queued, taken once, dropped after five seconds unsent, the drops counted, and the wake.</summary>
public class CoolerHandoffTests {
    private readonly FakeClock _clock = new FakeClock();

    [Fact]
    public void AnOfferedFrame_IsTakenOnce() {
        var handoff = new CoolerHandoff(_clock);
        byte[] frame = { 0xFF, 0xD8, 0xFF, 0xD9 };

        handoff.OfferFrame(frame);

        Assert.Same(frame, handoff.TakeFrame());
        Assert.Null(handoff.TakeFrame());
    }

    [Fact]
    public void ANewerFrame_ReplacesTheOneWaiting() {
        var handoff = new CoolerHandoff(_clock);
        byte[] newer = { 2 };

        handoff.OfferFrame(new byte[] { 1 });
        handoff.OfferFrame(newer);

        Assert.Same(newer, handoff.TakeFrame());
        Assert.Null(handoff.TakeFrame());
    }

    [Fact]
    public void AFrameThatWaitedFiveSeconds_IsStillSent_AndOneThatWaitedLonger_IsDropped() {
        var handoff = new CoolerHandoff(_clock);
        handoff.OfferFrame(new byte[] { 1 });
        _clock.Advance(CoolerHandoff.FrameLifetime);
        Assert.NotNull(handoff.TakeFrame());

        handoff.OfferFrame(new byte[] { 2 });
        _clock.Advance(CoolerHandoff.FrameLifetime + TimeSpan.FromMilliseconds(1));
        Assert.Null(handoff.TakeFrame());

        // A clock that stepped back since the offer counts the frame as fresh.
        handoff.OfferFrame(new byte[] { 3 });
        _clock.Advance(TimeSpan.FromSeconds(-10));
        Assert.NotNull(handoff.TakeFrame());
    }

    [Fact]
    public void WhileFramesAreNotTaken_OneWaitingAndEveryOneOffered_AreDropped_AndNobodyIsWoken() {
        var handoff = new CoolerHandoff(_clock);
        handoff.OfferFrame(new byte[] { 1 });
        int wakes = 0;
        handoff.WakeWith(() => wakes++);

        handoff.TakeFrames(false);
        handoff.TakeFrames(false);
        handoff.OfferFrame(new byte[] { 2 });

        Assert.Null(handoff.TakeFrame());
        Assert.Equal(0, wakes);
        Assert.Equal(2, handoff.TakeDroppedFrames());

        handoff.TakeFrames(true);
        handoff.OfferFrame(new byte[] { 3 });
        handoff.TakeFrames(true);
        Assert.Equal(1, wakes);
        Assert.NotNull(handoff.TakeFrame());
    }

    [Fact]
    public void EveryFrameDroppedUnsent_IsCounted_ReplacedOrExpired_AndTheCountStartsAgainOnceTaken() {
        var handoff = new CoolerHandoff(_clock);
        Assert.Equal(0, handoff.TakeDroppedFrames());

        handoff.OfferFrame(new byte[] { 1 });
        handoff.OfferFrame(new byte[] { 2 });
        handoff.OfferFrame(new byte[] { 3 });
        Assert.NotNull(handoff.TakeFrame());
        Assert.Null(handoff.TakeFrame());

        handoff.OfferFrame(new byte[] { 4 });
        _clock.Advance(CoolerHandoff.FrameLifetime + TimeSpan.FromMilliseconds(1));
        Assert.Null(handoff.TakeFrame());

        Assert.Equal(3, handoff.TakeDroppedFrames());
        Assert.Equal(0, handoff.TakeDroppedFrames());
    }

    [Fact]
    public void Offering_WakesTheLoop_OnceAWakeIsGiven_AndNoLongerOnceItIsTakenAway() {
        var handoff = new CoolerHandoff(_clock);
        int wakes = 0;

        handoff.OfferFrame(new byte[] { 1 });
        handoff.WakeWith(() => wakes++);
        handoff.OfferFrame(new byte[] { 2 });
        handoff.WakeWith(null);
        handoff.OfferFrame(new byte[] { 3 });

        Assert.Equal(1, wakes);
    }

    [Fact]
    public void NullArguments_AreRejected() {
        Assert.Throws<ArgumentNullException>(() => new CoolerHandoff(null!));
        Assert.Throws<ArgumentNullException>(() => new CoolerHandoff(_clock).OfferFrame(null!));
    }
#if ENABLE_LIGHTING

    private static readonly Galahad2RingLook Red = Galahad2RingLook.DirectOf(new RgbColor(255, 0, 0));
    private static readonly Galahad2RingLook Blue = Galahad2RingLook.DirectOf(new RgbColor(0, 0, 255));

    [Fact]
    public void AnOfferedLook_WaitsUntilTaken_AndStaysTheLastLook() {
        var handoff = new CoolerHandoff(_clock);
        int wakes = 0;
        handoff.WakeWith(() => wakes++);
        Assert.Null(handoff.LastLook);
        Assert.False(handoff.OfferLastLook());

        handoff.OfferLook(Red);

        Assert.Same(Red, handoff.PeekLook());
        Assert.Same(Red, handoff.PeekLook());
        handoff.Taken(Red);
        Assert.Null(handoff.PeekLook());
        Assert.Same(Red, handoff.LastLook);
        Assert.Equal(1, wakes);
    }

    [Fact]
    public void ALookTaken_AfterANewerOneReplacedIt_LeavesTheNewerOneWaiting() {
        var handoff = new CoolerHandoff(_clock);
        handoff.OfferLook(Red);

        handoff.OfferLook(Blue);
        handoff.Taken(Red);

        Assert.Same(Blue, handoff.PeekLook());
        Assert.Same(Blue, handoff.LastLook);
    }

    // Whichever comes first, a hand-back made as the last look is offered again stands.
    [Fact]
    public void AHandBackWhileTheLastLookIsOfferedAgain_IsNotUndone() {
        var handoff = new CoolerHandoff(new FakeClock());
        for (int round = 0; round < 2000; round++) {
            handoff.OfferLook(Galahad2RingLook.DirectOf(new RgbColor(1, 2, 3)));
            System.Threading.Tasks.Parallel.Invoke(() => _ = handoff.OfferLastLook(), handoff.HandBackToLConnect);

            Assert.Null(handoff.PeekLook());
            Assert.Null(handoff.LastLook);
            Assert.True(handoff.TakeHandBack());
        }
    }

    [Fact]
    public void ARestoredLook_IsTheLastLookOnlyWhenNoneWasOffered_AndIsSentOnlyWhenOfferedAgain() {
        var handoff = new CoolerHandoff(_clock);

        handoff.RestoreLook(Red);
        Assert.Null(handoff.PeekLook());
        Assert.Same(Red, handoff.LastLook);
        handoff.RestoreLook(Blue);
        Assert.Same(Red, handoff.LastLook);

        Assert.True(handoff.OfferLastLook());
        Assert.Same(Red, handoff.PeekLook());
    }

    [Fact]
    public void HandingBackToLConnect_ForgetsTheLooks_WakesTheLoop_AndIsTakenOnce() {
        var handoff = new CoolerHandoff(_clock);
        int wakes = 0;
        handoff.WakeWith(() => wakes++);
        Assert.False(handoff.TakeHandBack());
        handoff.OfferLook(Red);

        handoff.HandBackToLConnect();

        Assert.Null(handoff.PeekLook());
        Assert.Null(handoff.LastLook);
        Assert.False(handoff.OfferLastLook());
        Assert.Equal(2, wakes);
        Assert.True(handoff.TakeHandBack());
        Assert.False(handoff.TakeHandBack());
    }

    [Fact]
    public void ARestoredLook_IsNotKept_AfterAHandBack_UntilANewLookIsOffered() {
        var handoff = new CoolerHandoff(_clock);
        handoff.HandBackToLConnect();

        handoff.RestoreLook(Red);
        Assert.Null(handoff.LastLook);

        handoff.OfferLook(Blue);
        Assert.False(handoff.TakeHandBack()); // a look offered since replaces the hand-back still waiting
        Assert.Same(Blue, handoff.LastLook);
    }

    [Fact]
    public void NullLooks_AreRejected() {
        var handoff = new CoolerHandoff(_clock);
        Assert.Throws<ArgumentNullException>(() => handoff.OfferLook(null!));
        Assert.Throws<ArgumentNullException>(() => handoff.RestoreLook(null!));
    }
#endif
}
