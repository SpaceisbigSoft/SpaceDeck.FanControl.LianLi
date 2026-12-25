using System;
using System.Collections.Generic;
using System.Linq;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Logging;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Tests.Fakes;
using FanControl.LianLi.Transport;
using FanControl.LianLi.Worker;
using Xunit;

namespace FanControl.LianLi.Tests.Devices;

public class Galahad2ControllerTests {
    private const int FanChannel = 0;
    private const int PumpChannel = 1;
    private const int TrinityProductId = 0x7371;
    private const int VisionProductId = 0x7395;

    private static (Galahad2Controller controller, FakeDeviceTransport transport, FakeClock clock) NewController() {
        var transport = new FakeDeviceTransport();
        var clock = new FakeClock();
        var controller = new Galahad2Controller(0, transport, TrinityProductId, clock, new FakeLogger());
        return (controller, transport, clock);
    }

    private static (Galahad2Controller controller, FakeDeviceTransport transport) NewCooler(int productId = VisionProductId) {
        var transport = new FakeDeviceTransport();
        var controller = new Galahad2Controller(0, transport, productId, new FakeClock(), new FakeLogger());
        return (controller, transport);
    }

    // An LCD cooler's handshake reply: the RPM pairs, then the coolant valid flag, whole degrees and tenths.
    private static byte[] CoolerHandshakeReply(int fanRpm, int pumpRpm, byte valid, byte whole, byte tenths) {
        return CommandPacket.Build(
            0x81,
            (byte)((fanRpm >> 8) & 0xFF),
            (byte)(fanRpm & 0xFF),
            (byte)((pumpRpm >> 8) & 0xFF),
            (byte)(pumpRpm & 0xFF),
            valid,
            whole,
            tenths);
    }

    // The handshake reply frame: fan rpm at payload 0-1, pump rpm at payload 2-3, big-endian.
    private static byte[] HandshakeReply(int fanRpm, int pumpRpm) {
        return CommandPacket.Build(
            0x81,
            (byte)((fanRpm >> 8) & 0xFF),
            (byte)(fanRpm & 0xFF),
            (byte)((pumpRpm >> 8) & 0xFF),
            (byte)(pumpRpm & 0xFF));
    }

    [Fact]
    public void Constructor_DoesNoIo() {
        var (_, transport, _) = NewController();
        Assert.Empty(transport.Writes);
    }

    [Fact]
    public void ApplyPending_AfterTransportReopened_ReplaysLookThenResendsFanAndPump() {
        var (controller, transport, _) = NewController();
        var replayedAt = new List<int>();
        controller.ReplayOnReconnect(() => {
            replayedAt.Add(transport.Writes.Count);
            return true;
        });
        controller.SetTarget(FanChannel, 50);
        controller.SetTarget(PumpChannel, 70);
        controller.ApplyPending();
        transport.Clear();

        // The transport lost and reopened the cooler (a wake): no setup writes of its own, so the
        // saved look replays first, then both unchanged duties are re-sent - the cooler may have reset.
        transport.Generation = 1;
        controller.ApplyPending();

        Assert.Equal(new[] { 0 }, replayedAt);
        Assert.Equal(2, transport.Writes.Count);
        Assert.Equal(0x8B, transport.Writes[0][1]); // fan
        Assert.Equal(0x8A, transport.Writes[1][1]); // pump
    }

    // While the handle is still faulted the cooler is off the bus: the look is not replayed (it
    // would be refused, or reopen the path itself and be lost on it), and the duties go out as
    // usual, one of them being what reopens the cooler on the backoff. The look follows once it
    // is back.
    [Fact]
    public void ApplyPending_WhileTheTransportIsStillFaulted_ReplaysNothing_UntilTheCoolerIsBack() {
        var (controller, transport, _) = NewController();
        int replays = 0;
        controller.ReplayOnReconnect(() => {
            replays++;
            return true;
        });
        controller.SetTarget(FanChannel, 50);
        controller.ApplyPending();
        transport.Clear();

        transport.Generation = 1;
        transport.IsFaulted = true;
        controller.ApplyPending();

        Assert.Equal(0, replays);
        Assert.Empty(transport.Writes); // the duty is fresh, and nothing was replayed

        transport.IsFaulted = false;
        controller.ApplyPending();

        Assert.Equal(1, replays);
        Assert.Single(transport.Writes); // the fan, re-sent after the look
    }

    // A look the cooler refused stays owed on its own and is tried again on the keepalive
    // interval; the duties are re-sent regardless, and the reconnect is recorded.
    [Fact]
    public void ApplyPending_ALookTheCoolerRefused_StaysOwed_AndIsTriedAgainOnTheKeepaliveInterval() {
        var (controller, transport, clock) = NewController();
        int replays = 0;
        controller.ReplayOnReconnect(() => ++replays >= 2);
        controller.SetTarget(PumpChannel, 70);
        controller.ApplyPending();
        transport.Clear();

        transport.Generation = 1;
        controller.ApplyPending();
        Assert.Equal(1, replays);
        Assert.Single(transport.Writes);

        controller.ApplyPending();
        Assert.Equal(1, replays);
        clock.Advance(ChannelWriteDecision.RefreshInterval);
        controller.ApplyPending();
        Assert.Equal(2, replays);
        clock.Advance(ChannelWriteDecision.RefreshInterval);
        controller.ApplyPending();
        Assert.Equal(2, replays);
    }

    [Fact]
    public void ApplyPending_FanChannel_WritesTheFanCommand() {
        var (controller, transport, _) = NewController();

        controller.SetTarget(FanChannel, 50);
        controller.ApplyPending();

        Assert.Single(transport.Writes);
        Assert.Equal(0x8B, transport.Writes[0][1]); // SetFan command
        Assert.Equal(0x00, transport.Writes[0][6]); // motherboard-sync flag off
        Assert.Equal(50, transport.Writes[0][7]);   // duty 1:1
    }

    [Fact]
    public void ApplyPending_PumpChannel_FloorsTheDutySoThePumpNeverStops() {
        var (controller, transport, _) = NewController();

        controller.SetTarget(PumpChannel, 0); // a curve commanding 0% must not stop the pump
        controller.ApplyPending();

        Assert.Single(transport.Writes);
        Assert.Equal(0x8A, transport.Writes[0][1]); // SetPump command
        Assert.Equal(Galahad2Protocol.PumpDutyFloor, transport.Writes[0][7]);
    }

    [Fact]
    public void ApplyPending_UnchangedAndFresh_WritesNothing() {
        var (controller, transport, _) = NewController();
        controller.SetTarget(FanChannel, 50);
        controller.ApplyPending();
        transport.Clear();

        controller.ApplyPending(); // same target, clock not advanced

        Assert.Empty(transport.Writes);
    }

    [Fact]
    public void ApplyPending_StaleAfterFifteenSeconds_Reasserts() {
        var (controller, transport, clock) = NewController();
        controller.SetTarget(FanChannel, 50);
        controller.ApplyPending();
        transport.Clear();

        clock.Advance(TimeSpan.FromSeconds(15));
        controller.ApplyPending();

        Assert.Single(transport.Writes);
        Assert.Equal(0x8B, transport.Writes[0][1]);
    }

    [Fact]
    public void ApplyPending_LogsTheFirstSpeed_ButNotALaterChangeOrTheKeepaliveResend() {
        var clock = new FakeClock();
        var logger = new FakeLogger();
        var controller = new Galahad2Controller(0, new FakeDeviceTransport(), TrinityProductId, clock, logger);
        controller.SetTarget(FanChannel, 50);
        controller.ApplyPending();
        Assert.Contains("Set G0:fan = 50%", logger.Messages);
        int before = logger.Messages.Count;

        clock.Advance(ChannelWriteDecision.RefreshInterval);
        controller.ApplyPending();
        controller.SetTarget(FanChannel, 60);
        controller.ApplyPending();

        Assert.Equal(before, logger.Messages.Count);
    }

    [Fact]
    public void ReleaseChannel_StopsKeepaliveForThatChannel() {
        var (controller, transport, clock) = NewController();
        controller.SetTarget(PumpChannel, 80);
        controller.ApplyPending();
        controller.ReleaseChannel(PumpChannel);
        transport.Clear();

        clock.Advance(TimeSpan.FromSeconds(30));
        controller.ApplyPending();

        Assert.Empty(transport.Writes);
    }

    [Fact]
    public void PollRpm_WritesHandshakeAndCachesFanAndPumpRpm() {
        var (controller, transport, _) = NewController();
        transport.ReadReplies.Enqueue(HandshakeReply(1200, 2800));

        controller.PollRpm();

        Assert.Equal(0x81, transport.Writes[0][1]); // the handshake request was written
        Assert.Equal(1, transport.InterruptReadCount); // then the reply was read
        Assert.Equal(1200f, controller.GetRpm(FanChannel));
        Assert.Equal(2800f, controller.GetRpm(PumpChannel));
    }

    // A packet that arrives after the handshake is written and before the cooler's answer (another
    // program's reply, or one the Vision sends unasked) is read past, not decoded.
    [Fact]
    public void ForgetReadings_ReadsNothing_UntilTheNextPoll() {
        var (controller, transport, _) = NewController();
        transport.ReadReplies.Enqueue(HandshakeReply(1200, 2800));
        controller.PollRpm();

        controller.ForgetReadings();
        Assert.Null(controller.GetRpm(FanChannel));
        Assert.Null(controller.GetRpm(PumpChannel));

        transport.ReadReplies.Enqueue(HandshakeReply(1300, 2900));
        controller.PollRpm();
        Assert.Equal(1300f, controller.GetRpm(FanChannel));
        Assert.Equal(2900f, controller.GetRpm(PumpChannel));
    }

    [Fact]
    public void PollRpm_ReadsPastOtherReportsToTheHandshakeReply() {
        var (controller, transport, _) = NewController();
        transport.ReadReplies.Enqueue(CommandPacket.Build(0x8A, 0x00, 0x50));
        transport.ReadReplies.Enqueue(HandshakeReply(1200, 2800));

        controller.PollRpm();

        Assert.Equal(2, transport.InterruptReadCount);
        Assert.Equal(1200f, controller.GetRpm(FanChannel));
        Assert.Equal(2800f, controller.GetRpm(PumpChannel));
    }

    [Fact]
    public void PollRpm_AReportThatIsNotAHandshakeReply_IsNeverTakenAsRpm() {
        var (controller, transport, _) = NewController();
        transport.ReadReplies.Enqueue(HandshakeReply(1200, 2800));
        controller.PollRpm();
        for (int i = 0; i < 40; i++) {
            transport.ReadReplies.Enqueue(CommandPacket.Build(0x8A, 0x03, 0xE8, 0x07, 0xD0)); // would decode to a plausible 1000 and 2000 rpm
        }

        transport.Clear();

        controller.PollRpm();

        Assert.Equal(0x81, Assert.Single(transport.Writes)[1]);
        Assert.Equal(32, transport.InterruptReadCount);
        Assert.Equal(1200f, controller.GetRpm(FanChannel));
        Assert.Equal(2800f, controller.GetRpm(PumpChannel));
    }

    // A cooler that stops answering is said once, with how far the poll got and the command the last
    // report echoed, and once more when it answers again.
    [Fact]
    public void PollRpm_WithNoHandshakeReply_IsLoggedOnce_AndOnceWhenOneComesAgain() {
        var transport = new FakeDeviceTransport();
        var logger = new FakeLogger();
        var controller = new Galahad2Controller(0, transport, TrinityProductId, new FakeClock(), logger);
        transport.ReadReplies.Enqueue(HandshakeReply(1200, 2700));
        controller.PollRpm();
        transport.ReplyFor = _ => CommandPacket.Build(0x8B, 0x00, 0x32);

        controller.PollRpm();
        controller.PollRpm();
        transport.ReadReplies.Enqueue(HandshakeReply(1500, 2800));
        controller.PollRpm();
        transport.ReadReplies.Enqueue(HandshakeReply(1500, 2800));
        controller.PollRpm();

        Assert.Equal(
            new[] {
                "G0: the cooler did not answer the handshake (32 report(s) read, the last echoing command 0x8B); RPM left as it was (logged once until it does)",
                "G0: the cooler answers the handshake again",
            },
            logger.Messages);
        Assert.Equal(1500f, controller.GetRpm(FanChannel));
    }

    // A cooler that has never answered is not answering "again" when it first does.
    [Fact]
    public void PollRpm_TheFirstAnswerAfterAMiss_IsLoggedAsTheFirst() {
        var transport = new FakeDeviceTransport();
        var logger = new FakeLogger();
        var controller = new Galahad2Controller(0, transport, TrinityProductId, new FakeClock(), logger);

        controller.PollRpm();
        Assert.Null(controller.GetRpm(FanChannel)); // a cooler that never answered has no reading, not 0
        Assert.Null(controller.GetRpm(PumpChannel));
        transport.ReadReplies.Enqueue(HandshakeReply(1500, 2800));
        controller.PollRpm();

        Assert.Equal(
            new[] {
                "G0: the cooler did not answer the handshake (32 report(s) read, the last echoing command 0x00); RPM left as it was (logged once until it does)",
                "G0: the cooler answers the handshake for the first time",
            },
            logger.Messages);
    }

