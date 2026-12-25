using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Tests.Fakes;
using FanControl.LianLi.Transport;
using FanControl.LianLi.Worker;
using Xunit;

namespace FanControl.LianLi.Tests.Devices;

/// <summary>
/// A Galahad II Vision LCD whose USB side hangs - it opens, and no transfer on it ever completes - under
/// the whole stack: the loop, the controller and the real HID transport over a scripted hid.dll, with
/// SpaceDeck's frames coming in all the while.
/// </summary>
public sealed class Galahad2HangTests : IDisposable {
    private const int VisionProductId = 0x7395;
    private const string Path = @"\\?\hid#vid_0416&pid_7395&mi_01#fake";

    private readonly FakeHidApi _hid = new FakeHidApi();
    private readonly FakeDeviceCallClock _callClock = new FakeDeviceCallClock();
    private readonly FakeClock _clock = new FakeClock();
    private readonly FakeLogger _log = new FakeLogger();
    private readonly CoolerHandoff _handoff;
    private readonly Galahad2Controller _controller;
    private readonly ControllerLoop _loop;
    private bool _hung;              // no transfer completes
    private bool _readsHung;         // writes go through, and no read completes
    private bool _hangsAfterFrame;   // the next frame's last packet is the last transfer to complete
    private int _failsAtPacket;      // the picture packet, counted from the next frame, that fails with error 31; 0 for none
    private bool _answersControl;    // while hung, a status request by the control endpoint is answered
    private int _readError;          // every read fails with this
    private byte _replyCommand = 0x81; // what every reply echoes
    private bool _quietCures;        // the hang is over once nothing was sent for a moment
    private long _lastCallAt;
    private byte[] _frame = { 0xFF, 0xD8, 0xFF, 0xD9 };
    private Func<byte[], FakeHidTransfer>? _answerWrite; // how a write ends when the cooler has not hung; null for well

    public Galahad2HangTests() {
        _handoff = new CoolerHandoff(_clock);
        var gate = new DeviceCallGate(new FakeDeviceCallRunner(), _callClock, _log);
        HidTransport transport = HidTransport.Open(
            new HidInterface(0x0416, VisionProductId, Path, new HidCapabilities(0xFF1B, 64, 1024, 33)), _hid, _log, gate, new FakeTransferDelay(), CancellationToken.None);
        _controller = new Galahad2Controller(0, transport, VisionProductId, _clock, _log, _handoff);
        _loop = new ControllerLoop(0, _controller, _log, 1000, _clock);
        _hid.OnCall = call => {
            _hung &= !(_quietCures && _callClock.NowMilliseconds - _lastCallAt >= HangRecovery.QuietMilliseconds);
            _lastCallAt = _callClock.NowMilliseconds;
            if (call.StartsWith("WriteFile", StringComparison.Ordinal)) {
                _hid.Transfers.Clear();
                bool picture = _hid.Written[^1][1] == 0x0E;
                bool fails = _failsAtPacket > 0 && picture && --_failsAtPacket == 0;
                _hid.Transfers.Enqueue(_hung || fails || _answerWrite is null
                    ? new FakeHidTransfer { Pending = _hung, Error = fails ? 31 : 0 }
                    : _answerWrite(_hid.Written[^1]));
                _hung |= fails || (_hangsAfterFrame && picture); // the test's frame is one packet
            } else if (call.StartsWith("ReadFile", StringComparison.Ordinal)) {
                _hid.Transfers.Clear();
                byte[] reply = CommandPacket.Build(_replyCommand, 0x04, 0xB0, 0x0A, 0xF0, 1, 30, 5);
                _hid.Transfers.Enqueue(new FakeHidTransfer { Pending = (_hung && !(_answersControl && _hid.Calls[^2].StartsWith("HidD_SetOutputReport", StringComparison.Ordinal))) || _readsHung, Error = _readError, Reply = reply });
            }
        };
    }

    // The loop was never started, so stopping it releases the controller here.
    public void Dispose() {
        _loop.Dispose();
        _controller.Dispose();
    }

