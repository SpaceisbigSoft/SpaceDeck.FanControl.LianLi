using System;
using System.Globalization;
using FanControl.LianLi.Logging;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Transport;

namespace FanControl.LianLi.Devices;

/// <summary>
/// The two dongles of one L-Wireless master, and the recovery L-Connect runs across them. Every
/// write to and read from either dongle goes through here so that consecutive failures are counted
/// the way L-Connect's <c>WinUsb</c> counts them: after five failed writes in a row to one dongle
/// (<c>RfSend</c>, whose <c>iSendErr</c> is per dongle), or five reads in a row answered with
/// nothing (<c>RfRead</c>: a reply whose first byte is zero, which is what a dongle that does not
/// answer within the pipe timeout gives; its <c>iReadErr</c> is one static count shared by both
/// dongles, so the fifth empty read resets whichever dongle it was read from, whatever the four
/// before were), it resets that dongle by sending command 0x15 through the <em>other</em> one
/// (<c>RFController.ResetTx</c> sends it through the receiver, <c>ResetRx</c> through the
/// transmitter). Writes and reads are counted apart, as L-Connect keeps <c>iSendErr</c> and
/// <c>iReadErr</c> apart, and each count restarts on a success of its own kind and after its
/// reset. A transfer the transport refuses because a reopen is not due yet
/// (<see cref="DeviceReopenPendingException"/>) tried nothing on the dongle, so it neither adds to a
/// count nor restarts it. Reopening a faulted handle is the transport's own job; this only adds the
/// reset, and asks the transport to try the dongle soon after it. A pair
/// that stays silent is reset every five reads for as long as it is gone, so only each dongle's
/// first reset of a run is logged, and the answer that ends the run says how many each took. Those
/// runs are kept in the controller's <see cref="RunLog"/>, so a pair that keeps dropping off the bus
/// and coming back writes its first three runs in an hour in full and the controller sums up the rest
/// (operational-awareness.md, "Log Volume"). One thing is counted beside L-Connect's: each dongle's own
/// empty reads in a row, since the shared count starts again at every answer of the healthy one and so
/// would never reach five for a receiver that has failed beside a working transmitter. Such a reset goes
/// out through the dongle that carries the fan speeds, so one that does not help is repeated after a
/// minute, after five, and then every ten minutes only, until the dongle answers.
/// </summary>
internal sealed class WirelessDonglePair : IDisposable {
    // WinUsb.RfSend: iSendErr >= 5 resets the dongle and starts the count again; RfRead does the
    // same with iReadErr.
    private const int FailuresBeforeReset = 5;

    // A run's failure is fixed text, so only its first reset is written (each dongle has a RunLog key
    // for its resets for failed writes, and one for its resets for reading nothing).
    private const string ResetFailure = "reset";
    private const string RefusedFailure = "a reset waiting for the other dongle";

