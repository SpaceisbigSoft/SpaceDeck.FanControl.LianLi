using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Tests.Fakes;
using FanControl.LianLi.Transport;
using Xunit;

namespace FanControl.LianLi.Tests.Devices;

/// <summary>WinUsb.RfSend's and RfRead's failure counts and the cross-wired reset (MasterDevice.ResetTx / ResetRx).</summary>
public sealed class WirelessDonglePairTests {
    private static readonly byte[] Packet = { 0x42 };

    private static bool IsReset(byte[] packet) => packet.Length == 64 && packet[0] == 0x15 && packet.Skip(1).All(b => b == 0);

    [Fact]
    public void Writes_GoToTheirOwnDongle() {
        var transmitter = new FakeWirelessDongle();
        var receiver = new FakeWirelessDongle();
        using var pair = new WirelessDonglePair(transmitter, receiver, 0, new FakeLogger());

        pair.WriteTransmitter(new byte[] { 1 });
        pair.WriteReceiver(new byte[] { 2 });

        Assert.Equal(new byte[] { 1 }, Assert.Single(transmitter.Writes));
        Assert.Equal(new byte[] { 2 }, Assert.Single(receiver.Writes));
    }

    [Fact]
    public void Reads_AndGenerations_ComeFromTheirOwnDongle() {
        var transmitter = new FakeWirelessDongle { Generation = 3, Responder = _ => new byte[] { 7 } };
        var receiver = new FakeWirelessDongle { Generation = 5, Responder = _ => new byte[] { 9 } };
        using var pair = new WirelessDonglePair(transmitter, receiver, 0, new FakeLogger());

        Assert.Equal(new byte[] { 7, 0 }, pair.ReadTransmitter(2));
        Assert.Equal(new byte[] { 9, 0, 0 }, pair.ReadReceiver(3));
        Assert.Equal(3, pair.TransmitterGeneration);
        Assert.Equal(5, pair.ReceiverGeneration);
        Assert.False(pair.IsFaulted);
        Assert.False(pair.IsTransmitterFaulted);
        receiver.IsFaulted = true;
        Assert.True(pair.IsFaulted);
        Assert.False(pair.IsTransmitterFaulted);
        receiver.IsFaulted = false;
        transmitter.IsFaulted = true;
        Assert.True(pair.IsFaulted);
        Assert.True(pair.IsTransmitterFaulted);
    }

    // WinUsb.RfSend: five failed sends in a row on the transmitter call RFController.ResetTx, which
    // sends 0x15 through the receiver (MasterDevice.ResetTx uses RFReceiver).
    [Fact]
    public void FiveFailedTransmitterWrites_ResetItThroughTheReceiver() {
        var logger = new FakeLogger();
        var transmitter = new FakeWirelessDongle { FailWrite = _ => true };
        var receiver = new FakeWirelessDongle();
        using var pair = new WirelessDonglePair(transmitter, receiver, 2, logger);

        for (int i = 0; i < 4; i++) {
            Assert.Throws<IOException>(() => pair.WriteTransmitter(Packet));
        }

        Assert.Empty(receiver.Writes);
        Assert.Throws<IOException>(() => pair.WriteTransmitter(Packet));

        Assert.True(IsReset(Assert.Single(receiver.Writes)));
        Assert.Contains(logger.Messages, m => m == "W2: transmitter failed 5 writes in a row; reset it through the receiver");

        // The count starts again after the reset.
        for (int i = 0; i < 4; i++) {
            Assert.Throws<IOException>(() => pair.WriteTransmitter(Packet));
        }

        Assert.Single(receiver.Writes);
    }

    // MasterDevice.ResetRx sends 0x15 through RFSender.
    [Fact]
    public void FiveFailedReceiverWrites_ResetItThroughTheTransmitter() {
        var transmitter = new FakeWirelessDongle();
        var receiver = new FakeWirelessDongle { FailWrite = _ => true };
        using var pair = new WirelessDonglePair(transmitter, receiver, 0, new FakeLogger());

        for (int i = 0; i < 5; i++) {
            Assert.Throws<IOException>(() => pair.WriteReceiver(Packet));
        }

        Assert.True(IsReset(Assert.Single(transmitter.Writes)));
    }