    // Twenty-five frames a second for this long, the loop woken for each as the worker runs it: the
    // ticks it ran, which are the frames that woke it and the one a second it makes of its own accord.
    private void Run(int seconds) {
        bool woken = false;
        _handoff.WakeWith(() => woken = true);
        for (int frame = 0; frame < seconds * 25; frame++) {
            _clock.Advance(TimeSpan.FromMilliseconds(40));
            _callClock.NowMilliseconds += 40;
            woken = false;
            _handoff.OfferFrame(_frame);
            if (woken || frame % 25 == 0) {
                _loop.Tick();
            }
        }
    }

    [Fact]
    public void AnHourOfHang_IsQuiet_ClearsTheReadings_AndEndsByItself_WithBothDutiesSentAgain() {
        _controller.SetTarget(0, 40);
        Run(60);
        Assert.Equal(30.5f, _controller.GetTemperature(0));
        Assert.Contains(_hid.Written, packet => packet[1] == 0x0E);
        Assert.DoesNotContain(_log.Messages, line => line.Contains("did not answer", StringComparison.Ordinal));
        int linesBefore = _log.Messages.Count;

        _hung = true;
        Run(14);
        Assert.Equal(30.5f, _controller.GetTemperature(0)); // as long as a wake may take
        Assert.Equal(DeviceHealth.Recovering, _controller.Condition.Health);
        Run(6);
        Assert.Null(_controller.GetTemperature(0));
        Assert.Equal(DeviceHealth.NotAnswering, _controller.Condition.Health);
        int writtenWhenSilent = _hid.Written.Count;
        Run(3580);

        Assert.InRange(_hid.Written.Count - writtenWhenSilent, 1, 125); // a try every thirty seconds
        Assert.DoesNotContain(_hid.Written.Skip(writtenWhenSilent), packet => packet[1] == 0x0E);
        string[] lines = _log.Messages.Skip(linesBefore).ToArray();
        Assert.DoesNotContain(lines, line => line.Contains("recovered", StringComparison.Ordinal) || line.Contains("again after", StringComparison.Ordinal));
        Assert.InRange(lines.Length, 3, 15);

        _hung = false;
        int writtenBefore = _hid.Written.Count;
        Run(45);
        Assert.Equal(30.5f, _controller.GetTemperature(0));
        Assert.Equal(DeviceHealth.Ok, _controller.Condition.Health);
        Assert.Contains(_hid.Written.Skip(writtenBefore).Take(5), packet => packet[1] == 0x8B);
        Assert.Contains(_hid.Written.Skip(writtenBefore).Take(5), packet => packet.Take(64).SequenceEqual(Galahad2Protocol.EncodeFollowMotherboardPump()));
        Assert.Contains(_hid.Written.Skip(writtenBefore), packet => packet[1] == 0x0E);
        Assert.Equal("G0: the cooler answers again", _log.Faults.First(line => line.Contains("answers again", StringComparison.Ordinal)));
    }

    // The cooler takes every packet and answers nothing.
    [Fact]
    public void AHangOfReadsOnly_StopsTheFrames_ClearsTheReadings_AndEndsByItself() {
        _controller.SetTarget(0, 40);
        Run(20);
        _readsHung = true;
        Run(20);
        Assert.Null(_controller.GetTemperature(0));
        Assert.Equal(DeviceHealth.NotAnswering, _controller.Condition.Health);

        int writtenWhenSilent = _hid.Written.Count;
        int linesWhenSilent = _log.Messages.Count;
        Run(600);
        Assert.DoesNotContain(_hid.Written.Skip(writtenWhenSilent), packet => packet[1] == 0x0E);
        Assert.InRange(_log.Messages.Count - linesWhenSilent, 0, 15);

        _readsHung = false;
        writtenWhenSilent = _hid.Written.Count;
        Run(45);
        Assert.Equal(30.5f, _controller.GetTemperature(0));
        Assert.Equal(DeviceHealth.Ok, _controller.Condition.Health);
        Assert.Contains(_hid.Written.Skip(writtenWhenSilent), packet => packet[1] == 0x0E);
    }