    // How long a dongle that stays silent beside one that answers is left alone after each reset.
    private static readonly TimeSpan[] ResetGaps = { TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10) };

    private readonly Dongle _transmitter;
    private readonly Dongle _receiver;
    private readonly int _index;
    private readonly RunLog _runs;
    private readonly IClock _clock;
    private bool _disposed;

    // WinUsb.iReadErr: static in L-Connect, so one count across both dongles.
    private int _emptyReads;

    /// <summary>
    /// Own both dongles of controller <paramref name="index"/>, with run budgets of its own on the
    /// system clock; <see cref="Dispose"/> releases both.
    /// </summary>
    public WirelessDonglePair(IDeviceTransport transmitter, IDeviceTransport receiver, int index, ILog log)
        : this(transmitter, receiver, index, new RunLog("W" + index.ToString(CultureInfo.InvariantCulture), log ?? throw new ArgumentNullException(nameof(log)), new SystemClock()), new SystemClock()) {
    }

    /// <summary>
    /// Own both dongles of controller <paramref name="index"/>, logging the runs of resets in
    /// <paramref name="runs"/>, the controller's, and spacing the repeated ones by <paramref name="clock"/>; <see cref="Dispose"/> releases both.
    /// </summary>
    public WirelessDonglePair(IDeviceTransport transmitter, IDeviceTransport receiver, int index, RunLog runs, IClock clock) {
        _transmitter = new Dongle(transmitter ?? throw new ArgumentNullException(nameof(transmitter)), "transmitter");
        _receiver = new Dongle(receiver ?? throw new ArgumentNullException(nameof(receiver)), "receiver");
        _index = index;
        _runs = runs ?? throw new ArgumentNullException(nameof(runs));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    /// <summary>How many times the transmitter's transport has lost its handle.</summary>
    public int TransmitterGeneration => _transmitter.Transport.Generation;

    /// <summary>How many times the receiver's transport has lost its handle.</summary>
    public int ReceiverGeneration => _receiver.Transport.Generation;

    /// <summary>Whether either dongle's handle is known not to reach it at the moment (see <see cref="IDeviceTransport.IsFaulted"/>).</summary>
    public bool IsFaulted => _transmitter.Transport.IsFaulted || _receiver.Transport.IsFaulted;

    /// <summary>Whether the transmitter's handle is known not to reach it at the moment: nothing written reaches the air.</summary>
    public bool IsTransmitterFaulted => _transmitter.Transport.IsFaulted;

    /// <summary>Write one packet to the transmitter. A failure is counted, unless the transport refused the write, then rethrown.</summary>
    public void WriteTransmitter(byte[] packet) => Write(_transmitter, _receiver, packet);

    /// <summary>Write one packet to the receiver. A failure is counted, unless the transport refused the write, then rethrown.</summary>
    public void WriteReceiver(byte[] packet) => Write(_receiver, _transmitter, packet);

    /// <summary>Read a reply of <paramref name="length"/> bytes from the transmitter. An empty reply, or a failure, is counted.</summary>
    public byte[] ReadTransmitter(int length) => Read(_transmitter, _receiver, length);

    /// <summary>Read a reply of <paramref name="length"/> bytes from the receiver. An empty reply, or a failure, is counted.</summary>
    public byte[] ReadReceiver(int length) => Read(_receiver, _transmitter, length);

    /// <summary>Release both dongles; safe to call more than once.</summary>
    public void Dispose() {
        if (_disposed) {
            return;
        }

        _disposed = true;
        _transmitter.Transport.Dispose();
        _receiver.Transport.Dispose();
    }

    private void Write(Dongle dongle, Dongle partner, byte[] packet) {
        try {
            dongle.Transport.Write(packet);
            dongle.WriteFailures = 0;
        } catch (DeviceReopenPendingException) {
            throw;
        } catch {
            if (++dongle.WriteFailures >= FailuresBeforeReset) {
                // Set before the reset, which can fail its way back here; a reset that was refused
                // leaves the dongle due one, sent at its next failure.
                dongle.WriteFailures = 0;
                dongle.WriteResets++;
                if (!Reset(dongle, partner, "failed " + FailuresBeforeReset + " writes in a row", dongle.WritesKey)) {
                    dongle.WriteResets--;
                    dongle.WriteFailures = FailuresBeforeReset;
                }
            }

            throw;
        }

        if (dongle.WriteResets > 0) {
            _runs.Recovered(dongle.WritesKey, string.Format(
                CultureInfo.InvariantCulture,
                "W{0}: {1} takes writes again after {2} reset(s)",
                _index,
                dongle.Name,
                dongle.WriteResets));
            dongle.WriteResets = 0;
        } else {
            // A run in which every reset was refused ends without a line.
            _ = _runs.EndRun(dongle.WritesKey, null);
        }
    }

    // RfRead: a reply is empty when its first byte is zero, and a read that throws counts as empty
    // too, since ReadAll returns what it got - zeros - for one that failed part way. The count is
    // the pair's, and the dongle reset is the one this read was from; the resets of a run are
    // counted per dongle, since either can be the one a fifth empty read lands on.
    private byte[] Read(Dongle dongle, Dongle partner, int length) {
        byte[] reply;
        try {
            reply = dongle.Transport.Read(length);
        } catch (DeviceReopenPendingException) {
            throw;
        } catch {
            CountEmptyRead(dongle, partner);
            throw;
        }

        if (reply.Length == 0 || reply[0] == 0) {
            CountEmptyRead(dongle, partner);
            return reply;
        }

        _emptyReads = 0;
        dongle.EmptyReads = 0;
        dongle.OwnResets = 0;
        dongle.AnsweredSinceReset = true;
        if (partner.ReadResets > 0 && !partner.AnsweredSinceReset) {
            // The run is the partner's too, and it still reads nothing.
            return reply;
        }

        if (_transmitter.ReadResets + _receiver.ReadResets > 0) {
            // One line ends both dongles' runs: written by the first whose run was logged in full.
            string? line = string.Format(
                CultureInfo.InvariantCulture,
                "W{0}: {1} answered again after {2} reset(s) of the transmitter and {3} of the receiver for reading nothing",
                _index,
                dongle.Name,
                _transmitter.ReadResets,
                _receiver.ReadResets);
            if (_runs.EndRun(_transmitter.ReadsKey, line)) {
                line = null;
            }

            _ = _runs.EndRun(_receiver.ReadsKey, line);
            _transmitter.ReadResets = 0;
            _receiver.ReadResets = 0;
        } else {
            _ = _runs.EndRun(_transmitter.ReadsKey, null);
            _ = _runs.EndRun(_receiver.ReadsKey, null);
        }

        return reply;
    }

    private void CountEmptyRead(Dongle dongle, Dongle partner) {
        dongle.EmptyReads++;
        bool shared = ++_emptyReads >= FailuresBeforeReset;
        if (!shared && !IsOwnResetDue(dongle)) {
            return;
        }

        string why = shared
            ? "read nothing for the " + FailuresBeforeReset + "th time in a row across both dongles"
            : "read nothing " + FailuresBeforeReset + " times in a row while the " + partner.Name + " answers";
        dongle.ReadResets++;
        if (!Reset(dongle, partner, why, dongle.ReadsKey)) {
            // As in Write, a reset that was refused is still due: both counts stay as they are.
            dongle.ReadResets--;
            return;
        }

        _emptyReads = 0;
        dongle.EmptyReads = 0;
        dongle.AnsweredSinceReset = false;
        if (!shared) {
            dongle.OwnResets++;
            dongle.OwnResetUtc = _clock.UtcNow;
        }
    }

    // Whether a dongle that reads nothing beside one that answers is to be reset now.
    private bool IsOwnResetDue(Dongle dongle)
        => dongle.EmptyReads >= FailuresBeforeReset
            && (dongle.OwnResets == 0
                || ClockSpan.Since(_clock.UtcNow, dongle.OwnResetUtc) >= ResetGaps[Math.Min(dongle.OwnResets, ResetGaps.Length) - 1]);

    // The reset goes out as an ordinary write to the partner, so it is itself counted against the
    // partner, as L-Connect's reset is an RfSend. Its own failure is logged, not thrown: the
    // caller is already failing with the write that triggered it, or reading nothing, and that is
    // the error to report. False when the partner's transport refused it, so it was never tried; a
    // refused reset is still due and is asked for again at every failure until the partner is
    // reopened. Only the first reset of a run and the first refusal are logged: the run's failure is
    // fixed text, so its RunLog key writes it once (and not at all past the third run in an hour).
    // A run for reading nothing is a fault nothing else reports, so it goes to the fault log; a dongle that
    // cannot be written to is there already, from its transport.
    private bool Reset(Dongle failing, Dongle through, string why, string key) {
        try {
            Write(through, failing, WirelessProtocol.EncodeDongleReset());
            failing.Transport.RetrySoon();
            _runs.Failed(key, ResetFailure, string.Format(
                CultureInfo.InvariantCulture,
                "W{0}: {1} {2}; reset it through the {3}",
                _index,
                failing.Name,
                why,
                through.Name), fault: key == failing.ReadsKey);
            return true;
        } catch (DeviceReopenPendingException ex) {
            _runs.Failed(key, RefusedFailure, string.Format(
                CultureInfo.InvariantCulture,
                "W{0}: {1} {2}; the reset through the {3} waits until the {3} is reopened (logged once until the {1} works again): {4}",
                _index,
                failing.Name,
                why,
                through.Name,
                ex.Message), fault: key == failing.ReadsKey);
            return false;
        }
#pragma warning disable CA1031 // resilience: the reset is tried once and logged; the failure that triggered it is what the caller reports
        catch (Exception ex) {
            _runs.Failed(key, ResetFailure, string.Format(
                CultureInfo.InvariantCulture,
                "W{0}: {1} {2}; resetting it through the {3} failed too: {4}",
                _index,
                failing.Name,
                why,
                through.Name,
                ex.Message), fault: key == failing.ReadsKey);
            return true;
        }
#pragma warning restore CA1031
    }

    // One dongle with L-Connect's per-dongle write failure count.
    private sealed class Dongle {
        public Dongle(IDeviceTransport transport, string name) {
            Transport = transport;
            Name = name;
            WritesKey = name + " writes";
            ReadsKey = name + " reads";
        }

        public IDeviceTransport Transport { get; }

        public string Name { get; }

        // The RunLog keys of this dongle's runs of resets for failed writes and for reading nothing.
        public string WritesKey { get; }

        public string ReadsKey { get; }

        public int WriteFailures { get; set; }

        // Resets sent for failed writes since a write to this dongle last went through.
        public int WriteResets { get; set; }

        // Reads of this dongle in a row that got nothing, whatever the other one answered.
        public int EmptyReads { get; set; }

        // Resets sent for those alone since it last answered, and when the last one was.
        public int OwnResets { get; set; }

        public DateTime OwnResetUtc { get; set; }

        // Whether it has answered a read since it was last reset for reading nothing.
        public bool AnsweredSinceReset { get; set; }

        // Resets of this dongle sent for reading nothing since a read of either last got an answer.
        public int ReadResets { get; set; }
    }
}