    // iSendErr = 0 on a successful send.
    [Fact]
    public void ASuccessfulWrite_StartsTheCountAgain() {
        bool fail = true;
        var transmitter = new FakeWirelessDongle { FailWrite = _ => fail };
        var receiver = new FakeWirelessDongle();
        using var pair = new WirelessDonglePair(transmitter, receiver, 0, new FakeLogger());

        for (int i = 0; i < 4; i++) {
            Assert.Throws<IOException>(() => pair.WriteTransmitter(Packet));
        }

        fail = false;
        pair.WriteTransmitter(Packet);
        fail = true;
        for (int i = 0; i < 4; i++) {
            Assert.Throws<IOException>(() => pair.WriteTransmitter(Packet));
        }

        Assert.Empty(receiver.Writes);
    }

    [Fact]
    public void AResetThatFailsToo_IsLoggedAndTheOriginalFailureStillThrows() {
        var logger = new FakeLogger();
        var transmitter = new FakeWirelessDongle { FailWrite = _ => true };
        var receiver = new FakeWirelessDongle { FailWrite = _ => true };
        using var pair = new WirelessDonglePair(transmitter, receiver, 1, logger);

        for (int i = 0; i < 4; i++) {
            Assert.Throws<IOException>(() => pair.WriteTransmitter(Packet));
        }

        IOException thrown = Assert.Throws<IOException>(() => pair.WriteTransmitter(Packet));

        Assert.Equal("simulated write failure", thrown.Message);
        Assert.Contains(logger.Messages, m => m == "W1: transmitter failed 5 writes in a row; resetting it through the receiver failed too: simulated write failure");
    }

    // WinUsb.RfRead: a reply whose first byte is zero counts (iReadErr++); at five in a
    // row the dongle read from is reset through its partner (ResetRx) and the count starts again.
    [Fact]
    public void FiveEmptyReceiverReads_ResetItThroughTheTransmitter() {
        var logger = new FakeLogger();
        var transmitter = new FakeWirelessDongle();
        var receiver = new FakeWirelessDongle();
        using var pair = new WirelessDonglePair(transmitter, receiver, 2, logger);

        for (int i = 0; i < 4; i++) {
            Assert.Equal(new byte[3], pair.ReadReceiver(3));
        }

        Assert.Empty(transmitter.Writes);
        Assert.Equal(new byte[3], pair.ReadReceiver(3));

        Assert.True(IsReset(Assert.Single(transmitter.Writes)));
        Assert.Contains(logger.Messages, m => m == "W2: receiver read nothing for the 5th time in a row across both dongles; reset it through the transmitter");

        for (int i = 0; i < 4; i++) {
            pair.ReadReceiver(3);
        }

        Assert.Single(transmitter.Writes);
    }

    // A reply of no bytes at all is as empty as one of zeros.
    [Fact]
    public void FiveEmptyTransmitterReads_ResetItThroughTheReceiver() {
        var transmitter = new FakeWirelessDongle();
        var receiver = new FakeWirelessDongle();
        using var pair = new WirelessDonglePair(transmitter, receiver, 0, new FakeLogger());

        for (int i = 0; i < 3; i++) {
            pair.ReadTransmitter(64);
        }

        Assert.Empty(pair.ReadTransmitter(0));
        Assert.Empty(receiver.Writes);
        Assert.Empty(pair.ReadTransmitter(0));

        Assert.True(IsReset(Assert.Single(receiver.Writes)));
    }

    // iReadErr = 0 on a reply that carries anything; a read that throws counts like an empty one,
    // since ReadAll returns the zeros it got, and still throws to the caller.
    [Fact]
    public void ANonEmptyRead_StartsTheCountAgain_AndAFailedReadCounts() {
        bool answer = false;
        var transmitter = new FakeWirelessDongle();
        var receiver = new FakeWirelessDongle { Responder = _ => answer ? new byte[] { 0x10 } : null };
        using var pair = new WirelessDonglePair(transmitter, receiver, 0, new FakeLogger());

        for (int i = 0; i < 4; i++) {
            pair.ReadReceiver(3);
        }

        answer = true;
        Assert.Equal(new byte[] { 0x10, 0, 0 }, pair.ReadReceiver(3));
        answer = false;
        for (int i = 0; i < 2; i++) {
            pair.ReadReceiver(3);
        }

        receiver.ReadFailure = new IOException("simulated read failure");
        Assert.Throws<IOException>(() => pair.ReadReceiver(3));
        Assert.Throws<IOException>(() => pair.ReadReceiver(3));
        Assert.Empty(transmitter.Writes);
        Assert.Throws<IOException>(() => pair.ReadReceiver(3));
        Assert.True(IsReset(Assert.Single(transmitter.Writes)));
    }