    // A stream of other reports cannot hold the tick: the poll stops reading once a second has passed,
    // even short of the report count.
    [Fact]
    public void PollRpm_StopsReadingOnceTheTimeLimitHasPassed() {
        var transport = new FakeDeviceTransport();
        var clock = new FakeClock();
        var logger = new FakeLogger();
        var controller = new Galahad2Controller(0, transport, TrinityProductId, clock, logger);
        transport.ReplyFor = _ => {
            clock.Advance(TimeSpan.FromMilliseconds(200));
            return CommandPacket.Build(0x8A, 0x00, 0x50);
        };

        controller.PollRpm();

        Assert.Equal(6, transport.InterruptReadCount); // reads at 0-1000 ms; the one due at 1200 ms is not made
        Assert.Single(transport.Writes);
        Assert.Equal(
            "G0: the cooler did not answer the handshake (6 report(s) read, the last echoing command 0x8A); RPM left as it was (logged once until it does)",
            Assert.Single(logger.Messages));
    }

    // A garbage first read leaves the reading as it was: none.
    [Fact]
    public void PollRpm_AnImplausibleFirstReading_LeavesNoReading() {
        var transport = new FakeDeviceTransport();
        var logger = new FakeLogger();
        var controller = new Galahad2Controller(0, transport, TrinityProductId, new FakeClock(), logger);
        transport.ReadReplies.Enqueue(HandshakeReply(50000, 2800));

        controller.PollRpm();

        Assert.Null(controller.GetRpm(FanChannel));
        Assert.Equal(2800f, controller.GetRpm(PumpChannel));
        Assert.Contains("G0:0 implausible rpm 50000 ignored, keeping no reading", logger.Messages);
    }

    [Fact]
    public void PollRpm_IgnoresImplausibleReading_AndKeepsLastGood() {
        var (controller, transport, _) = NewController();
        transport.ReadReplies.Enqueue(HandshakeReply(1500, 2800));
        controller.PollRpm();

        // A post-hibernate garbage read decodes to ~50000 rpm; it must be ignored, not cached.
        transport.ReadReplies.Enqueue(HandshakeReply(50000, 50000));
        controller.PollRpm();

        Assert.Equal(1500f, controller.GetRpm(FanChannel));
        Assert.Equal(2800f, controller.GetRpm(PumpChannel));
    }

    [Fact]
    public void Describe_NamesFanAndPumpDistinctly() {
        var (controller, _, _) = NewController();

        ChannelDescriptor fan = controller.Describe(FanChannel);
        ChannelDescriptor pump = controller.Describe(PumpChannel);

        Assert.Contains("Fan", fan.ControlName);
        Assert.Contains("Pump", pump.ControlName);
        Assert.NotEqual(fan.ControlId, pump.ControlId);
        Assert.NotEqual(fan.ControlId, fan.RpmId); // control and rpm ids never collide
    }

    [Fact]
    public void Dispose_DisposesTransport() {
        var (controller, transport, _) = NewController();
        controller.Dispose();
        Assert.True(transport.IsDisposed);
    }

    [Fact]
    public void PollRpm_LogsImplausibleOnsetOnce_ThenRecovery() {
        var transport = new FakeDeviceTransport();
        var logger = new FakeLogger();
        var controller = new Galahad2Controller(0, transport, TrinityProductId, new FakeClock(), logger);
        transport.ReadReplies.Enqueue(HandshakeReply(1500, 2800));
        transport.ReadReplies.Enqueue(HandshakeReply(1500, 50000));
        transport.ReadReplies.Enqueue(HandshakeReply(1500, 50000));
        transport.ReadReplies.Enqueue(HandshakeReply(1500, 2700));

        for (int i = 0; i < 4; i++) {
            controller.PollRpm();
        }

        Assert.Equal(2700f, controller.GetRpm(PumpChannel));
        Assert.Single(logger.Messages, m => m.Contains("G0:1 implausible rpm 50000"));
        Assert.Single(logger.Messages, m => m.Contains("G0:1 rpm recovered (2700)"));
    }

    [Fact]
    public void Constructor_RejectsMissingDependencies() {
        Assert.Throws<ArgumentNullException>(() => new Galahad2Controller(0, null!, TrinityProductId, new FakeClock(), new FakeLogger()));
        Assert.Throws<ArgumentNullException>(() => new Galahad2Controller(0, new FakeDeviceTransport(), TrinityProductId, null!, new FakeLogger()));
        Assert.Throws<ArgumentNullException>(() => new Galahad2Controller(0, new FakeDeviceTransport(), TrinityProductId, new FakeClock(), null!));
        Assert.Throws<ArgumentNullException>(
            () => new Galahad2Controller(0, new FakeDeviceTransport(), TrinityProductId, new FakeClock(), new FakeLogger()).ReplayOnReconnect(null!));
    }

    [Fact]
    public void ApplyPending_AfterAReopen_WithNoReplayRegistered_ResendsBothDuties() {
        var (controller, transport, _) = NewController();
        controller.SetTarget(FanChannel, 50);
        controller.SetTarget(PumpChannel, 70);
        controller.ApplyPending();
        transport.Clear();

        transport.Generation = 1;
        controller.ApplyPending();

        Assert.Equal(2, transport.Writes.Count);
    }

    [Fact]
    public void PollRpm_BothChannelsChangingStateInOnePoll_AreBothLogged() {
        var transport = new FakeDeviceTransport();
        var logger = new FakeLogger();
        var controller = new Galahad2Controller(0, transport, TrinityProductId, new FakeClock(), logger);
        transport.ReadReplies.Enqueue(HandshakeReply(50000, 50000));
        transport.ReadReplies.Enqueue(HandshakeReply(1500, 2800));

        controller.PollRpm();
        controller.PollRpm();

        Assert.Equal(2, logger.Messages.Count(m => m.Contains("implausible rpm")));
        Assert.Equal(2, logger.Messages.Count(m => m.Contains("rpm recovered")));
    }

    [Theory]
    [InlineData(0x7391)]
    [InlineData(0x7395)]
    [InlineData(0x7398)]
    [InlineData(0x7399)]
    [InlineData(0x739A)]
    public void AnLcdCooler_ReportsTheCoolantTemperature_UnderItsOwnId(int productId) {
        var (controller, transport) = NewCooler(productId);
        transport.ReadReplies.Enqueue(CoolerHandshakeReply(1440, 2910, 0x01, 21, 6));

        Assert.Null(controller.GetTemperature(0)); // not measured until the cooler answers
        controller.PollRpm();

        Assert.Equal(1, controller.TemperatureCount);
        TemperatureDescriptor coolant = controller.DescribeTemperature(0);
        Assert.Equal("LianLi/0/coolant/temp", coolant.Id);
        // A Vision is named as Lian Li sells it (GA II LCD); a HydroShift LCD keeps the numbered name.
        Assert.Equal(Galahad2Protocol.HasScreen(productId) ? "Lian Li GA II LCD Coolant" : "Lian Li Galahad #1 Coolant", coolant.Name);
        Assert.Equal(21.6f, controller.GetTemperature(0));
        Assert.Equal(1440f, controller.GetRpm(FanChannel));
        Assert.Equal(2910f, controller.GetRpm(PumpChannel));
    }

    // A reply whose valid flag is clear has no coolant reading: the last one is not kept, so a curve
    // on it does not follow a stale value.
    [Fact]
    public void AnLcdCooler_AReplyWithTheValidFlagClear_LeavesTheCoolantNotMeasured() {
        var (controller, transport) = NewCooler();
        transport.ReadReplies.Enqueue(CoolerHandshakeReply(1440, 2910, 0x01, 21, 6));
        controller.PollRpm();

        transport.ReadReplies.Enqueue(CoolerHandshakeReply(1440, 2910, 0x00, 21, 6));
        controller.PollRpm();

        Assert.Null(controller.GetTemperature(0));
        Assert.Equal(1440f, controller.GetRpm(FanChannel));
    }

    // A handshake that goes unanswered leaves the coolant as it was, as it does the RPM; forgetting
    // the readings, as the plugin does for a cooler that has stopped answering, forgets it too.
    [Fact]
    public void AnLcdCooler_KeepsTheCoolantThroughAMissedHandshake_AndForgetsItWithTheReadings() {
        var (controller, transport) = NewCooler();
        transport.ReadReplies.Enqueue(CoolerHandshakeReply(1440, 2910, 0x01, 21, 6));
        controller.PollRpm();

        controller.PollRpm(); // nothing answers
        Assert.Equal(21.6f, controller.GetTemperature(0));

        controller.ForgetReadings();
        Assert.Null(controller.GetTemperature(0));
        Assert.Null(controller.GetRpm(FanChannel));
        Assert.Null(controller.GetRpm(PumpChannel));
    }

    // The Trinity's reply has bytes where the LCD coolers keep the coolant, but nothing shows they are
    // a temperature: it gets no temperature sensor, and its reply is never read as one.
    [Theory]
    [InlineData(0x7371)]
    [InlineData(0x7373)]
    public void ATrinity_ReportsNoTemperature(int productId) {
        var (controller, transport) = NewCooler(productId);
        transport.ReadReplies.Enqueue(CoolerHandshakeReply(1440, 2670, 0x01, 0x01, 0x01));

        controller.PollRpm();

        Assert.Equal(0, controller.TemperatureCount);
        Assert.Null(controller.GetTemperature(0));
        Assert.Equal(1440f, controller.GetRpm(FanChannel));
        Assert.Equal(2670f, controller.GetRpm(PumpChannel));
    }

    private static (Galahad2Controller controller, FakeDeviceTransport transport, FakeClock clock, FakeLogger logger) NewMotherboardPumpCooler() {
        var transport = new FakeDeviceTransport();
        var clock = new FakeClock();
        var logger = new FakeLogger();
        var controller = new Galahad2Controller(0, transport, 0x7395, clock, logger);
        return (controller, transport, clock, logger);
    }

    // A Vision LCD's pump follows the motherboard header: the first tick after the cooler opens
    // hands it over, with no control having set anything.
    [Fact]
    public void AVisionLcd_HandsThePumpToTheMotherboardHeader_OnTheFirstTick() {
        var (controller, transport, _, logger) = NewMotherboardPumpCooler();
        Assert.Empty(transport.Writes); // not from the constructor

        controller.ApplyPending();

        Assert.Equal(Galahad2Protocol.EncodeFollowMotherboardPump(), Assert.Single(transport.Writes));
        Assert.Contains("Set G0:pump to follow the motherboard's PWM header", logger.Messages);
    }

    // The hand-over is re-sent on the keepalive interval like a duty, beside the fan's own duty,
    // and logged only the first time.
    [Fact]
    public void AVisionLcd_ResendsTheHandOverOnTheKeepaliveInterval() {
        var (controller, transport, clock, logger) = NewMotherboardPumpCooler();
        controller.SetTarget(FanChannel, 40);
        controller.ApplyPending();
        transport.Clear();

        controller.ApplyPending();
        Assert.Empty(transport.Writes);

        clock.Advance(ChannelWriteDecision.RefreshInterval);
        controller.ApplyPending();

        Assert.Equal(2, transport.Writes.Count);
        Assert.Equal(Galahad2Protocol.EncodeFollowMotherboardPump(), transport.Writes[0]); // before a fan write that may fail
        Assert.Equal(Galahad2Protocol.EncodeSetFan(VisionProductId, motherboardSync: false, dutyPercent: 40), transport.Writes[1]);
        Assert.Single(logger.Messages, m => m.Contains("follow the motherboard"));
        Assert.Contains("Set G0:fan = 40%", logger.Messages);
    }

    // A cooler that was re-enumerated may have come back reset, so the hand-over goes out again at
    // once, not at the next keepalive.
    [Fact]
    public void AVisionLcd_ResendsTheHandOverAfterAReconnect() {
        var (controller, transport, _, _) = NewMotherboardPumpCooler();
        controller.ApplyPending();
        transport.Clear();

        transport.Generation = 1;
        controller.ApplyPending();

        Assert.Equal(Galahad2Protocol.EncodeFollowMotherboardPump(), Assert.Single(transport.Writes));
    }

    // A Vision LCD is named as Lian Li sells it, whatever its index; every other Galahad keeps its
    // numbered name. Only the names differ: the ids, which FanControl's bindings key on, are the same.
    [Fact]
    public void AVisionLcd_IsNamedAsTheGaIILcd_AndATrinityKeepsItsNumberedName() {
        var vision = new Galahad2Controller(1, new FakeDeviceTransport(), VisionProductId, new FakeClock(), new FakeLogger());
        var trinity = new Galahad2Controller(1, new FakeDeviceTransport(), TrinityProductId, new FakeClock(), new FakeLogger());

        ChannelDescriptor visionFan = vision.Describe(FanChannel);
        Assert.Equal("LianLi/1/ch0/ctl", visionFan.ControlId);
        Assert.Equal("Lian Li GA II LCD Fan", visionFan.ControlName);
        Assert.Equal("Lian Li GA II LCD Fan RPM", visionFan.RpmName);
        Assert.Equal("Lian Li GA II LCD Pump RPM", vision.Describe(PumpChannel).RpmName);
        Assert.Equal("Lian Li GA II LCD Coolant", vision.DescribeTemperature(0).Name);

        ChannelDescriptor trinityPump = trinity.Describe(PumpChannel);
        Assert.Equal("LianLi/1/ch1/ctl", trinityPump.ControlId);
        Assert.Equal("Lian Li Galahad #2 Pump", trinityPump.ControlName);
        Assert.Equal("Lian Li Galahad #2 Pump RPM", trinityPump.RpmName);
    }