    // The frame went out whole, so it is the status request behind it that finds the hang.
    [Fact]
    public void AHangRightAfterAFrame_IsFoundByTheStatusRequest_AndStopsTheFrames() {
        _controller.SetTarget(0, 40);
        Run(20);
        int writtenBefore = _hid.Written.Count;
        _hangsAfterFrame = true;
        Run(20);

        Assert.Single(_hid.Written.Skip(writtenBefore), packet => packet[1] == 0x0E);
        byte[] next = _hid.Written.Skip(writtenBefore).SkipWhile(packet => packet[1] != 0x0E).ElementAt(1);
        Assert.Equal(Galahad2Protocol.EncodeHandshakeRequest(), next.Take(64));
        Assert.Single(_log.Messages, line => line.StartsWith("G0: the status after a screen frame could not be asked for or read", StringComparison.Ordinal));
        Assert.DoesNotContain(_log.Messages, line => line.Contains("a screen frame could not be sent", StringComparison.Ordinal));
        Assert.Null(_controller.GetTemperature(0));
        Assert.Equal(DeviceHealth.NotAnswering, _controller.Condition.Health);

        _hangsAfterFrame = false;
        _hung = false;
        writtenBefore = _hid.Written.Count;
        Run(45);
        Assert.Equal(30.5f, _controller.GetTemperature(0));
        Assert.Contains(_hid.Written.Skip(writtenBefore), packet => packet[1] == 0x0E);
    }

    // The order the log showed on 2026-12-24: a packet in the middle of a picture fails with error 31
    // (ERROR_GEN_FAILURE), and from then on no transfer completes and no reopen helps, until the device is
    // restarted. The rest of the picture is not sent into it.
    [Fact]
    public void AHangInMidFrame_WithError31ThenTimeouts_StopsTheFrame_ClearsTheReadings_AndEndsWhenTheDeviceIsRestarted() {
        _controller.SetTarget(0, 40);
        _frame = new byte[(Galahad2ScreenEncoder.MaximumChunkLength * 4) + 10]; // five packets
        _frame[0] = 0xFF;
        _frame[1] = 0xD8;
        _frame[^2] = 0xFF;
        _frame[^1] = 0xD9;
        Run(20);

        int writtenBefore = _hid.Written.Count;
        _failsAtPacket = 3;
        Run(20);
        Assert.Equal(3, _hid.Written.Skip(writtenBefore).Count(packet => packet[1] == 0x0E));
        Assert.Single(_log.Messages, line => line.Contains("a screen frame could not be sent", StringComparison.Ordinal) && line.Contains("error 31", StringComparison.Ordinal));
        Assert.Null(_controller.GetTemperature(0));
        Assert.Equal(DeviceHealth.NotAnswering, _controller.Condition.Health);
        Assert.Contains(_log.Faults, line => line.Contains("first error: ", StringComparison.Ordinal) && line.Contains("error 31", StringComparison.Ordinal));
        Assert.All(_hid.HandlesOf("stream").SkipLast(1), stream => Assert.Equal(1, stream.Releases)); // nothing left open that would keep Windows from restarting it

        _hung = false;
        writtenBefore = _hid.Written.Count;
        Run(45);
        Assert.Equal(30.5f, _controller.GetTemperature(0));
        Assert.Contains(_hid.Written.Skip(writtenBefore), packet => packet.Take(64).SequenceEqual(Galahad2Protocol.EncodeFollowMotherboardPump()));
        Assert.Contains(_hid.Written.Skip(writtenBefore), packet => packet[1] == 0x0E);
    }

    private string[] RecoveryLines()
        => _log.Faults.Where(line => line.Contains("recovery step", StringComparison.Ordinal)
            || line.Contains("as a hang begins", StringComparison.Ordinal)).Select(line => line.Replace("  " + Path + ": ", string.Empty, StringComparison.Ordinal)).ToArray();