    // Reads and writes are counted apart (iReadErr and iSendErr), and the reset is a write to the
    // partner, counted against the partner like any other.
    [Fact]
    public void ReadsAndWrites_AreCountedApart_AndAResetCountsAgainstThePartner() {
        var logger = new FakeLogger();
        var transmitter = new FakeWirelessDongle { FailWrite = _ => true };
        var receiver = new FakeWirelessDongle { FailWrite = _ => true };
        using var pair = new WirelessDonglePair(transmitter, receiver, 1, logger);

        for (int i = 0; i < 3; i++) {
            pair.ReadReceiver(3);
            Assert.Throws<IOException>(() => pair.WriteReceiver(Packet));
        }

        Assert.Empty(transmitter.Writes);
        Assert.Empty(logger.Messages);

        for (int i = 0; i < 2; i++) {
            pair.ReadReceiver(3);
        }

        Assert.Contains(logger.Messages, m => m == "W1: receiver read nothing for the 5th time in a row across both dongles; resetting it through the transmitter failed too: simulated write failure");
    }

    // iReadErr is one static count in L-Connect's WinUsb, shared by both dongles: empty reads from
    // either add to it, and the fifth resets whichever dongle it was read from.
    [Fact]
    public void EmptyReads_AreCountedAcrossBothDongles_AndResetTheOneReadFifth() {
        var logger = new FakeLogger();
        var transmitter = new FakeWirelessDongle();
        var receiver = new FakeWirelessDongle();
        using var pair = new WirelessDonglePair(transmitter, receiver, 3, logger);

        pair.ReadTransmitter(64);
        pair.ReadTransmitter(64);
        pair.ReadReceiver(64);
        pair.ReadReceiver(64);
        Assert.Empty(transmitter.Writes);
        Assert.Empty(receiver.Writes);

        pair.ReadTransmitter(64);

        Assert.True(IsReset(Assert.Single(receiver.Writes)));
        Assert.Empty(transmitter.Writes);
        Assert.Contains(logger.Messages, m => m == "W3: transmitter read nothing for the 5th time in a row across both dongles; reset it through the receiver");
    }

    // A receiver that has failed beside a transmitter that answers: every answer starts the shared count
    // again, so the receiver's own count is what resets it - through the transmitter that carries the fan
    // speeds, so one that does not help is not repeated every five seconds. The run ends when it answers.
    [Fact]
    public void AReceiverThatReadsNothing_IsReset_ThoughTheTransmitterAnswers_LessAndLessOften() {
        var logger = new FakeLogger();
        var clock = new FakeClock();
        bool answers = false;
        var transmitter = new FakeWirelessDongle { Responder = _ => new byte[] { 0x11 } };
        var receiver = new FakeWirelessDongle { Responder = _ => answers ? new byte[] { 0x10 } : null };
        using var pair = new WirelessDonglePair(transmitter, receiver, 0, new RunLog("W0", logger, clock), clock);
        var resets = new List<int>();
        void Run(int seconds) {
            for (int second = 1; second <= seconds; second++) {
                clock.Advance(TimeSpan.FromSeconds(1));
                int before = transmitter.Writes.Count(IsReset);
                pair.ReadTransmitter(64);
                pair.ReadReceiver(64);
                if (transmitter.Writes.Count(IsReset) > before) {
                    resets.Add(second);
                }
            }
        }

        Run(3600);
        Assert.Equal(new[] { 5, 65, 365, 965, 1565, 2165, 2765, 3365 }, resets);
        Assert.Empty(receiver.Writes);
        Assert.Equal(
            "W0: receiver read nothing 5 times in a row while the transmitter answers; reset it through the transmitter", Assert.Single(logger.Messages));

        // Once it has answered, a new failure is met as the first was.
        answers = true;
        Run(1);
        Assert.Equal(
            "W0: receiver answered again after 0 reset(s) of the transmitter and 8 of the receiver for reading nothing", logger.Messages[1]);
        Assert.Equal(logger.Messages, logger.Faults); // both ends of the fault are kept beside the log
        answers = false;
        resets.Clear();
        Run(100);
        Assert.Equal(new[] { 5, 65 }, resets);
    }