    // FanControl drives the pump through the motherboard header's control, so the plugin registers
    // no pump control, but the pump's RPM stays, under the id it has always had.
    [Fact]
    public void AVisionLcd_ShowsNoPumpControl_ButKeepsBothSpeedReadings() {
        var (controller, transport, _, _) = NewMotherboardPumpCooler();
        transport.ReadReplies.Enqueue(CoolerHandshakeReply(0, 2910, 0x01, 21, 6));
        controller.PollRpm();

        Assert.True(controller.IsChannelPopulated(FanChannel));
        Assert.False(controller.IsChannelPopulated(PumpChannel));
        Assert.Equal(2, controller.FanSpeedCount);
        FanSpeedDescriptor pump = controller.DescribeFanSpeed(PumpChannel);
        Assert.Equal("LianLi/0/ch1/fan", pump.Id);
        Assert.Equal("Lian Li GA II LCD Pump RPM", pump.Name);
        Assert.Equal(2910f, controller.GetFanSpeed(PumpChannel));
        Assert.Equal(0f, controller.GetFanSpeed(FanChannel));
        Assert.Equal(21.6f, controller.GetTemperature(0));
    }

    // A pump control remembered from a build that had one cannot take the pump back: its duty and
    // its release are ignored, and the hand-over keeps going out.
    [Fact]
    public void AVisionLcd_IgnoresADutyOrReleaseForThePump() {
        var (controller, transport, clock, _) = NewMotherboardPumpCooler();
        controller.SetTarget(PumpChannel, 0);
        controller.ApplyPending();
        controller.ReleaseChannel(PumpChannel);
        clock.Advance(ChannelWriteDecision.RefreshInterval);
        controller.ApplyPending();

        Assert.Equal(2, transport.Writes.Count);
        Assert.All(transport.Writes, w => Assert.Equal(Galahad2Protocol.EncodeFollowMotherboardPump(), w));
    }

    // The Trinity keeps both controls and its driven pump: nothing is sent until a control sets a
    // duty, the duty goes out with the source byte clear, and the floor still applies.
    [Theory]
    [InlineData(0x7371)]
    [InlineData(0x7373)]
    public void ATrinity_KeepsItsPumpControl_AndDrivesThePumpItself(int productId) {
        var transport = new FakeDeviceTransport();
        var controller = new Galahad2Controller(0, transport, productId, new FakeClock(), new FakeLogger());

        Assert.True(controller.IsChannelPopulated(FanChannel));
        Assert.True(controller.IsChannelPopulated(PumpChannel));
        controller.ApplyPending();
        Assert.Empty(transport.Writes);

        controller.SetTarget(PumpChannel, 20);
        controller.ApplyPending();
        Assert.Equal(Galahad2Protocol.EncodeSetPump(motherboardSync: false, dutyPercent: Galahad2Protocol.PumpDutyFloor), Assert.Single(transport.Writes));

        controller.ReleaseChannel(PumpChannel);
        transport.Clear();
        controller.ApplyPending();
        Assert.Empty(transport.Writes);
    }

    // ---------- screen frames ----------

    private static (Galahad2Controller controller, FakeDeviceTransport transport, FakeClock clock, CoolerHandoff handoff, FakeLogger logger) NewScreen() {
        var transport = new FakeDeviceTransport();
        var clock = new FakeClock();
        var handoff = new CoolerHandoff(clock);
        var logger = new FakeLogger();
        var controller = new Galahad2Controller(0, transport, 0x7395, clock, logger, handoff);
        return (controller, transport, clock, handoff, logger);
    }

    private static byte[] Jpeg(int length) {
        var jpeg = new byte[length];
        jpeg[0] = 0xFF;
        jpeg[1] = 0xD8;
        jpeg[length - 2] = 0xFF;
        jpeg[length - 1] = 0xD9;
        return jpeg;
    }

    // The poll that lets the next frame go after one that failed: the cooler answers its status.
    private static void AnswerStatus(Galahad2Controller controller, FakeDeviceTransport transport, FakeClock clock) {
        bool failReads = transport.FailReads;
        transport.FailReads = false;
        transport.ReplyFor = _ => CoolerHandshakeReply(1200, 2700, 1, 31, 5);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(PollOutcome.Polled, controller.PollRpm());
        transport.FailReads = failReads;
    }

    // What the lines about a frame that broke off end with, for the build under test.
    private static string FramesSoFar(int framesSinceFailure, int packets, int framesSinceStart)
        => $"since the last failure: {framesSinceFailure} frames, {packets} packets; since the plugin started: {framesSinceStart} frames; plugin {PluginVersion.Of(typeof(Galahad2Controller).Assembly)}";

    private static List<byte[]> FramePackets(FakeDeviceTransport transport) => transport.Writes.Where(w => w[1] == 0x0E).ToList();

    // The writes without the status request that goes out behind each frame: what is left of the status
    // requests are the poll's.
    private static List<byte[]> WithoutFrameRequests(FakeDeviceTransport transport)
        => transport.Writes.Where((w, i) => i == 0 || w[1] != 0x81 || transport.Writes[i - 1][1] != 0x0E).ToList();

    [Fact]
    public void ApplyPending_SendsTheWaitingFrame_AfterTheDuties_AsSendJpegPackets_AndNeverAgain() {
        var (controller, transport, _, handoff, logger) = NewScreen();
        byte[] jpeg = Jpeg(4200);
        handoff.OfferFrame(jpeg);

        controller.ApplyPending();

        Assert.Equal(Galahad2Protocol.EncodeFollowMotherboardPump(), transport.Writes[0]);
        Assert.Equal(Galahad2ScreenEncoder.EncodeJpeg(jpeg).Append(Galahad2Protocol.EncodeHandshakeRequest()), transport.Writes.Skip(1));
        Assert.Single(logger.Messages, m => m == "G0: showing SpaceDeck's screen frames (4200 bytes in 5 packets)");

        transport.Clear();
        controller.ApplyPending();
        Assert.Empty(transport.Writes);
    }

    [Fact]
    public void ThreeFramesGoOutOneAfterAnother_OnePerTick_AndAFourthWaitsForTheBucketToRefill() {
        Assert.Equal(30, Galahad2Controller.MostFramesPerSecond);
        Assert.Equal(3, Galahad2Controller.FrameBurst);
        var (controller, transport, clock, handoff, logger) = NewScreen();
        for (int i = 1; i <= 3; i++) {
            handoff.OfferFrame(Jpeg(10 * i));
            controller.ApplyPending();
            Assert.Equal(10 * i, Assert.Single(FramePackets(transport))[10]);
            transport.Clear();
        }

        // The bucket is empty, and refills a frame each thirtieth of a second, 33.3 ms: 33 ms is too
        // soon, 34 ms is not.
        handoff.OfferFrame(Jpeg(40));
        controller.ApplyPending();
        Assert.Empty(FramePackets(transport));
        clock.Advance(TimeSpan.FromMilliseconds(33));
        controller.ApplyPending();
        Assert.Empty(FramePackets(transport));

        clock.Advance(TimeSpan.FromMilliseconds(1));
        controller.ApplyPending();
        Assert.Equal(40, Assert.Single(FramePackets(transport))[10]);
        Assert.Single(logger.Messages, m => m.Contains("showing SpaceDeck's screen frames"));
    }

    [Fact]
    public void AFrame_AfterTheClockSteppedBack_IsNotHeldBack() {
        var (controller, transport, clock, handoff, _) = NewScreen();
        for (int i = 0; i < Galahad2Controller.FrameBurst; i++) {
            handoff.OfferFrame(Jpeg(10));
            controller.ApplyPending();
        }

        Assert.Equal(3, FramePackets(transport).Count);
        transport.Clear();

        clock.Advance(TimeSpan.FromSeconds(-1));
        handoff.OfferFrame(Jpeg(20));
        controller.ApplyPending();

        Assert.Single(FramePackets(transport));
    }

    [Fact]
    public void AFrame_WaitsWhileTheCoolerIsOffTheBus() {
        var (controller, transport, _, handoff, _) = NewScreen();
        transport.IsFaulted = true;
        handoff.OfferFrame(Jpeg(10));

        controller.ApplyPending();
        Assert.Empty(FramePackets(transport));

        transport.IsFaulted = false;
        controller.ApplyPending();
        Assert.Single(FramePackets(transport));
    }

    [Fact]
    public void AFrameThatCannotBeWritten_CostsOnlyThatFrame_AndIsLoggedOnceUntilOneIsSent() {
        var (controller, transport, clock, handoff, logger) = NewScreen();
        transport.FailWrite = report => report[1] == 0x0E;
        controller.SetTarget(FanChannel, 40);

        handoff.OfferFrame(Jpeg(10));
        controller.ApplyPending();
        AnswerStatus(controller, transport, clock);
        handoff.OfferFrame(Jpeg(10));
        controller.ApplyPending();

        Assert.Equal(3, transport.Writes.Count); // the fan, the pump and the poll, nothing of either frame
        Assert.Single(logger.Messages, m => m == "G0: a screen frame could not be sent, so it was dropped (logged once until one is sent): simulated device write failure");
        Assert.Null(handoff.TakeFrame());

        transport.FailWrite = null;
        AnswerStatus(controller, transport, clock);
        handoff.OfferFrame(Jpeg(10));
        controller.ApplyPending();
        clock.Advance(TimeSpan.FromSeconds(1));
        handoff.OfferFrame(Jpeg(10));
        controller.ApplyPending();

        Assert.Equal(2, FramePackets(transport).Count);
        Assert.Single(logger.Messages, m => m == "G0: screen frames are sent again (10 bytes in 1 packets)");
        Assert.DoesNotContain(logger.Messages, m => m.StartsWith("G0: showing", StringComparison.Ordinal));
    }

    // The line that says where a frame broke off: the packet, the time since the frame before and since the
    // cooler's last answer, and what went out since the last failure. Once per run of failures.
    [Fact]
    public void AFrameThatBreaksOffHalfway_IsLoggedWithThePacketThatFailed() {
        var (controller, transport, clock, handoff, logger) = NewScreen();
        transport.OnWrite = report => clock.Advance(TimeSpan.FromMilliseconds(report[1] == 0x0E ? 1 : 0));
        transport.Answer = _ => FrameAnswer;
        handoff.OfferFrame(Jpeg(3000)); // three packets
        controller.ApplyPending();

        clock.Advance(TimeSpan.FromMilliseconds(40));
        transport.FailWrite = report => report[1] == 0x0E && report[8] == 2;
        handoff.OfferFrame(Jpeg(4200)); // five packets, the third fails
        controller.ApplyPending();

        Assert.Single(logger.Faults, m => m == "G0: packet 3 of 5 (a 1024-byte report handed to Windows as 1024 bytes; frame of 4200 bytes) failed 2 ms into the frame: simulated device write failure; 40 ms after the frame before; last status answer 42 ms before; " + FramesSoFar(1, 5, 1));

        AnswerStatus(controller, transport, clock);
        handoff.OfferFrame(Jpeg(4200));
        controller.ApplyPending();
        Assert.Single(logger.Messages, m => m.StartsWith("G0: packet", StringComparison.Ordinal));
    }

    // A slow frame has its own line, which must not keep a packet that fails after it out of the log.
    [Fact]
    public void AFrameThatFailsAfterASlowOne_IsStillLoggedWithItsPacket() {
        var (controller, transport, clock, handoff, logger) = NewScreen();
        transport.OnWrite = report => clock.Advance(TimeSpan.FromMilliseconds(report[1] == 0x0E ? 1200 : 0));
        handoff.OfferFrame(Jpeg(10));
        controller.ApplyPending();
        clock.Advance(Galahad2Controller.SlowFramePause);
        transport.FailWrite = report => report[1] == 0x0E;
        handoff.OfferFrame(Jpeg(10));
        controller.ApplyPending();

        Assert.StartsWith("G0: packet 1 of 1", Assert.Single(logger.Faults));
    }

    // ---------- frames that keep failing ----------

    // Frames that fail, each followed by an answered status, until frames are stopped.
    private static void FailFramesUntilHeld(Galahad2Controller controller, FakeDeviceTransport transport, FakeClock clock, CoolerHandoff handoff) {
        transport.FailWrite = report => report[1] == 0x0E;
        for (int i = 0; i < Galahad2Controller.FrameFaultLimit; i++) {
            Assert.True(TryFrame(controller, transport, clock, handoff));
        }
    }

    // Whether a frame offered now is tried, whatever comes of it; the status is answered after it.
    private static bool TryFrame(Galahad2Controller controller, FakeDeviceTransport transport, FakeClock clock, CoolerHandoff handoff) {
        Func<byte[], bool>? fail = transport.FailWrite;
        bool tried = false;
        transport.FailWrite = report => {
            tried |= report[1] == 0x0E;
            return fail?.Invoke(report) ?? false;
        };
        handoff.OfferFrame(Jpeg(10));
        controller.ApplyPending();
        transport.FailWrite = fail;
        AnswerStatus(controller, transport, clock);
        return tried;
    }

    private static int HeldLines(FakeLogger logger) => logger.Faults.Count(m => m.Contains(" screen frames failed without 10 s of working frames in between", StringComparison.Ordinal));

    [Fact]
    public void ThreeFramesInARowThatFail_WhileTheStatusIsAnswered_StopFrames_WhichAreTriedAgainAfterTenMinutes_ThenHourly() {
        var (controller, transport, clock, handoff, logger) = NewScreen();
        FailFramesUntilHeld(controller, transport, clock, handoff);

        Assert.Single(logger.Faults, m => m == "G0: 3 screen frames failed without 10 s of working frames in between, while the cooler still answers its status, so no more are sent and its coolant, pump and fan readings go on; one is tried again after 10 minutes, then every 60 minutes, and when the plugin starts (logged once until frames work again)");
        Assert.Equal(31.5f, controller.GetTemperature(0));

        clock.Advance(TimeSpan.FromMinutes(9));
        Assert.False(TryFrame(controller, transport, clock, handoff));

        // One that fails again stops them for an hour. Where it broke off is logged, but not again that they stop.
        clock.Advance(TimeSpan.FromMinutes(1));
        AnswerStatus(controller, transport, clock);
        for (int hour = 0; hour < 3; hour++) {
            Assert.True(TryFrame(controller, transport, clock, handoff));
            Assert.False(TryFrame(controller, transport, clock, handoff));
            clock.Advance(TimeSpan.FromMinutes(59));
            Assert.False(TryFrame(controller, transport, clock, handoff));
            clock.Advance(TimeSpan.FromMinutes(1));
            AnswerStatus(controller, transport, clock);
        }

        Assert.Equal(1, HeldLines(logger));
        Assert.Equal(4, logger.Faults.Count(m => m.StartsWith("G0: packet", StringComparison.Ordinal))); // the first, and each try
        Assert.Equal(5, logger.Faults.Count);
    }