    // One recovery, then the tries as they always were: nothing at all for three seconds with every handle
    // closed, a status request by WriteFile, and at the next try one by the control endpoint before it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AHangThatBeginsWithError31_GetsOneRecovery_WithALineForEachStep(bool answersControl) {
        _controller.SetTarget(0, 40);
        Run(20);
        _answersControl = answersControl;
        _failsAtPacket = 1;
        Run(1);
        Assert.All(_hid.Handles, handle => Assert.Equal(1, handle.Releases));
        int calls = _hid.Calls.Count;
        Run(1);
        Assert.Equal(calls, _hid.Calls.Count);

        Run(7);
        Run(120);

        string[] lines = RecoveryLines();
        Assert.Equal(4, lines.Length);
        Assert.StartsWith("a write failed with error 31, as a hang begins, so its handles are closed and nothing is sent to it for 3000 ms", lines[0]);
        Assert.Matches(@"^recovery step 1 of 2 \(all handles closed and nothing sent; 3\d\d\d ms after the failure\): the status request by WriteFile failed: WriteFile failed, handle faulted: WriteFile timed out after 500 ms$", lines[1]);
        Assert.Matches(
            @"^recovery step 2 of 2 \(control endpoint; \d+ ms after the failure\): the status request by HidD_SetOutputReport went through in 0 ms" + (answersControl ? " and was answered 0 ms later$" : ", but no answer came$"),
            lines[2]);
        Assert.Matches("^recovery step 2 of 2 .*: the status request by WriteFile failed: ", lines[3]);
        byte[] sent = Assert.Single(_hid.OutputReports);
        Assert.Equal(1024, sent.Length);
        Assert.Equal(Galahad2Protocol.EncodeHandshakeRequest(), sent.Take(64));
        Assert.All(sent.Skip(64), value => Assert.Equal(0, value));
        Assert.Equal(DeviceHealth.NotAnswering, _controller.Condition.Health);