    // A refused reset is still due for the dongle it was meant for, and for that one only.
    [Fact]
    public void ARefusedResetOfTheReceiver_StaysTheReceivers() {
        var transmitter = new FakeWirelessDongle { Responder = _ => new byte[] { 0x11 }, FailWrite = _ => throw new DeviceReopenPendingException("refused") };
        var receiver = new FakeWirelessDongle();
        using var pair = new WirelessDonglePair(transmitter, receiver, 0, new FakeLogger());
        for (int cycle = 0; cycle < 5; cycle++) {
            pair.ReadTransmitter(64);
            pair.ReadReceiver(64);
        }

        // One empty read of the transmitter does not make it the one to reset.
        transmitter.Responder = _ => null;
        pair.ReadTransmitter(64);
        Assert.Empty(receiver.Writes);

        transmitter.FailWrite = null;
        pair.ReadReceiver(64);
        Assert.True(IsReset(Assert.Single(transmitter.Writes)));
        Assert.Empty(receiver.Writes);
    }

    // A transfer the transport refuses between two reopens tried nothing on the dongle: it is neither
    // a failure nor a success.
    [Fact]
    public void RefusedWrites_NeitherCountNorStartTheCountAgain() {
        var transmitter = new FakeWirelessDongle { FailWrite = _ => true };
        var receiver = new FakeWirelessDongle();
        using var pair = new WirelessDonglePair(transmitter, receiver, 0, new FakeLogger());

        for (int i = 0; i < 4; i++) {
            Assert.Throws<IOException>(() => pair.WriteTransmitter(Packet));
            transmitter.ReopenPending = true;
            for (int refused = 0; refused < 10; refused++) {
                Assert.Throws<DeviceReopenPendingException>(() => pair.WriteTransmitter(Packet));
            }

            transmitter.ReopenPending = false;
        }

        Assert.Empty(receiver.Writes);
        Assert.Equal(0, transmitter.RetrySoonCount);
        Assert.Throws<IOException>(() => pair.WriteTransmitter(Packet));

        Assert.True(IsReset(Assert.Single(receiver.Writes)));
        Assert.Equal(1, transmitter.RetrySoonCount);
        Assert.Equal(0, receiver.RetrySoonCount);
    }

    [Fact]
    public void RefusedReads_NeitherCountNorStartTheCountAgain() {
        var transmitter = new FakeWirelessDongle();
        var receiver = new FakeWirelessDongle();
        using var pair = new WirelessDonglePair(transmitter, receiver, 0, new FakeLogger());

        for (int i = 0; i < 4; i++) {
            pair.ReadReceiver(3);
            receiver.ReopenPending = true;
            for (int refused = 0; refused < 10; refused++) {
                Assert.Throws<DeviceReopenPendingException>(() => pair.ReadReceiver(3));
            }

            receiver.ReopenPending = false;
        }

        Assert.Empty(transmitter.Writes);
        pair.ReadReceiver(3);

        Assert.True(IsReset(Assert.Single(transmitter.Writes)));
        Assert.Equal(1, receiver.RetrySoonCount);
    }

    // Both dongles off the bus: the partner's transport refuses the reset, so it is still due and
    // goes out at the next failure, not five failures later.
    [Fact]
    public void AResetThePartnerRefuses_IsSentAtTheNextFailure() {
        var logger = new FakeLogger();
        var transmitter = new FakeWirelessDongle { FailWrite = _ => true };
        var receiver = new FakeWirelessDongle { ReopenPending = true };
        using var pair = new WirelessDonglePair(transmitter, receiver, 0, logger);

        for (int i = 0; i < 5; i++) {
            Assert.Throws<IOException>(() => pair.WriteTransmitter(Packet));
        }

        Assert.Equal("W0: transmitter failed 5 writes in a row; the reset through the receiver waits until the receiver is reopened (logged once until the transmitter works again): simulated refused write", Assert.Single(logger.Messages));
        Assert.Equal(0, transmitter.RetrySoonCount);
        receiver.ReopenPending = false;
        Assert.Throws<IOException>(() => pair.WriteTransmitter(Packet));

        Assert.True(IsReset(Assert.Single(receiver.Writes)));
        for (int i = 0; i < 4; i++) {
            Assert.Throws<IOException>(() => pair.WriteTransmitter(Packet));
        }

        Assert.Single(receiver.Writes);
    }