    // The status request behind a frame is part of it: until that has gone through, the frame is not said to
    // have been sent again.
    [Fact]
    public void AFrameWhoseStatusRequestFails_IsNotSaidToBeSentAgain() {
        var (controller, transport, clock, handoff, logger) = NewScreen();
        transport.FailWrite = report => report[1] == 0x0E;
        Assert.True(TryFrame(controller, transport, clock, handoff));

        byte before = 0;
        transport.FailWrite = report => {
            bool behindAFrame = before == 0x02 && report[1] == 0x81;
            before = report[0];
            return behindAFrame;
        };
        handoff.OfferFrame(Jpeg(10));
        controller.ApplyPending();
        Assert.DoesNotContain(logger.Messages, m => m.Contains("are sent again", StringComparison.Ordinal));

        transport.FailWrite = null;
        transport.Answer = _ => FrameAnswer;
        AnswerStatus(controller, transport, clock);
        handoff.OfferFrame(Jpeg(10));
        controller.ApplyPending();
        Assert.Single(logger.Messages, m => m.Contains("are sent again", StringComparison.Ordinal));
    }

    // While frames are stopped, one offered wakes nobody, as with a cooler that does not answer.
    [Fact]
    public void WhileFramesAreStopped_TheyAreNotTaken() {
        var (controller, transport, clock, handoff, _) = NewScreen();
        FailFramesUntilHeld(controller, transport, clock, handoff);
        int wakes = 0;
        handoff.WakeWith(() => wakes++);

        handoff.OfferFrame(Jpeg(10));
        Assert.Equal(0, wakes);

        clock.Advance(Galahad2Controller.FirstFrameHold);
        AnswerStatus(controller, transport, clock);
        handoff.OfferFrame(Jpeg(10));
        Assert.Equal(1, wakes);
    }

    [Fact]
    public void FramesThatWorkAgainForTenSeconds_AreSentAsBefore_AndAreLogged() {
        var (controller, transport, clock, handoff, logger) = NewScreen();
        FailFramesUntilHeld(controller, transport, clock, handoff);
        transport.FailWrite = null;
        clock.Advance(Galahad2Controller.FirstFrameHold);
        AnswerStatus(controller, transport, clock);

        Assert.True(TryFrame(controller, transport, clock, handoff));
        Assert.DoesNotContain(logger.Faults, m => m.StartsWith("G0: screen frames work again", StringComparison.Ordinal));
        for (int second = 0; second < 10; second++) {
            Assert.True(TryFrame(controller, transport, clock, handoff));
        }

        Assert.Single(logger.Faults, m => m == "G0: screen frames work again, so they are sent as before");

        // From nothing again: three more, for ten minutes.
        FailFramesUntilHeld(controller, transport, clock, handoff);
        Assert.Equal(2, HeldLines(logger));
        clock.Advance(Galahad2Controller.FirstFrameHold);
        AnswerStatus(controller, transport, clock);
        Assert.True(TryFrame(controller, transport, clock, handoff));
    }

    [Fact]
    public void AGoodFrameBetweenTwoThatFail_DoesNotStartTheCountAgain_ButTenGoodSecondsDo() {
        var (controller, transport, clock, handoff, logger) = NewScreen();
        for (int i = 0; i < 5; i++) {
            transport.FailWrite = i % 2 == 0 ? report => report[1] == 0x0E : null;
            Assert.True(TryFrame(controller, transport, clock, handoff));
        }

        Assert.Equal(1, HeldLines(logger));

        (controller, transport, clock, handoff, logger) = NewScreen();
        for (int i = 0; i < 6; i++) {
            transport.FailWrite = report => report[1] == 0x0E;
            Assert.True(TryFrame(controller, transport, clock, handoff));
            transport.FailWrite = null;
            clock.Advance(Galahad2Controller.FramesHealthyAfter);
            Assert.True(TryFrame(controller, transport, clock, handoff));
        }

        Assert.Equal(0, HeldLines(logger));
    }

    // A slow frame's pause is longer than the healthy spell, but nothing goes out in it.
    [Fact]
    public void ThePauseAfterASlowFrame_IsNoHealthySpell() {
        var (controller, transport, clock, handoff, logger) = NewScreen();
        FailFramesUntilHeld(controller, transport, clock, handoff);
        transport.FailWrite = null;
        clock.Advance(Galahad2Controller.FirstFrameHold);
        AnswerStatus(controller, transport, clock);

        transport.OnWrite = report => clock.Advance(TimeSpan.FromMilliseconds(report[1] == 0x0E ? 1200 : 0));
        Assert.True(TryFrame(controller, transport, clock, handoff));
        transport.OnWrite = null;
        clock.Advance(Galahad2Controller.SlowFramePause);
        Assert.True(TryFrame(controller, transport, clock, handoff));
        Assert.DoesNotContain(logger.Faults, m => m.StartsWith("G0: screen frames work again", StringComparison.Ordinal));

        clock.Advance(Galahad2Controller.FramesHealthyAfter);
        Assert.True(TryFrame(controller, transport, clock, handoff));
        Assert.Single(logger.Faults, m => m.StartsWith("G0: screen frames work again", StringComparison.Ordinal));
    }

    // A cooler that has hung answers no status: its frames are not counted, and none goes out until it does.
    [Fact]
    public void AfterAFrameThatFailed_NoneIsSentUntilTheStatusIsAnswered() {
        var (controller, transport, clock, handoff, logger) = NewScreen();
        transport.FailWrite = report => report[1] == 0x0E;
        handoff.OfferFrame(Jpeg(10));
        controller.ApplyPending();
        transport.FailWrite = null;

        for (int second = 0; second < 5; second++) {
            clock.Advance(TimeSpan.FromSeconds(1));
            handoff.OfferFrame(Jpeg(10));
            controller.ApplyPending();
        }

        Assert.Empty(FramePackets(transport));
        AnswerStatus(controller, transport, clock);
        controller.ApplyPending();
        Assert.Single(FramePackets(transport));
        Assert.Equal(0, HeldLines(logger));
    }

    [Fact]
    public void TheVeryFirstFrameThatFails_SaysThatNothingWentBefore() {
        var (controller, transport, _, handoff, logger) = NewScreen();
        transport.FailWrite = report => report[1] == 0x0E;
        handoff.OfferFrame(Jpeg(10));
        controller.ApplyPending();

        Assert.Single(logger.Faults, m => m == "G0: packet 1 of 1 (a 1024-byte report handed to Windows as 1024 bytes; frame of 10 bytes) failed 0 ms into the frame: simulated device write failure; unknown after the frame before; last status answer unknown before; " + FramesSoFar(0, 0, 0));
    }

    // A frame whose packets are each slow but none fails would hold the duties and the status poll
    // for the whole frame: past the limit its rest is dropped and frames pause, logged once until
    // one is sent, while the fan command and the poll go on.
    [Fact]
    public void AFrameThatRunsOverItsTimeLimit_IsCut_AndFramesPause() {
        var (controller, transport, clock, handoff, logger) = NewScreen();
        transport.OnWrite = report => {
            if (report[1] == 0x0E) {
                clock.Advance(TimeSpan.FromMilliseconds(600));
            }
        };

        handoff.OfferFrame(Jpeg(5000)); // ten packets
        controller.ApplyPending();

        Assert.Equal(2, FramePackets(transport).Count);
        Assert.Single(logger.Messages, m => m == "G0: a screen frame took longer than 1000 ms to write (1200 ms so far), so the rest of it was dropped and no frames are sent for 15 s (logged once until one is sent)");

        transport.Clear();
        controller.SetTarget(FanChannel, 40);
        clock.Advance(TimeSpan.FromSeconds(10));
        handoff.OfferFrame(Jpeg(10));
        controller.ApplyPending();
        Assert.Empty(FramePackets(transport));
        Assert.NotEmpty(transport.Writes);

        // Slow again after the pause: cut again, and not logged again.
        clock.Advance(Galahad2Controller.SlowFramePause);
        handoff.OfferFrame(Jpeg(5000));
        controller.ApplyPending();
        Assert.Equal(2, FramePackets(transport).Count);
        Assert.Single(logger.Messages, m => m.StartsWith("G0: a screen frame took longer", StringComparison.Ordinal));

        // A clock that stepped back ends the pause, and a quick frame goes out whole.
        transport.OnWrite = null;
        transport.Clear();
        clock.Advance(TimeSpan.FromSeconds(-5));
        handoff.OfferFrame(Jpeg(10));
        controller.ApplyPending();
        Assert.Single(FramePackets(transport));
        Assert.Single(logger.Messages, m => m == "G0: screen frames are sent again (10 bytes in 1 packets)");
    }

    // SpaceDeck's black picture comes once when its service stops: a pause after a slow frame lets one flat
    // picture through, and stays as long as it was, whether or not the cooler answers behind it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ABlackPicture_GetsThroughThePauseAfterASlowFrame_Once(bool answered) {
        var (controller, transport, clock, handoff, logger) = NewScreen();
        transport.Answer = _ => FrameAnswer;
        handoff.OfferFrame(Jpeg(10));
        controller.ApplyPending();
        transport.OnWrite = report => clock.Advance(TimeSpan.FromMilliseconds(report[1] == 0x0E ? 1200 : 0));
        clock.Advance(TimeSpan.FromSeconds(1));
        handoff.OfferFrame(Jpeg(10));
        controller.ApplyPending();
        transport.OnWrite = null;
        transport.Clear();
        if (!answered) {
            transport.Answer = _ => null;
        }

        clock.Advance(TimeSpan.FromSeconds(2));
        handoff.OfferFrame(Jpeg(3000));
        controller.ApplyPending();
        Assert.Empty(FramePackets(transport));

        byte[] black = Protocol.FlatPictureTests.Black();
        handoff.OfferFrame(black);
        controller.ApplyPending();
        Assert.Equal(Galahad2ScreenEncoder.EncodeJpeg(black).Count, FramePackets(transport).Count);
        Assert.DoesNotContain(logger.Messages, m => m.Contains("sent again", StringComparison.Ordinal)); // they are not, yet

        transport.Clear();
        clock.Advance(TimeSpan.FromSeconds(5));
        handoff.OfferFrame(Jpeg(10));
        controller.ApplyPending();
        handoff.OfferFrame(black);
        controller.ApplyPending();
        Assert.Empty(FramePackets(transport));