        _hung = false;
        Run(45);
        Assert.Equal(DeviceHealth.Ok, _controller.Condition.Health);
        Assert.Single(_hid.OutputReports);
    }

    [Fact]
    public void AHangTheQuietCures_NeedsNoControlRequest_AndTheFramesGoOn() {
        _controller.SetTarget(0, 40);
        Run(20);
        _quietCures = true;
        _failsAtPacket = 1;
        Run(4);
        int writtenBefore = _hid.Written.Count;
        Run(20);

        Assert.Matches("^recovery step 1 of 2 .*: the status request by WriteFile went through in 0 ms and was answered 0 ms later$", RecoveryLines()[^1]);
        Assert.Equal(2, RecoveryLines().Length);
        Assert.Empty(_hid.OutputReports);
        Assert.Equal(DeviceHealth.Ok, _controller.Condition.Health);
        Assert.Contains(_hid.Written.Skip(writtenBefore), packet => packet[1] == 0x0E);
    }

    // A control request the cooler refuses, which leaves the handle as it is, and one that loses it.
    [Theory]
    [InlineData(31, 4)]
    [InlineData(1167, 3)]
    public void AControlRequestThatFails_IsLogged_AndEndsTheRecovery(int error, int lines) {
        Run(20);
        _failsAtPacket = 1;
        _hid.TransferResults.Enqueue(error);
        Run(60);

        Assert.Equal(lines, RecoveryLines().Length);
        Assert.Contains("the status request by HidD_SetOutputReport failed: HidD_SetOutputReport failed (error " + error, RecoveryLines()[2], StringComparison.Ordinal);
        Assert.Single(_hid.OutputReports);
    }

    [Fact]
    public void ARecoveryWhoseReopenFails_SaysSo_AndTakesTheNextStep() {
        Run(20);
        _failsAtPacket = 1;
        _hid.StreamOpenErrors.Enqueue(5);
        Run(20);

        Assert.Contains("reopen of ", RecoveryLines()[1], StringComparison.Ordinal);
        Assert.Contains("recovery step 2 of 2", RecoveryLines()[2], StringComparison.Ordinal);
    }

    [Fact]
    public void WritesThatGoThroughUnanswered_AreLoggedAsThat() {
        Run(20);
        _failsAtPacket = 1;
        Run(1);
        _hung = false;
        _readsHung = true;
        Run(20);

        Assert.EndsWith("the status request by WriteFile went through in 0 ms, but no answer came", RecoveryLines()[1], StringComparison.Ordinal);
    }

    [Fact]
    public void AnAnswerThatCannotBeRead_IsLoggedAsThat() {
        Run(20);
        _failsAtPacket = 1;
        Run(1);
        _hung = false;
        _readError = 31;
        Run(20);

        Assert.Matches("^recovery step 1 of 2 .*: the status request by WriteFile went through in 0 ms, but its answer could not be read: .*error 31", RecoveryLines()[1]);
        Assert.Contains("recovery step 2 of 2", RecoveryLines()[2], StringComparison.Ordinal);
    }

    // The answer came after the step had stopped waiting for it, so the cooler is well again: a later fault
    // is reopened as ever, with no request over the control endpoint.
    [Fact]
    public void AnAnswerThatComesAfterStepOne_EndsTheRecovery() {
        Run(20);
        _failsAtPacket = 1;
        Run(1);
        _hung = false;
        _replyCommand = 0x8A;
        _hid.OnCall += call => {
            // The step reads up to 32 reports; what is read after them is the poll's.
            if (RecoveryLines().Length == 2) {
                _replyCommand = 0x81;
            }
        };
        Run(4);
        Assert.EndsWith("but no answer came", RecoveryLines()[1], StringComparison.Ordinal);

        bool failed = false;
        _answerWrite = _ => {
            var transfer = new FakeHidTransfer { Error = failed ? 0 : 5 };
            failed = true;
            return transfer;
        };
        Run(25); // the next try, and the ten good seconds after it

        Assert.True(failed);
        Assert.Empty(_hid.OutputReports);
        Assert.Equal(2, RecoveryLines().Length);
        Assert.Equal(DeviceHealth.Ok, _controller.Condition.Health);
    }

    // Reports that answer something else, for ever: the step stops reading them.
    [Fact]
    public void RepliesToOtherCommands_AreNoAnswer() {
        Run(20);
        _failsAtPacket = 1;
        Run(1);
        _hung = false;
        _replyCommand = 0x8A;
        Run(4);

        Assert.EndsWith("went through in 0 ms, but no answer came", RecoveryLines()[1], StringComparison.Ordinal);
    }

    // The commands that could change the cooler for good, or reset it and stop its pump for a moment:
    // upload, reset, streaming and test mode.
    [Fact]
    public void WhateverHappens_OnlyTheKnownCommandsAreSent() {
        _controller.SetTarget(0, 40);
        Run(20);
        _hung = true;
        Run(200);
        _hung = false;
        Run(60);

        var commands = new HashSet<(byte Report, byte Command)>(_hid.Written.Select(packet => (packet[0], packet[1])));
        Assert.Equal(
            new[] { ((byte)0x01, (byte)0x81), ((byte)0x01, (byte)0x8A), ((byte)0x01, (byte)0x8B), ((byte)0x02, (byte)0x0E) },
            commands.OrderBy(sent => sent.Report).ThenBy(sent => sent.Command));
    }

    [Fact]
    public void AWakeThatTakesFourSeconds_IsNeverNotAnswering() {
        _controller.SetTarget(0, 40);
        Run(20);
        _hung = true;
        Run(4);
        _hung = false;
        Run(30);

        Assert.StartsWith("G0: packet 1 of 1", Assert.Single(_log.Faults)); // the frame it began in, and nothing else
        Assert.Equal(DeviceHealth.Ok, _controller.Condition.Health);
        Assert.Equal(30.5f, _controller.GetTemperature(0));
    }

    // Offers frames at this gap for ten minutes, the fan's curve moving every second and the loop woken
    // and ticking as the worker runs it: how much of the time the coolant could be read, from the first
    // reading on.
    private double ShareOfTimeTheCoolantIsReadable(int frameGapMilliseconds, bool curveMoves) {
        bool woken = false;
        _handoff.WakeWith(() => woken = true);
        _loop.Tick();
        int readable = 0;
        int steps = 10 * 60 * 1000 / 40;
        for (int step = 0; step < steps; step++) {
            _clock.Advance(TimeSpan.FromMilliseconds(40));
            _callClock.NowMilliseconds += 40;
            woken = false;
            if (step * 40 % frameGapMilliseconds == 0) {
                _handoff.OfferFrame(new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
            }

            if (curveMoves && step % 25 == 0) {
                _controller.SetTarget(0, 40 + (step / 25 % 20));
            }

            if (woken || step % 25 == 0) {
                _loop.Tick();
            }

            readable += _controller.GetTemperature(0) is null ? 0 : 1;
        }

        return (double)readable / steps;
    }

    // Every frame refused, or running out its time, by a cooler that is otherwise well: the coolant, which a
    // curve may follow, and the duties go on, and the log says once that frames were stopped.
    [Theory]
    [InlineData(87, 40, false)]
    [InlineData(31, 40, false)]
    [InlineData(0, 40, false)]
    [InlineData(87, 40, true)]
    [InlineData(0, 40, true)]
    [InlineData(31, 2000, false)]
    [InlineData(31, 2000, true)]
    [InlineData(0, 4000, true)]
    public void WithEveryFrameRefused_TheCoolantStaysReadable_AndFramesStop(int error, int frameGapMilliseconds, bool curveMoves) {
        _controller.SetTarget(0, 40);
        _answerWrite = written => {
            if (written[1] != 0x0E) {
                return new FakeHidTransfer();
            }

            // Without an error of its own the transfer runs out its half second.
            if (error == 0) {
                _clock.Advance(TimeSpan.FromMilliseconds(500));
                _callClock.NowMilliseconds += 500;
            }

            return new FakeHidTransfer { Pending = error == 0, Error = error };
        };

        double share = ShareOfTimeTheCoolantIsReadable(frameGapMilliseconds, curveMoves);

        Assert.True(share > 0.99, $"the coolant was readable {share:P1} of the time");
        Assert.InRange(_hid.Written.Count(packet => packet[1] == 0x0E), 3, 4);
        Assert.Equal(DeviceHealth.Ok, _controller.Condition.Health);
        Assert.Single(_log.Faults, line => line.Contains("3 screen frames failed without 10 s of working frames in between", StringComparison.Ordinal));
        string packetLine = Assert.Single(_log.Faults, line => line.StartsWith("G0: packet 1 of 1 (a 1024-byte report handed to Windows as 1024 bytes", StringComparison.Ordinal));
        Assert.Contains(error == 0 ? "timed out after 500 ms" : $"(error {error})", packetLine);
        int recoveryLines = _log.Faults.Count(line => line.StartsWith("  " + Path, StringComparison.Ordinal));
        Assert.Equal(2, _log.Faults.Count - recoveryLines);
        Assert.InRange(recoveryLines, error == 31 ? 2 : 0, error == 31 ? 6 : 0); // two for each of the first three

        // The fan speeds go on: every second while the curve moves, else on the fifteen-second re-send; the pump's hand-over too.
        Assert.True(_hid.Written.Count(packet => packet[1] == 0x8B) >= (curveMoves ? 500 : 35));
        Assert.True(_hid.Written.Count(packet => packet[1] == 0x8A) >= 35);
    }

    // The same when the frame goes out and it is the status request right behind it that fails.
    [Fact]
    public void WithEveryStatusBehindAFrameRefused_TheCoolantStaysReadable() {
        byte before = 0;
        _answerWrite = written => {
            bool refused = before == 0x02 && written[1] == 0x81;
            before = written[0];
            return new FakeHidTransfer { Error = refused ? 31 : 0 };
        };

        Assert.True(ShareOfTimeTheCoolantIsReadable(40, curveMoves: true) > 0.99);
        Assert.Single(_log.Faults, line => line.Contains("3 screen frames failed without 10 s of working frames in between", StringComparison.Ordinal));
    }
}