    // A refused reset is asked for again at every failure while the partner waits for its reopen;
    // it is logged once, and again only once the dongle has worked again.
    [Fact]
    public void AResetThePartnerRefuses_IsLoggedOnce_UntilTheDongleWorksAgain() {
        var logger = new FakeLogger();
        bool failing = true;
        var transmitter = new FakeWirelessDongle { FailWrite = _ => failing };
        var receiver = new FakeWirelessDongle { ReopenPending = true };
        using var pair = new WirelessDonglePair(transmitter, receiver, 0, logger);

        for (int i = 0; i < 20; i++) {
            Assert.Throws<IOException>(() => pair.WriteTransmitter(Packet));
        }

        Assert.Single(logger.Messages);
        failing = false;
        pair.WriteTransmitter(Packet);
        failing = true;
        for (int i = 0; i < 5; i++) {
            Assert.Throws<IOException>(() => pair.WriteTransmitter(Packet));
        }

        Assert.Equal(2, logger.Messages.Count(m => m.Contains("waits until the receiver is reopened", StringComparison.Ordinal)));
        receiver.ReopenPending = false;
        receiver.FailWrite = _ => true;
        Assert.Throws<IOException>(() => pair.WriteTransmitter(Packet));
        Assert.Contains(logger.Messages, m => m.EndsWith("resetting it through the receiver failed too: simulated write failure", StringComparison.Ordinal));
        receiver.ReopenPending = true;
        for (int i = 0; i < 5; i++) {
            Assert.Throws<IOException>(() => pair.WriteTransmitter(Packet));
        }

        Assert.Equal(2, logger.Messages.Count(m => m.Contains("waits until the receiver is reopened", StringComparison.Ordinal)));
    }

    // Reads: the same once-only line, which an answered read lets be logged again.
    [Fact]
    public void AResetThePartnerRefuses_AfterEmptyReads_IsLoggedOnce_UntilARead_IsAnswered() {
        var logger = new FakeLogger();
        byte answer = 0;
        var transmitter = new FakeWirelessDongle { ReopenPending = true };
        var receiver = new FakeWirelessDongle { Responder = _ => new[] { answer } };
        using var pair = new WirelessDonglePair(transmitter, receiver, 0, logger);

        for (int i = 0; i < 12; i++) {
            pair.ReadReceiver(3);
        }

        Assert.Single(logger.Messages);
        answer = 1;
        pair.ReadReceiver(3);
        answer = 0;
        for (int i = 0; i < 5; i++) {
            pair.ReadReceiver(3);
        }

        Assert.Equal(2, logger.Messages.Count(m => m.Contains("waits until the transmitter is reopened", StringComparison.Ordinal)));
    }

    [Fact]
    public void AResetThePartnerRefuses_AfterEmptyReads_IsSentAtTheNextEmptyRead() {
        var transmitter = new FakeWirelessDongle { ReopenPending = true };
        var receiver = new FakeWirelessDongle();
        using var pair = new WirelessDonglePair(transmitter, receiver, 0, new FakeLogger());

        for (int i = 0; i < 5; i++) {
            pair.ReadReceiver(3);
        }

        transmitter.ReopenPending = false;
        Assert.Empty(transmitter.Writes);
        pair.ReadReceiver(3);

        Assert.True(IsReset(Assert.Single(transmitter.Writes)));
    }

    [Fact]
    public void Dispose_ReleasesBothDonglesOnce() {
        var transmitter = new FakeWirelessDongle();
        var receiver = new FakeWirelessDongle();
        var pair = new WirelessDonglePair(transmitter, receiver, 0, new FakeLogger());

        pair.Dispose();
        pair.Dispose();

        Assert.Equal(1, transmitter.DisposeCount);
        Assert.Equal(1, receiver.DisposeCount);
    }

    [Fact]
    public void Constructor_RejectsMissingDependencies() {
        var dongle = new FakeWirelessDongle();

        Assert.Throws<ArgumentNullException>(() => new WirelessDonglePair(null!, dongle, 0, new FakeLogger()));
        Assert.Throws<ArgumentNullException>(() => new WirelessDonglePair(dongle, null!, 0, new FakeLogger()));
        Assert.Throws<ArgumentNullException>(() => new WirelessDonglePair(dongle, dongle, 0, (FanControl.LianLi.Logging.ILog)null!));
        Assert.Throws<ArgumentNullException>(() => new WirelessDonglePair(dongle, dongle, 0, null!, new FakeClock()));
        Assert.Throws<ArgumentNullException>(() => new WirelessDonglePair(dongle, dongle, 0, new RunLog("W0", new FakeLogger(), new FakeClock()), null!));
    }