        clock.Advance(Galahad2Controller.SlowFramePause);
        handoff.OfferFrame(Jpeg(10));
        controller.ApplyPending();
        Assert.Single(FramePackets(transport));
        Assert.Single(logger.Messages, m => m.Contains("sent again", StringComparison.Ordinal));
    }

    // The limit is checked before each packet, so a frame that runs over on its last packet (or its
    // only one) goes out whole: it still pauses frames and is logged, with nothing cut.
    [Fact]
    public void AFrameThatRunsOverOnItsLastPacket_IsWhole_AndFramesPause() {
        var (controller, transport, clock, handoff, logger) = NewScreen();
        transport.OnWrite = report => {
            if (report[1] == 0x0E) {
                clock.Advance(TimeSpan.FromMilliseconds(1200));
            }
        };

        handoff.OfferFrame(Jpeg(10)); // one packet
        controller.ApplyPending();

        Assert.Single(FramePackets(transport));
        Assert.Single(logger.Messages, m => m == "G0: a screen frame took longer than 1000 ms to write (1200 ms), so no frames are sent for 15 s (logged once until one is sent)");

        transport.Clear();
        clock.Advance(TimeSpan.FromSeconds(10));
        handoff.OfferFrame(Jpeg(10));
        controller.ApplyPending();
        Assert.Empty(FramePackets(transport));

        // Two packets whose second runs over: whole, paused again, not logged again.
        transport.OnWrite = report => {
            if (report[1] == 0x0E) {
                clock.Advance(TimeSpan.FromMilliseconds(600));
            }
        };
        clock.Advance(Galahad2Controller.SlowFramePause);
        handoff.OfferFrame(Jpeg(2000)); // two packets
        controller.ApplyPending();
        Assert.Equal(2, FramePackets(transport).Count);
        Assert.Single(logger.Messages, m => m.StartsWith("G0: a screen frame took longer", StringComparison.Ordinal));

        transport.Clear();
        clock.Advance(TimeSpan.FromSeconds(10));
        handoff.OfferFrame(Jpeg(10));
        controller.ApplyPending();
        Assert.Empty(FramePackets(transport));

        // A frame within the limit after the pause goes out and ends the run.
        transport.OnWrite = null;
        clock.Advance(Galahad2Controller.SlowFramePause);
        handoff.OfferFrame(Jpeg(10));
        controller.ApplyPending();
        Assert.Single(FramePackets(transport));
        Assert.Single(logger.Messages, m => m == "G0: screen frames are sent again (10 bytes in 1 packets)");
    }

    // Only a transfer that failed is dropped with its frame: anything else is a bug, and reaches the
    // controller loop's per-controller catch instead of reading as "could not be sent".
    [Fact]
    public void AFrameWriteThatFailsWithAnythingButAnIoFault_IsNotSwallowed() {
        var (controller, transport, _, handoff, logger) = NewScreen();
        transport.OnWrite = report => {
            if (report[1] == 0x0E) {
                throw new InvalidOperationException("simulated bug");
            }
        };

        handoff.OfferFrame(Jpeg(10));

        InvalidOperationException thrown = Assert.Throws<InvalidOperationException>(controller.ApplyPending);
        Assert.Equal("simulated bug", thrown.Message);
        Assert.DoesNotContain(logger.Messages, m => m.Contains("could not be sent", StringComparison.Ordinal));
    }

    [Fact]
    public void ACoolerWithAHandoff_PollsItsStatusAtMostEveryHalfSecond() {
        var (controller, transport, clock, _, _) = NewScreen();
        transport.ReplyFor = _ => CoolerHandshakeReply(1200, 2700, 1, 31, 5);

        controller.PollRpm();
        controller.PollRpm();
        Assert.Single(transport.Writes);

        clock.Advance(TimeSpan.FromMilliseconds(500));
        controller.PollRpm();
        Assert.Equal(2, transport.Writes.Count);

        clock.Advance(TimeSpan.FromSeconds(-5));
        controller.PollRpm();
        Assert.Equal(3, transport.Writes.Count);
        Assert.Equal(31.5f, controller.GetTemperature(0));
    }

    [Fact]
    public void FramesAtThirtyASecond_AreAllSent_WhileTheStatusIsPolledAtMostEveryHalfSecond_AndTheDutiesKeepTheirSchedule() {
        var (controller, transport, clock, handoff, _) = NewScreen();
        transport.ReplyFor = _ => CoolerHandshakeReply(1200, 2700, 1, 31, 5);
        byte[] handshake = Galahad2Protocol.EncodeHandshakeRequest();
        byte[] pump = Galahad2Protocol.EncodeFollowMotherboardPump();
        byte[] fanAt40 = Galahad2Protocol.EncodeSetFan(VisionProductId, motherboardSync: false, dutyPercent: 40);
        byte[] fanAt60 = Galahad2Protocol.EncodeSetFan(VisionProductId, motherboardSync: false, dutyPercent: 60);
        int frames = 0;
        var handshakes = new List<int>();
        var fanWrites = new List<int>();
        var pumpWrites = new List<int>();
        controller.SetTarget(FanChannel, 40);

        // Twenty seconds of a frame every thirtieth of a second, each woken tick as the worker runs it.
        for (int i = 0; i < 600; i++) {
            if (i == 300) {
                controller.SetTarget(FanChannel, 60);
            }

            handoff.OfferFrame(Jpeg(10));
            controller.ApplyPending();
            controller.PollRpm();

            // A duty due on a tick is that tick's first write: a frame never goes ahead of it.
            if (i == 300) {
                Assert.Equal(fanAt60, transport.Writes[0]);
            } else if (i == 451) {
                Assert.Equal(pump, transport.Writes[0]);
            }

            frames += FramePackets(transport).Count;
            handshakes.AddRange(WithoutFrameRequests(transport).Where(w => w.SequenceEqual(handshake)).Select(_ => i));
            fanWrites.AddRange(transport.Writes.Where(w => w.SequenceEqual(fanAt40) || w.SequenceEqual(fanAt60)).Select(_ => i));
            pumpWrites.AddRange(transport.Writes.Where(w => w.SequenceEqual(pump)).Select(_ => i));
            transport.Clear();
            clock.Advance(TimeSpan.FromTicks(TimeSpan.TicksPerSecond / 30));
        }

        Assert.Equal(600, frames);
        Assert.Equal(0, handoff.TakeDroppedFrames());

        // Half a second is fifteen thirtieths, and the sixteenth tick is the first past it.
        Assert.Equal(Enumerable.Range(0, 38).Select(n => n * 16), handshakes);

        // The fan at the start and on the change, at once; the pump's command at the start and on
        // the fifteen-second keepalive, on the first tick past it.
        Assert.Equal(new[] { 0, 300 }, fanWrites);
        Assert.Equal(new[] { 0, 451 }, pumpWrites);
    }

    // ---------- the cooler's answer to a frame ----------

    private static readonly byte[] FrameAnswer = CoolerHandshakeReply(1200, 2700, 1, 31, 5);

    [Fact]
    public void AFrame_IsFollowedByAWaitForItsAnswer_BeforeAnythingElseIsWritten() {
        var (controller, transport, clock, handoff, logger) = NewScreen();
        int writtenWhenAsked = 0;
        transport.Answer = _ => {
            writtenWhenAsked = FramePackets(transport).Count;
            Assert.Equal(Galahad2Protocol.EncodeHandshakeRequest(), transport.Writes[^1]);
            clock.Advance(TimeSpan.FromMilliseconds(12));
            return FrameAnswer;
        };
        handoff.OfferFrame(Jpeg(4200));

        controller.ApplyPending();

        Assert.Equal(5, writtenWhenAsked); // once, after the last packet
        Assert.Equal(new[] { 100 }, transport.AnswerWaits);
        Assert.Null(controller.GetTemperature(0)); // the readings are the poll's

        // Without a frame nothing is waited for, and a second answer is not logged.
        clock.Advance(TimeSpan.FromSeconds(1));
        controller.ApplyPending();
        Assert.Single(transport.AnswerWaits);
        handoff.OfferFrame(Jpeg(10));
        controller.ApplyPending();
        Assert.Equal(2, transport.AnswerWaits.Count);
        Assert.DoesNotContain(logger.Messages, m => m.Contains("answer"));

        clock.Advance(ScreenFrameTally.Interval);
        controller.ApplyPending();
        Assert.Single(logger.Messages, m => m.EndsWith("2 answered after 12.0 ms on average and 12.0 ms at most", StringComparison.Ordinal));
    }

    [Fact]
    public void OtherReports_AreReadPast_WithinTheSameWait() {
        var (controller, transport, clock, handoff, logger) = NewScreen();
        var reports = new Queue<byte[]>(new[] { CommandPacket.Build(0x8B), new byte[] { 0x02, 0x81 }, FrameAnswer });
        transport.Answer = _ => {
            clock.Advance(TimeSpan.FromMilliseconds(30.5));
            return reports.Dequeue();
        };
        handoff.OfferFrame(Jpeg(10));

        controller.ApplyPending();

        Assert.Equal(new[] { 100, 70, 39 }, transport.AnswerWaits);
        Assert.DoesNotContain(logger.Messages, m => m.Contains("answer"));
    }

    // Reports that are not the answer cannot hold the tick: not past the limit, nor, with a clock that
    // stands still, past the report count.
    [Theory]
    [InlineData(40, 3)]
    [InlineData(0, 32)]
    public void AStreamOfOtherReports_EndsTheWait(int millisecondsEach, int reads) {
        var (controller, transport, clock, handoff, logger) = NewScreen();
        transport.Answer = _ => {
            clock.Advance(TimeSpan.FromMilliseconds(millisecondsEach));
            return new byte[] { 0x01, 0x8B };
        };
        handoff.OfferFrame(Jpeg(10));

        controller.ApplyPending();

        Assert.Equal(reads, transport.AnswerWaits.Count);
        Assert.Single(logger.Messages, m => m.StartsWith("G0: the cooler did not answer the status request after a screen frame", StringComparison.Ordinal));
    }

    // A cooler that has never answered a frame may be one that does not: its frames go on, each after its wait.
    [Fact]
    public void ACoolerThatNeverAnswersAFrame_IsSentThemAllTheSame_AndItIsLoggedOnce() {
        var (controller, transport, clock, handoff, logger) = NewScreen();
        transport.Answer = wait => {
            clock.Advance(TimeSpan.FromMilliseconds(wait));
            return null;
        };

        for (int i = 0; i < 5; i++) {
            handoff.OfferFrame(Jpeg(10));
            controller.ApplyPending();
        }

        Assert.Equal(5, FramePackets(transport).Count);
        Assert.Single(logger.Messages, m => m == "G0: the cooler did not answer the status request after a screen frame within 100 ms; frames go on, each after such a wait (logged once until it answers one)");
        Assert.Single(logger.Messages, m => m.Contains("did not answer the status request after a screen frame"));

        clock.Advance(ScreenFrameTally.Interval);
        controller.ApplyPending();
        Assert.Single(logger.Messages, m => m.EndsWith("0 answered after 0.0 ms on average and 0.0 ms at most", StringComparison.Ordinal));
    }

    [Fact]
    public void ACoolerThatStopsAnsweringFrames_IsSentNoneForASecond_ThenAgain() {
        var (controller, transport, clock, handoff, logger) = NewScreen();
        handoff.OfferFrame(Jpeg(10));
        controller.ApplyPending();
        transport.Answer = _ => null;
        handoff.OfferFrame(Jpeg(10));
        controller.ApplyPending();
        Assert.Equal(2, FramePackets(transport).Count);
        Assert.Single(logger.Messages, m => m == "G0: the cooler did not answer the status request after a screen frame within 100 ms, so no frames are sent for 1 s after each one like it (logged once until it answers one, and at most once a minute)");

        // The duties go on meanwhile, and the frame waits.
        controller.SetTarget(FanChannel, 40);
        clock.Advance(Galahad2Controller.UnansweredFramePause - TimeSpan.FromMilliseconds(1));
        handoff.OfferFrame(Jpeg(10));
        controller.ApplyPending();
        Assert.Equal(2, FramePackets(transport).Count);
        Assert.Equal(Galahad2Protocol.EncodeSetFan(VisionProductId, motherboardSync: false, dutyPercent: 40), transport.Writes[^1]);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        controller.ApplyPending();
        Assert.Equal(3, FramePackets(transport).Count);
        Assert.Single(logger.Messages, m => m.Contains("did not answer the status request after a screen frame"));

        transport.Answer = _ => FrameAnswer;
        clock.Advance(Galahad2Controller.UnansweredFramePause);
        handoff.OfferFrame(Jpeg(10));
        controller.ApplyPending();
        Assert.Equal(4, FramePackets(transport).Count);
        Assert.Single(logger.Messages, m => m == "G0: the cooler answers after screen frames again");
    }

    // The clock stepped back between the last packet and the answer: the wait ends there.
    [Fact]
    public void AClockThatStepsBackDuringTheWait_DoesNotHoldTheTick() {
        var (controller, transport, clock, handoff, logger) = NewScreen();
        transport.Answer = _ => {
            clock.Advance(TimeSpan.FromSeconds(-1));
            return new byte[] { 0x01, 0x8B };
        };
        handoff.OfferFrame(Jpeg(10));

        controller.ApplyPending();

        Assert.Single(transport.AnswerWaits);
        Assert.Single(logger.Messages, m => m.Contains("did not answer the status request after a screen frame"));
    }

    // The transport has faulted its handle and reopens it itself: the duties and the poll go on.
    [Fact]
    public void AnAnswerThatCannotBeRead_IsLogged_AndCostsNothingElse() {
        var (controller, transport, clock, handoff, logger) = NewScreen();
        transport.FailReads = true;
        handoff.OfferFrame(Jpeg(10));

        controller.ApplyPending();

        Assert.Single(FramePackets(transport));
        Assert.Single(logger.Faults, m => m == "G0: the status after a screen frame could not be asked for or read (logged once until it is): simulated device read failure; " + FramesSoFar(1, 1, 1));

        // Failing again is not logged again; failing after one that was read is.
        for (int i = 0; i < 3; i++) {
            AnswerStatus(controller, transport, clock);
            transport.FailReads = i != 1;
            handoff.OfferFrame(Jpeg(10));
            controller.ApplyPending();
            Assert.Equal(i == 2 ? 2 : 1, logger.Messages.Count(m => m.Contains("could not be asked for or read")));
        }

        Assert.Equal(4, FramePackets(transport).Count);

        // Two since the failure before, though that one was not logged: the good frame and this one.
        Assert.EndsWith(FramesSoFar(2, 2, 4), logger.Faults[^1]);

        // Each cost the handle, so it counts as the frame's: the third stops frames.
        AnswerStatus(controller, transport, clock);
        Assert.Equal(1, HeldLines(logger));
    }

    // The frame went out, so the request that fails behind it is not read for; it holds the next frame
    // back until the cooler has answered a status.
    [Fact]
    public void AStatusRequestThatCannotBeWritten_IsLoggedOnce_AndTheFrameCountsAsSent() {
        var (controller, transport, clock, handoff, logger) = NewScreen();
        transport.FailWrite = IsStatusRequest;

        for (int i = 0; i < 2; i++) {
            handoff.OfferFrame(Jpeg(10));
            controller.ApplyPending();
        }

        // The next frame waits for an answered status (CountFrameFault).
        Assert.Single(FramePackets(transport));
        Assert.Empty(transport.AnswerWaits);
        Assert.Single(logger.Messages, m => m.StartsWith("G0: the status after a screen frame could not be asked for or read (logged once until it is): simulated device write failure; ", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Messages, m => m.Contains("a screen frame could not be sent"));

        transport.FailWrite = null;
        clock.Advance(ScreenFrameTally.Interval);
        controller.ApplyPending();
        Assert.Single(logger.Messages, m => m.StartsWith("G0: screen frames in the last minute: 1 sent", StringComparison.Ordinal) && m.Contains(", 0 answered"));
    }

    // The answer has its whole limit however long the request took to write; the tally counts from the frame's end.
    [Fact]
    public void TheWaitForAnAnswer_StartsWhenTheStatusRequestIsWritten() {
        var (controller, transport, clock, handoff, logger) = NewScreen();
        TakeToWriteStatusRequest(transport, clock, TimeSpan.FromMilliseconds(100));
        var reports = new Queue<byte[]>(new[] { CommandPacket.Build(0x8B), FrameAnswer, FrameAnswer });
        transport.Answer = _ => {
            clock.Advance(TimeSpan.FromMilliseconds(30));
            return reports.Dequeue();
        };

        // The second is behind a cooler that has answered: a request that takes just the limit is not slow.
        for (int i = 0; i < 2; i++) {
            handoff.OfferFrame(Jpeg(10));
            controller.ApplyPending();
        }

        Assert.Equal(2, FramePackets(transport).Count);
        Assert.Equal(new[] { 100, 70, 100 }, transport.AnswerWaits);
        handoff.OfferFrame(Jpeg(10));
        transport.Answer = null;
        controller.ApplyPending();
        Assert.Equal(3, FramePackets(transport).Count); // no pause
        Assert.DoesNotContain(logger.Messages, m => m.Contains("status request"));

        clock.Advance(ScreenFrameTally.Interval);
        controller.ApplyPending();
        Assert.Single(logger.Messages, m => m.EndsWith("3 answered after 130.0 ms on average and 160.0 ms at most", StringComparison.Ordinal));
    }

    [Fact]
    public void AStatusRequestSlowToWrite_StopsFramesForASecond_ThoughItIsAnswered_LoggedAtMostOnceAMinute() {
        const string Slow = "G0: the status request after a screen frame took longer than 100 ms to write (101 ms), so no frames are sent for 1 s after each one like it (logged at most once a minute)";
        var (controller, transport, clock, handoff, logger) = NewScreen();
        TakeToWriteStatusRequest(transport, clock, TimeSpan.FromMilliseconds(101));

        handoff.OfferFrame(Jpeg(10));
        controller.ApplyPending();
        Assert.Single(FramePackets(transport));

        Assert.Single(logger.Messages, m => m == Slow);
        clock.Advance(Galahad2Controller.UnansweredFramePause - TimeSpan.FromMilliseconds(1));
        handoff.OfferFrame(Jpeg(10));
        controller.ApplyPending();
        Assert.Single(FramePackets(transport));

        // Slow again after the pause: paused again, and not logged again until a minute has passed.
        clock.Advance(TimeSpan.FromMilliseconds(1));
        controller.ApplyPending();
        Assert.Equal(2, FramePackets(transport).Count);
        handoff.OfferFrame(Jpeg(10));
        controller.ApplyPending();
        Assert.Equal(2, FramePackets(transport).Count);
        Assert.Single(logger.Messages, m => m == Slow);

        clock.Advance(TimeSpan.FromMinutes(1));
        handoff.OfferFrame(Jpeg(10));
        controller.ApplyPending();
        Assert.Equal(3, FramePackets(transport).Count);
        Assert.Equal(2, logger.Messages.Count(m => m == Slow));
        Assert.DoesNotContain(logger.Messages, m => m.Contains("did not answer"));
    }

    // A clock that steps back while the request is written says nothing about how long it took.
    [Fact]
    public void AClockThatStepsBackWhileTheStatusRequestIsWritten_StopsNoFrames() {
        var (controller, transport, clock, handoff, logger) = NewScreen();
        TakeToWriteStatusRequest(transport, clock, TimeSpan.FromSeconds(-1));

        for (int i = 0; i < 3; i++) {
            handoff.OfferFrame(Jpeg(10));
            controller.ApplyPending();
        }

        Assert.Equal(3, FramePackets(transport).Count);
        Assert.Equal(new[] { 100, 100, 100 }, transport.AnswerWaits);
        Assert.DoesNotContain(logger.Messages, m => m.Contains("status request"));
    }

    private static bool IsStatusRequest(byte[] report) => report[0] == 0x01 && report[1] == 0x81;

    private static void TakeToWriteStatusRequest(FakeDeviceTransport transport, FakeClock clock, TimeSpan time)
        => transport.OnWrite = report => {
            if (IsStatusRequest(report)) {
                clock.Advance(time);
            }
        };

    // The log is the evidence when a cooler hangs, so one that answers now and then must not fill it.
    [Fact]
    public void ACoolerThatAnswersEverySecondFrame_IsLoggedAtMostOnceAMinute() {
        var (controller, transport, clock, handoff, logger) = NewScreen();
        int asked = 0;
        transport.Answer = _ => asked++ % 2 == 0 ? FrameAnswer : null;

        for (int tick = 0; tick < 5 * 60 * 30; tick++) {
            handoff.OfferFrame(Jpeg(10));
            controller.ApplyPending();
            clock.Advance(TimeSpan.FromTicks(TimeSpan.TicksPerSecond / 30));
        }

        Assert.InRange(asked, 500, 700); // two frames a second or so: the pause holds back the rest
        Assert.InRange(logger.Messages.Count(m => m.Contains("did not answer the status request after a screen frame")), 4, 5);
        Assert.InRange(logger.Messages.Count(m => m.Contains("answers after screen frames again")), 4, 5);
    }

    // Frame times from one second on at framesPerSecond, each early or late by up to 16 ms - a
    // Windows timer tick and more, as the collector's writes reach the plugin: alternately 16 ms early
    // and late, or spread over -16..+16 ms; never before the frame ahead of it.
    private static List<TimeSpan> JitteredFrames(int framesPerSecond, bool alternating) {
        var times = new List<TimeSpan>();
        for (int i = 0; i < 600; i++) {
            int jitterMs = alternating ? (i % 2 == 0 ? -16 : 16) : ((i * 13) % 33) - 16;
            var at = TimeSpan.FromTicks(TimeSpan.TicksPerSecond + (i * TimeSpan.TicksPerSecond / framesPerSecond) + (jitterMs * TimeSpan.TicksPerMillisecond));
            times.Add(times.Count == 0 || at > times[^1] ? at : times[^1]);
        }

        return times;
    }

    // Each frame offered at its time and its woken tick run as the worker runs it: the frames sent,
    // the ticks the status was asked for on, and the frames dropped unsent.
    private static (int Sent, List<TimeSpan> Handshakes, int Dropped) RunFrames(List<TimeSpan> times) {
        var (controller, transport, clock, handoff, _) = NewScreen();
        transport.ReplyFor = _ => CoolerHandshakeReply(1200, 2700, 1, 31, 5);
        byte[] handshake = Galahad2Protocol.EncodeHandshakeRequest();
        DateTime start = clock.UtcNow;
        TimeSpan now = TimeSpan.Zero;
        int sent = 0;
        var handshakes = new List<TimeSpan>();
        foreach (TimeSpan at in times) {
            clock.Advance(at - now);
            now = at;
            handoff.OfferFrame(Jpeg(10));
            controller.ApplyPending();
            controller.PollRpm();
            sent += FramePackets(transport).Count;
            handshakes.AddRange(WithoutFrameRequests(transport).Where(w => w.SequenceEqual(handshake)).Select(_ => clock.UtcNow - start));
            transport.Clear();
        }

        return (sent, handshakes, handoff.TakeDroppedFrames());
    }

    [Theory]
    [InlineData(24, false)]
    [InlineData(30, false)]
    [InlineData(24, true)]
    [InlineData(30, true)]
    public void AJitteredStreamOfUpToThirtyFramesASecond_IsSentWhole_WhileTheStatusIsPolledAtMostEveryHalfSecond(int framesPerSecond, bool alternating) {
        var (sent, handshakes, dropped) = RunFrames(JitteredFrames(framesPerSecond, alternating));

        Assert.Equal(600, sent);
        Assert.Equal(0, dropped);
        Assert.All(handshakes.Zip(handshakes.Skip(1), (earlier, later) => later - earlier), gap => Assert.True(gap >= TimeSpan.FromMilliseconds(500)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SixtyFramesASecond_AreHeldToThirty_TheNewestWaiting(bool alternating) {
        var (sent, _, dropped) = RunFrames(JitteredFrames(60, alternating));

        // Ten seconds at thirty a second, and the bucket's three at the start; every other frame was
        // replaced by a newer one before a token came.
        Assert.InRange(sent, 300, 303);
        Assert.InRange(sent + dropped, 599, 600);
    }

    [Fact]
    public void OnceAMinuteWhileFramesAreSent_OneLineSaysWhatTheyCost() {
        var (controller, transport, clock, handoff, logger) = NewScreen();
        transport.OnWrite = report => {
            if (report[1] == 0x0E) {
                clock.Advance(TimeSpan.FromMilliseconds(5));
            }
        };

        // A frame of two packets each second, and one replaced before it could be sent.
        for (int second = 0; second < 60; second++) {
            handoff.OfferFrame(Jpeg(2000));
            if (second == 10) {
                handoff.OfferFrame(Jpeg(2000));
            }

            controller.ApplyPending();
            Assert.DoesNotContain(logger.Messages, m => m.Contains("in the last minute"));
            clock.Advance(TimeSpan.FromSeconds(1) - TimeSpan.FromMilliseconds(10));
        }

        controller.ApplyPending();

        Assert.Single(
            logger.Messages,
            m => m == "G0: screen frames in the last minute: 60 sent, 1 dropped before sending (replaced by a newer one or expired), 10.0 ms average and 10.0 ms longest to write one, 2000 bytes average, 60 answered after 0.0 ms on average and 0.0 ms at most");

        // Nothing more is sent, so nothing more is logged.
        clock.Advance(TimeSpan.FromMinutes(5));
        controller.ApplyPending();
        Assert.Single(logger.Messages, m => m.Contains("in the last minute"));
    }
#if ENABLE_LIGHTING

    // ---------- the screen ring, through OpenRGB ----------

    private static Galahad2RingLook Effect(int speed) => new Galahad2RingLook(Galahad2RingMode.Breathing, speed, 4, 0, new[] { new RgbColor(9, 8, 7) });

    private static List<byte[]> RingWrites(FakeDeviceTransport transport)
        => transport.Writes.Where(w => (w[0] == 0x02 && w[1] == 0x14) || (w[0] == 0x01 && w[1] == 0x83)).ToList();

    [Fact]
    public void ADirectLook_IsSentAfterTheFrame_AtMostTenTimesASecond_TheNewestWinning() {
        var (controller, transport, clock, handoff, _) = NewScreen();
        handoff.OfferFrame(Jpeg(10));
        handoff.OfferLook(Galahad2RingLook.DirectOf(new RgbColor(1, 0, 0)));
        controller.ApplyPending();

        Assert.Equal(0x0E, transport.Writes[1][1]);
        Assert.Equal(Galahad2RingEncoder.Encode(Galahad2RingLook.DirectOf(new RgbColor(1, 0, 0))), WithoutFrameRequests(transport).Skip(2).ToList());

        transport.Clear();
        handoff.OfferLook(Galahad2RingLook.DirectOf(new RgbColor(2, 0, 0)));
        Galahad2RingLook newest = Galahad2RingLook.DirectOf(new RgbColor(3, 0, 0));
        handoff.OfferLook(newest);
        clock.Advance(TimeSpan.FromMilliseconds(99));
        controller.ApplyPending();
        Assert.Empty(RingWrites(transport));

        clock.Advance(TimeSpan.FromMilliseconds(1));
        controller.ApplyPending();
        Assert.Equal(Galahad2RingEncoder.Encode(newest), RingWrites(transport));
        Assert.Null(handoff.PeekLook());
    }

    [Fact]
    public void AnEffect_IsSentAsOne0x83_AtLeastASecondAfterTheLast_ButADirectLookNeedNotWaitForIt() {
        var (controller, transport, clock, handoff, _) = NewScreen();
        handoff.OfferLook(Effect(1));
        controller.ApplyPending();
        Assert.Single(RingWrites(transport));
        transport.Clear();

        handoff.OfferLook(Effect(2));
        clock.Advance(TimeSpan.FromMilliseconds(999));
        controller.ApplyPending();
        Assert.Empty(RingWrites(transport));

        clock.Advance(TimeSpan.FromMilliseconds(1));
        controller.ApplyPending();
        Assert.Equal(Galahad2RingEncoder.Encode(Effect(2)), RingWrites(transport));

        transport.Clear();
        handoff.OfferLook(Galahad2RingLook.DirectOf(new RgbColor(5, 5, 5)));
        controller.ApplyPending();
        Assert.Single(RingWrites(transport));
    }

    [Fact]
    public void ALook_WaitsWhileTheCoolerIsOffTheBus() {
        var (controller, transport, _, handoff, _) = NewScreen();
        transport.IsFaulted = true;
        handoff.OfferLook(Effect(1));

        controller.ApplyPending();
        Assert.Empty(RingWrites(transport));

        transport.IsFaulted = false;
        controller.ApplyPending();
        Assert.Single(RingWrites(transport));
    }

    [Fact]
    public void ALookThatCannotBeWritten_CostsOnlyThatLook_AndIsLoggedOnceUntilOneIsSent() {
        var (controller, transport, clock, handoff, logger) = NewScreen();
        transport.FailWrite = report => report[1] == 0x83;
        handoff.OfferLook(Effect(1));
        controller.ApplyPending();
        clock.Advance(TimeSpan.FromSeconds(1));
        handoff.OfferLook(Effect(2));
        controller.ApplyPending();

        Assert.Single(logger.Messages, m => m == "G0: the screen ring's Breathing look could not be sent (logged once until one is sent): simulated device write failure");
        Assert.Null(handoff.PeekLook());

        transport.FailWrite = null;
        clock.Advance(TimeSpan.FromSeconds(1));
        handoff.OfferLook(Effect(3));
        controller.ApplyPending();
        clock.Advance(TimeSpan.FromSeconds(1));
        handoff.OfferLook(Effect(4));
        controller.ApplyPending();

        Assert.Equal(2, RingWrites(transport).Count);
        Assert.Single(logger.Messages, m => m == "G0: the screen ring's looks are sent again");
    }

    [Fact]
    public void ALookWriteThatFailsWithAnythingButAnIoFault_IsNotSwallowed() {
        var (controller, transport, _, handoff, logger) = NewScreen();
        transport.OnWrite = report => {
            if (report[1] == 0x83) {
                throw new InvalidOperationException("simulated bug");
            }
        };

        handoff.OfferLook(Effect(1));

        InvalidOperationException thrown = Assert.Throws<InvalidOperationException>(controller.ApplyPending);
        Assert.Equal("simulated bug", thrown.Message);
        Assert.DoesNotContain(logger.Messages, m => m.Contains("could not be sent", StringComparison.Ordinal));
    }

    // The L-Connect mode in OpenRGB: the look waiting is forgotten, and the replay the Lighting build
    // registered (which shows L-Connect's look once the handoff holds none) is owed, and run by the
    // next tick's replay step, once per hand-back.
    [Fact]
    public void ARingHandedBackToLConnect_IsReplayedByTheNextTick_OncePerHandBack() {
        var (controller, transport, _, handoff, logger) = NewScreen();
        int replays = 0;
        controller.ReplayOnReconnect(() => {
            replays++;
            return true;
        });
        controller.ApplyPending();
        handoff.OfferLook(Effect(1));
        handoff.HandBackToLConnect();

        controller.ApplyPending();
        Assert.Equal(0, replays);
        Assert.Empty(RingWrites(transport));
        Assert.Single(logger.Messages, m => m == "G0: the screen ring is handed back to L-Connect's look");

        controller.ApplyPending();
        Assert.Equal(1, replays);

        controller.ApplyPending();
        Assert.Equal(1, replays);
    }

    // Any local program can send the L-Connect mode as often as it likes: hand-backs are replayed at
    // most once a second, those in between folded into one, and the log says so once per change of
    // owner, not once per hand-back.
    [Fact]
    public void HandBacks_AreReplayedAtMostOnceASecond_AndLoggedOncePerChangeOfOwner() {
        var (controller, transport, clock, handoff, logger) = NewScreen();
        int replays = 0;
        controller.ReplayOnReconnect(() => {
            replays++;
            return true;
        });
        for (int i = 0; i < 50; i++) {
            handoff.HandBackToLConnect();
            controller.ApplyPending();
        }

        Assert.Equal(1, replays);

        handoff.HandBackToLConnect();
        clock.Advance(TimeSpan.FromMilliseconds(999));
        controller.ApplyPending();
        controller.ApplyPending();
        Assert.Equal(1, replays);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        controller.ApplyPending();
        controller.ApplyPending();
        Assert.Equal(2, replays);
        Assert.Single(logger.Messages, m => m == "G0: the screen ring is handed back to L-Connect's look");

        clock.Advance(TimeSpan.FromSeconds(1));
        handoff.OfferLook(Effect(1));
        controller.ApplyPending();
        Assert.Single(RingWrites(transport));
        clock.Advance(TimeSpan.FromSeconds(1));
        handoff.HandBackToLConnect();
        controller.ApplyPending();
        Assert.Equal(2, logger.Messages.Count(m => m == "G0: the screen ring is handed back to L-Connect's look"));
    }

    // The replay writes the ring's effect again, so a hand-back waits a second after the last effect,
    // as another effect would, and an effect waits a second after a hand-back.
    [Fact]
    public void AHandBack_WaitsASecondAfterTheLastEffect_AndAnEffectASecondAfterAHandBack() {
        var (controller, transport, clock, handoff, _) = NewScreen();
        int replays = 0;
        controller.ReplayOnReconnect(() => {
            replays++;
            return true;
        });
        handoff.OfferLook(Effect(1));
        controller.ApplyPending();
        handoff.HandBackToLConnect();
        clock.Advance(TimeSpan.FromMilliseconds(500));
        controller.ApplyPending();
        controller.ApplyPending();
        Assert.Equal(0, replays);
        Assert.True(handoff.TakeHandBack());

        handoff.HandBackToLConnect();
        clock.Advance(TimeSpan.FromMilliseconds(500));
        controller.ApplyPending();
        controller.ApplyPending();
        Assert.Equal(1, replays);

        transport.Clear();
        handoff.OfferLook(Effect(2));
        clock.Advance(TimeSpan.FromMilliseconds(999));
        controller.ApplyPending();
        Assert.Empty(RingWrites(transport));
        clock.Advance(TimeSpan.FromMilliseconds(1));
        controller.ApplyPending();
        Assert.Single(RingWrites(transport));
    }
#endif
    // The HydroShift LCD RGB's fan duty is rescaled as L-Connect rescales it; its pump is not.
    [Fact]
    public void ApplyPending_OnAHydroShiftLcdRgb_WritesTheRescaledFanDuty() {
        var (controller, transport) = NewCooler(0x7399);
        controller.SetTarget(FanChannel, 100);
        controller.SetTarget(PumpChannel, 100);

        controller.ApplyPending();

        Assert.Equal(Galahad2Protocol.EncodeSetFan(0x7399, motherboardSync: false, dutyPercent: 100), transport.Writes[0]);
        Assert.Equal(95, transport.Writes[0][7]);
        Assert.Equal(100, transport.Writes[1][7]);
    }

    // Readings refreshed by every answered poll stay current however long the cooler runs; the
    // thirty-poll lifetime only ever lets go of a reading that has stopped coming.
    [Fact]
    public void ReadingsRefreshedEverySecond_StayCurrentPastTheirLifetime() {
        var transport = new FakeDeviceTransport();
        var clock = new FakeClock();
        var controller = new Galahad2Controller(0, transport, VisionProductId, clock, new FakeLogger());

        for (int second = 0; second < 90; second++) {
            transport.ReadReplies.Enqueue(CoolerHandshakeReply(1200, 2800, 1, 30, 5));
            controller.PollRpm();
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(1200f, controller.GetRpm(FanChannel));
        Assert.Equal(2800f, controller.GetRpm(PumpChannel));
        Assert.Equal(30.5f, controller.GetTemperature(0));
    }

    // A cooler that keeps sending reports but never answers the handshake does not fail a poll, so
    // the failed-poll count never forgets its readings; they lapse after thirty polls without one
    // (or sooner, once the cooler has been silent for fifteen seconds),
    // so a curve on the coolant never follows a frozen value, and come back with the next answer.
    [Fact]
    public void ReadingsNotRefreshedForThirtyPolls_ReadNothing_UntilTheCoolerAnswersAgain() {
        var transport = new FakeDeviceTransport();
        var clock = new FakeClock();
        var controller = new Galahad2Controller(0, transport, VisionProductId, clock, new FakeLogger());
        transport.ReadReplies.Enqueue(CoolerHandshakeReply(1200, 2800, 1, 30, 5));
        controller.PollRpm();
        transport.ReplyFor = _ => CommandPacket.Build(0x8B, 0x00, 0x32);

        for (int poll = 0; poll < 30; poll++) {
            clock.Advance(TimeSpan.FromMilliseconds(400));
            controller.PollRpm();
        }

        Assert.Equal(30.5f, controller.GetTemperature(0)); // thirty polls old: still shown
        clock.Advance(TimeSpan.FromMilliseconds(400));
        controller.PollRpm();
        Assert.Null(controller.GetRpm(FanChannel));
        Assert.Null(controller.GetRpm(PumpChannel));
        Assert.Null(controller.GetTemperature(0));

        transport.ReplyFor = null;
        transport.ReadReplies.Enqueue(CoolerHandshakeReply(1300, 2900, 1, 31, 0));
        controller.PollRpm();
        Assert.Equal(1300f, controller.GetRpm(FanChannel));
        Assert.Equal(31f, controller.GetTemperature(0));
    }

    // A reading ages by polls, not by the clock: a sleep makes no polls, so the readings from before it
    // are still shown through the reopen after the wake, as they always were.
    [Fact]
    public void ReadingsAreNotAgedByTimeWithoutPolls_SoASleepKeepsThem() {
        var transport = new FakeDeviceTransport();
        var clock = new FakeClock();
        var controller = new Galahad2Controller(0, transport, VisionProductId, clock, new FakeLogger());
        transport.ReadReplies.Enqueue(CoolerHandshakeReply(1200, 2800, 1, 30, 5));
        controller.PollRpm();

        clock.Advance(TimeSpan.FromHours(8));

        Assert.Equal(1200f, controller.GetRpm(FanChannel));
        Assert.Equal(30.5f, controller.GetTemperature(0));
    }

    // ---------- a cooler that does not answer ----------

    private static readonly DeviceCondition Hung = new DeviceCondition(DeviceHealth.NotAnswering, 16, DeviceFaultReason.WriteTimeout);

    [Fact]
    public void WhenTheTransportSaysTheCoolerDoesNotAnswer_ItsReadingsGoAtOnce_AndComeBackWithIt() {
        var (controller, transport, clock, _, logger) = NewScreen();
        transport.ReadReplies.Enqueue(CoolerHandshakeReply(1200, 2800, 1, 30, 5));
        controller.PollRpm();
        Assert.Same(DeviceCondition.Ok, controller.Condition);
        Assert.Equal(30.5f, controller.GetTemperature(0));

        transport.FailWrites = true;
        transport.Condition = new DeviceCondition(DeviceHealth.Recovering, 14, DeviceFaultReason.WriteTimeout);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Throws<System.IO.IOException>(() => controller.PollRpm());
        Assert.Equal(30.5f, controller.GetTemperature(0)); // a wake takes this long

        transport.Condition = Hung;
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Throws<System.IO.IOException>(() => controller.PollRpm());
        Assert.Null(controller.GetTemperature(0));
        Assert.Null(controller.GetRpm(FanChannel));
        Assert.Null(controller.GetRpm(PumpChannel));
        Assert.Same(Hung, controller.Condition);

        transport.FailWrites = false;
        transport.Condition = DeviceCondition.Ok;
        clock.Advance(TimeSpan.FromSeconds(1));
        transport.ReadReplies.Enqueue(CoolerHandshakeReply(1300, 2900, 1, 31, 0));
        Assert.Equal(PollOutcome.Polled, controller.PollRpm());
        Assert.Equal(31f, controller.GetTemperature(0));
        Assert.Same(DeviceCondition.Ok, controller.Condition);
        Assert.Equal(
            new[] {
                "G0: the cooler is not answering (WriteTimeout), for 16 s now, so its readings are cleared and no screen frames are sent until it answers; last frame: none",
                "G0: the cooler answers again",
            },
            logger.Faults);
    }

    [Fact]
    public void ACoolerThatAnswersForAMomentNowAndThen_IsLoggedOnce_UntilItIsWell() {
        var (controller, transport, clock, _, logger) = NewScreen();
        transport.ReplyFor = _ => CoolerHandshakeReply(1200, 2800, 1, 30, 5);
        for (int i = 0; i < 10; i++) {
            transport.Condition = i % 2 == 0 ? Hung : new DeviceCondition(DeviceHealth.Recovering, 20, DeviceFaultReason.WriteTimeout);
            clock.Advance(TimeSpan.FromSeconds(1));
            controller.PollRpm();
            Assert.Equal(i % 2 == 0, controller.GetTemperature(0) is null);
        }

        Assert.Single(logger.Faults);
        transport.Condition = DeviceCondition.Ok;
        controller.PollRpm();
        Assert.Equal(2, logger.Faults.Count);
    }

    [Fact]
    public void AFrameForACoolerThatDoesNotAnswer_IsDropped_AndWakesNothing() {
        var (controller, transport, clock, handoff, logger) = NewScreen();
        transport.ReplyFor = _ => CoolerHandshakeReply(1200, 2800, 1, 30, 5);
        int wakes = 0;
        handoff.WakeWith(() => wakes++);
        transport.OnWrite = report => clock.Advance(TimeSpan.FromMilliseconds(report[1] == 0x0E ? 4 : 0));
        handoff.OfferFrame(Jpeg(2000));
        controller.ApplyPending();
        controller.PollRpm();
        transport.Clear();
        Assert.Equal(1, wakes);

        transport.Condition = new DeviceCondition(DeviceHealth.Missing, 20, DeviceFaultReason.NotFound);
        clock.Advance(TimeSpan.FromSeconds(3));
        controller.PollRpm();
        for (int i = 0; i < 24; i++) {
            handoff.OfferFrame(Jpeg(10));
            controller.ApplyPending();
            controller.PollRpm();
        }

        Assert.Empty(FramePackets(transport));
        Assert.Equal(1, wakes);
        Assert.Equal(24, handoff.TakeDroppedFrames());
        Assert.Equal(
            "G0: the cooler is not connected (NotFound), for 20 s now, so its readings are cleared and no screen frames are sent until it answers; last frame: 2000 bytes, 8 ms to write, 3 s ago",
            Assert.Single(logger.Faults));

        transport.Condition = DeviceCondition.Ok;
        controller.PollRpm();
        handoff.OfferFrame(Jpeg(10));
        controller.ApplyPending();
        Assert.Single(FramePackets(transport));
        Assert.Equal(2, wakes);
    }

    // Its transfers all succeed, so the transport has no fault to tell of: it is only the answers to
    // the handshake that are missing.
    [Fact]
    public void ACoolerThatTakesTheHandshakeButNeverAnswersIt_IsNotAnsweringAfterFifteenSeconds() {
        var (controller, transport, clock, _, _) = NewScreen();
        transport.ReadReplies.Enqueue(CoolerHandshakeReply(1200, 2800, 1, 30, 5));
        controller.PollRpm();
        transport.ReplyFor = _ => CommandPacket.Build(0x8B, 0x00, 0x32);

        for (int second = 0; second < 15; second++) {
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(PollOutcome.Skipped, controller.PollRpm());
            Assert.Equal(DeviceHealth.Recovering, controller.Condition.Health);
        }

        Assert.Equal(30.5f, controller.GetTemperature(0));
        clock.Advance(TimeSpan.FromSeconds(1));
        controller.PollRpm();
        Assert.Equal(DeviceHealth.NotAnswering, controller.Condition.Health);
        Assert.Equal(DeviceFaultReason.NoReply, controller.Condition.Reason);
        Assert.Equal(15, controller.Condition.Seconds);
        Assert.Null(controller.GetTemperature(0));
    }

    [Fact]
    public void AnUnansweredHandshakeBeforeASleepOrAClockCorrection_DoesNotCountAgainstTheCoolerAfterIt() {
        var (controller, transport, clock, _, _) = NewScreen();
        transport.ReplyFor = _ => CommandPacket.Build(0x8B, 0x00, 0x32);
        controller.PollRpm();

        clock.Advance(TimeSpan.FromHours(8));
        controller.PollRpm();
        Assert.Equal(DeviceHealth.Recovering, controller.Condition.Health);
        Assert.Equal(0, controller.Condition.Seconds);

        clock.Advance(TimeSpan.FromMilliseconds(400)); // the next poll is not due yet
        controller.PollRpm();
        clock.Advance(TimeSpan.FromSeconds(-0.8));
        controller.PollRpm();
        Assert.Equal(0, controller.Condition.Seconds);
    }

    // ---------- log volume (operational-awareness.md, "Log Volume") ----------

    // A cooler that answers every handshake and acknowledges everything else: the Trinity's reply
    // carries the two speeds, an LCD cooler's the coolant temperature too.
    private static (Galahad2Controller controller, FakeDeviceTransport transport, FakeClock clock, FakeLogger log) NewAnsweringCooler(int productId) {
        var transport = new FakeDeviceTransport();
        byte[] handshake = productId == TrinityProductId ? HandshakeReply(1200, 2500) : CoolerHandshakeReply(1200, 2500, 1, 31, 5);
        transport.ReplyFor = written => written[1] == 0x81 ? handshake : CommandPacket.Build(written[1], 0x00);
        var clock = new FakeClock();
        var log = new FakeLogger();
        return (new Galahad2Controller(0, transport, productId, clock, log), transport, clock, log);
    }

    // FanControl refreshing again and again builds the cooler again each time: the first speeds of
    // its first three builds in an hour are logged, a fourth's go out without a line, and a logged
    // reconnect of that build logs them again.
    [Fact]
    public void AFourthBuildInAnHour_SendsItsFirstSpeedsWithoutALine_UntilALoggedReconnect() {
        var (_, transport, clock, log) = NewAnsweringCooler(TrinityProductId);
        var budgets = new LogBudgets();
        Galahad2Controller? built = null;
        for (int build = 0; build < 4; build++) {
            built = new Galahad2Controller(0, transport, TrinityProductId, clock, log, budgets);
            built.SetTarget(0, 50);
            built.ApplyPending();
            clock.Advance(TimeSpan.FromSeconds(30));
        }

        Assert.Equal(3, log.Messages.Count(m => m.StartsWith("Set G0:", StringComparison.Ordinal)));
        clock.Advance(TimeSpan.FromHours(1));
        transport.Generation = 1;
        built!.ApplyPending();
        Assert.Equal(4, log.Messages.Count(m => m.StartsWith("Set G0:", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(TrinityProductId)]
    [InlineData(VisionProductId)]
    [InlineData(0x7398)] // a HydroShift LCD
    public void LogVolume_ADayOfSteadyRunning_WithTheDutiesMovingAndTheRefreshResending_WritesNothing(int productId) {
        var (controller, transport, clock, log) = NewAnsweringCooler(productId);
        using var loop = new ControllerLoop(0, controller, log, 1000, clock);
        controller.SetTarget(FanChannel, 50);
        controller.SetTarget(PumpChannel, 70);
        loop.Tick();
        int startup = log.Messages.Count;

        LongRun.Run(loop, clock, LongRun.Day, tick => {
            if (LongRun.MovingDuty(tick) is int duty) {
                controller.SetTarget(FanChannel, duty);
                controller.SetTarget(PumpChannel, 100 - duty);
            }
        });

        LongRun.AssertLines(Array.Empty<string>(), LongRun.Since(log, startup));
        Assert.True(transport.Writes.Count(w => w[1] != 0x81) >= LongRun.Day / 15);
    }

    [Theory]
    [InlineData(TrinityProductId)]
    [InlineData(VisionProductId)]
    public void LogVolume_AnHourLongOutage_AndItsRecovery_WriteTheFailuresOnce_ThenTheReconnect(int productId) {
        var (controller, transport, clock, log) = NewAnsweringCooler(productId);
        using var loop = new ControllerLoop(0, controller, log, 1000, clock);
        controller.SetTarget(FanChannel, 50);
        loop.Tick();
        int startup = log.Messages.Count;

        transport.FailWrites = true;
        transport.FailReads = true;
        transport.IsFaulted = true;
        transport.Generation = 1;
        LongRun.Run(loop, clock, LongRun.Hour, tick => controller.SetTarget(FanChannel, LongRun.MovingDuty(tick) ?? 50));
        transport.FailWrites = false;
        transport.FailReads = false;
        transport.IsFaulted = false;
        LongRun.Run(loop, clock, LongRun.Hour);

        var expected = new List<string> {
            "apply err C0: simulated device write failure",
            "poll err C0: simulated device write failure",
            "G0: the cooler is not answering (NoReply), for 15 s now, so its readings are cleared and no screen frames are sent until it answers; last frame: none",
            "G0 reconnected: setup replayed (transport generation 1)",
        };
        if (productId == VisionProductId) {
            expected.Add("Set G0:pump to follow the motherboard's PWM header");
        }

        expected.Add("Set G0:fan = 50%");
        expected.Add("G0: the cooler answers again");
        expected.Add("apply C0 recovered after 3587 failed tick(s)");
        expected.Add("poll C0 recovered after 3600 failed tick(s)");
        LongRun.AssertLines(expected, LongRun.Since(log, startup));
    }

    // A cooler that goes down one tick in ten, all day: its first three runs are logged in full, the
    // reconnect and its speed included, then one line an hour. The LCD coolers are driven by the
    // same controller and logged the same way.
    [Theory]
    [InlineData(TrinityProductId)]
    [InlineData(VisionProductId)]
    [InlineData(Galahad2Protocol.HydroShiftLcdProductId)]
    public void LogVolume_ACoolerThatFaultsSoonAfterEachReconnect_AllDay_LogsThreeRunsInFull_ThenOneLineAnHour(int productId) {
        var (controller, transport, clock, log) = NewAnsweringCooler(productId);
        using var loop = new ControllerLoop(0, controller, log, 1000, clock);
        controller.SetTarget(FanChannel, 50);
        loop.Tick();
        int startup = log.Messages.Count;

        LongRun.RunFlappingDay(loop, clock, LongRun.Flaps(transport));

        var firstRuns = new List<string>();
        for (int generation = 1; generation <= 3; generation++) {
            string g = generation.ToString(System.Globalization.CultureInfo.InvariantCulture);
            firstRuns.Add("poll err C0: simulated device write failure");
            firstRuns.Add("G0 reconnected: setup replayed (transport generation " + g + ")");
            if (productId == VisionProductId) {
                firstRuns.Add("Set G0:pump to follow the motherboard's PWM header");
            }

            firstRuns.Add("Set G0:fan = 50%");
            firstRuns.Add("poll C0 recovered after 1 failed tick(s)");
        }
        LongRun.AssertLines(LongRun.FlappingDayLines(firstRuns, "poll: simulated device write failure"), LongRun.Since(log, startup));
    }

    // A cooler that misses its handshake one poll in ten, all day: its first three runs of missed
    // handshakes are logged when they start and end, then one line an hour sums them up.
    [Fact]
    public void LogVolume_ACoolerThatMissesItsHandshakeOnAndOff_AllDay_LogsThreeRunsInFull_ThenOneLineAnHour() {
        var (controller, transport, clock, log) = NewAnsweringCooler(TrinityProductId);
        using var loop = new ControllerLoop(0, controller, log, 1000, clock);
        loop.Tick();
        int startup = log.Messages.Count;
        Func<byte[], byte[]>? answers = transport.ReplyFor;

        LongRun.RunFlappingDay(loop, clock, down => transport.ReplyFor = down ? _ => CommandPacket.Build(0x8B, 0x00, 0x32) : answers);

        string Summary(int runs) => string.Format(
            System.Globalization.CultureInfo.InvariantCulture,
            "G0 is failing on and off: {0} more failure(s) and {0} recovery(ies) in the last hour, the last handshake: the cooler did not answer",
            runs);
        var expected = new List<string>();
        for (int run = 0; run < 3; run++) {
            expected.Add("G0: the cooler did not answer the handshake (32 report(s) read, the last echoing command 0x8B); RPM left as it was (logged once until it does)");
            expected.Add("G0: the cooler answers the handshake again");
        }

        // The same hours as a controller's own failures (LongRun.FlappingDayLines), from the fourth run.
        expected.AddRange(Enumerable.Repeat(Summary(360), 23));
        expected.Add(Summary(357));
        LongRun.AssertLines(expected, LongRun.Since(log, startup));
    }

    // A cooler whose fan reads 50000 rpm one handshake in ten, all day: the reading is ignored every
    // time, while the log has the first three runs of it, then one line an hour.
    [Fact]
    public void LogVolume_ACoolerWhoseFanReadsGarbageOnAndOff_AllDay_LogsThreeRunsInFull_ThenOneLineAnHour() {
        var (controller, transport, clock, log) = NewAnsweringCooler(TrinityProductId);
        using var loop = new ControllerLoop(0, controller, log, 1000, clock);
        loop.Tick();
        int startup = log.Messages.Count;
        Func<byte[], byte[]>? answers = transport.ReplyFor;
        Func<byte[], byte[]> garbage = written => written[1] == 0x81 ? HandshakeReply(50000, 2500) : answers!(written);

        LongRun.RunFlappingDay(loop, clock, down => transport.ReplyFor = down ? garbage : answers);

        var firstRuns = new List<string>();
        for (int run = 0; run < 3; run++) {
            firstRuns.Add("G0:0 implausible rpm 50000 ignored, keeping 1200");
            firstRuns.Add("G0:0 rpm recovered (1200)");
        }

        LongRun.AssertLines(LongRun.RunLogDayLines(firstRuns, "G0", "rpm 0: implausible rpm 50000"), LongRun.Since(log, startup));
    }

    // A device that comes back a fourth time inside an hour is set up and sent its speeds again as
    // before, but neither the reconnect nor the speeds are logged: the loop sums up a device that
    // keeps coming back. One that comes back once fewer than three are in the hour before is logged again.
    [Fact]
    public void TheFourthReconnectInAnHour_IsReplayedButNotLogged_AndOneOnceFewerThanThreeAreInTheHourBefore_IsLoggedAgain() {
        var (controller, transport, clock, log) = NewAnsweringCooler(0x7371);
        controller.SetTarget(0, 50);
        controller.ApplyPending();
        for (int generation = 1; generation <= 3; generation++) {
            clock.Advance(TimeSpan.FromMinutes(1));
            transport.Generation = generation;
            controller.ApplyPending();
            Assert.Contains("G0 reconnected: setup replayed (transport generation " + generation.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")", log.Messages);
        }

        int lines = log.Messages.Count;
        int sent = transport.Writes.Count + transport.Features.Count;

        clock.Advance(TimeSpan.FromMinutes(50));
        transport.Generation = 4;
        controller.ApplyPending();
        Assert.Equal(lines, log.Messages.Count);
        Assert.True(transport.Writes.Count + transport.Features.Count > sent, "the setup and the speed went out again");

        clock.Advance(TimeSpan.FromHours(1));
        transport.Generation = 5;
        controller.ApplyPending();
        Assert.Contains("G0 reconnected: setup replayed (transport generation 5)", log.Messages);
    }

    // A reconnect that is not logged re-sends the speeds it had quietly, but a channel that had no
    // speed then has nothing re-sent: the first speed FanControl gives it later is its first, and logged.
    // A speed of 0% is a speed like any other: it is re-sent quietly, not logged again.
    [Theory]
    [InlineData(50)]
    [InlineData(0)]
    public void AChannelWithNoSpeedAtAReconnectThatIsNotLogged_HasItsFirstSpeedLogged(int duty) {
        var (controller, transport, clock, log) = NewAnsweringCooler(0x7371);
        controller.SetTarget(0, duty);
        controller.ApplyPending();
        for (int generation = 1; generation <= 3; generation++) {
            clock.Advance(TimeSpan.FromMinutes(1));
            transport.Generation = generation;
            controller.ApplyPending();
        }

        int lines = log.Messages.Count;
        clock.Advance(TimeSpan.FromMinutes(1));
        transport.Generation = 4;
        controller.ApplyPending();
        Assert.Equal(lines, log.Messages.Count); // the fourth reconnect and the speed it re-sends, 0% as much as any

        controller.SetTarget(1, 70);
        controller.ApplyPending();

        string set = Assert.Single(log.Messages.Skip(lines));
        Assert.StartsWith("Set G0:", set, StringComparison.Ordinal);
        Assert.EndsWith(" = 70%", set, StringComparison.Ordinal);
    }
}