    // A dongle gone for a long time is reset every five failures for as long as it is gone; only the
    // first reset of the run is logged, failed or not, and the success that ends it says how many.
    [Fact]
    public void LogVolume_ARunOfResets_LogsItsFirstReset_AndTheRecovery_ForWritesAndForReads() {
        var logger = new FakeLogger();
        bool transmitterFails = true;
        bool receiverFails = true;
        bool silent = true;
        var transmitter = new FakeWirelessDongle { FailWrite = _ => transmitterFails, Responder = _ => silent ? null : new byte[] { 7 } };
        var receiver = new FakeWirelessDongle { FailWrite = _ => receiverFails };
        using var pair = new WirelessDonglePair(transmitter, receiver, 1, logger);

        for (int i = 0; i < 1000; i++) {
            Assert.Throws<IOException>(() => pair.WriteTransmitter(Packet));
            _ = pair.ReadTransmitter(2);
        }

        receiverFails = false; // the resets through the receiver now go out, still unlogged
        for (int i = 0; i < 100; i++) {
            Assert.Throws<IOException>(() => pair.WriteTransmitter(Packet));
            _ = pair.ReadTransmitter(2);
        }

        transmitterFails = false;
        silent = false;
        pair.WriteTransmitter(Packet);
        _ = pair.ReadTransmitter(2);

        LongRun.AssertLines(
            new[] {
                "W1: transmitter failed 5 writes in a row; resetting it through the receiver failed too: simulated write failure",
                "W1: transmitter read nothing for the 5th time in a row across both dongles; resetting it through the receiver failed too: simulated write failure",
                // The resets themselves are writes to the receiver, and fail there too, so it is reset in turn.
                "W1: receiver failed 5 writes in a row; resetting it through the transmitter failed too: simulated write failure",
                "W1: receiver takes writes again after 83 reset(s)",
                "W1: transmitter takes writes again after 236 reset(s)",
                "W1: transmitter answered again after 220 reset(s) of the transmitter and 0 of the receiver for reading nothing",
            },
            logger.Messages);
    }

    // A pair that drops off the bus for five seconds in every ten, all day: each outage is a run of
    // resets for the transmitter's writes and one for the reads. Each key's first three runs in an
    // hour are logged in full, the rest summed up by the controller's log once an hour, not two to
    // four lines an outage.
    [Fact]
    public void LogVolume_APairThatDropsOffAndComesBackAllDay_LogsThreeRunsAnHour_ThenOneLineAnHour() {
        var logger = new FakeLogger();
        var clock = new FakeClock();
        bool gone = false;
        var transmitter = new FakeWirelessDongle { FailWrite = _ => gone, Responder = _ => gone ? null : new byte[] { 7 } };
        var receiver = new FakeWirelessDongle();
        var runs = new RunLog("W0", logger, clock);
        using var pair = new WirelessDonglePair(transmitter, receiver, 0, runs, clock);

        for (int second = 0; second < LongRun.Day; second++) {
            clock.Advance(TimeSpan.FromSeconds(1));
            gone = second % 10 < 5;
            runs.SumUpIfDue();
            for (int write = 0; write < 2; write++) {
                if (gone) {
                    Assert.Throws<IOException>(() => pair.WriteTransmitter(Packet));
                } else {
                    pair.WriteTransmitter(Packet);
                }
            }

            _ = pair.ReadTransmitter(2);
        }

        IReadOnlyList<string> lines = logger.Messages;
        Assert.Equal(3, lines.Count(m => m == "W0: transmitter failed 5 writes in a row; reset it through the receiver"));
        Assert.Equal(3, lines.Count(m => m.StartsWith("W0: transmitter takes writes again after", StringComparison.Ordinal)));
        Assert.Equal(3, lines.Count(m => m == "W0: transmitter read nothing for the 5th time in a row across both dongles; reset it through the receiver"));
        Assert.Equal(3, lines.Count(m => m.StartsWith("W0: transmitter answered again after", StringComparison.Ordinal)));
        int summaries = lines.Count(m => m.StartsWith("W0 is failing on and off: ", StringComparison.Ordinal));
        Assert.InRange(summaries, 23, 24);
        Assert.Equal(12 + summaries, lines.Count);
    }
}
