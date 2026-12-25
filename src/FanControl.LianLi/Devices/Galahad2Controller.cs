using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using FanControl.LianLi.Logging;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Transport;

namespace FanControl.LianLi.Devices;

/// <summary>
/// Coordinates one Galahad II Trinity AIO (vendor 0x0416): channel 0 is the fan, channel 1 the
/// pump. Like <see cref="FanController"/> the FanControl-thread methods only mutate locked
/// in-memory state and every USB transfer happens on the worker-thread methods, but the 0x0416
/// family writes a command packet and reads its reply instead of pulling an input report: a
/// keepalive write per channel, and an RPM poll that writes a handshake and reads to the answer. The
/// pump duty is floored in <see cref="Galahad2Protocol"/> so a curve can never stop the pump. On
/// one of the LCD coolers (Galahad II Vision, HydroShift LCD) the same answer carries the coolant
/// temperature, published as an <see cref="ITemperatureSource"/>; the Trinity reports none. On a
/// cooler whose pump follows the motherboard header (<see cref="Galahad2PumpSourceDecision"/>) the
/// pump channel is not a control: the plugin keeps re-sending the command that hands the pump to the
/// header, on the same schedule as a duty, and still reports the pump's RPM. Every speed reading is
/// reported through <see cref="IFanSpeedSource"/>, under the channels' RPM identities, so the pump's
/// stays when its control does not. A Vision LCD is also given a <see cref="CoolerHandoff"/>, through
/// which SpaceDeck's screen frames reach it: the worker sends the newest waiting frame after the
/// duties and before the status poll, at most thirty a second on average, and since a frame wakes the loop, a
/// cooler with a handoff polls its status at most every half second however often it is woken. Once
/// a minute while frames go out it logs what they cost (<see cref="ScreenFrameTally"/>). A cooler that
/// has not answered for a while (<see cref="Condition"/>) has its readings forgotten at once and is sent
/// no frames until it answers; only its duties and the status poll go on trying it. A cooler that keeps
/// failing on frames while it answers its status is sent none for a while (<see cref="FrameFaultLimit"/>),
/// so its readings go on.
/// </summary>
internal sealed class Galahad2Controller : IFanDevice, ITemperatureSource, IFanSpeedSource, IDeviceHealthSource, IRetiredControlSource {
    private const int FanChannel = 0;
    private const int PumpChannel = 1;
    private const int Channels = 2;
    private const int CoolantTemperatures = 1;

    // The pump target of a cooler whose pump follows the motherboard header: the duty the
    // follow-motherboard command carries. It never changes, so the keepalive decision re-sends the
    // command on its refresh interval, and a reconnect, which forgets the last write, re-sends it at once.
    private const int MotherboardPumpTarget = 100;

    // The 0x0416 handshake reply is one 64-byte command-packet frame.
    private const int HandshakeReplyLength = 64;

    // The transport empties the input queue before the handshake is written, so a poll reads past
    // only what arrives after that and before the cooler's answer: another program's reply, or a packet
    // the Vision and HydroShift LCD send unasked (L-Connect's own reader for those takes every packet
    // and keeps the ones that echo the handshake). Up to this many; L-Connect asks once a second and
    // no more, so there is no second ask.
    private const int MaxReportsPerHandshake = 32;

    // The longest a poll keeps reading for the handshake's answer. L-Connect waits 200 ms for the
    // Trinity's one answer (Galahad2TrinityDevice.ReadTimeout) and reads the Vision and HydroShift LCD
    // in 20 ms slices (ReadACommandPacket(20)) on a reader of its own, but on every one of them it asks
    // again each second, so an answer later than a second is overtaken by the next ask there too.
    private static readonly TimeSpan HandshakeTimeLimit = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The most frames a second sent to one screen on average: enough for smooth motion, and what
    /// SpaceDeck's screen pipe promises at most; a frame without a token waits, replaced by any newer one.
    /// </summary>
    public const int MostFramesPerSecond = 30;

    /// <summary>
    /// The frames sent one after another after a quiet spell: the size of the screen's token bucket,
    /// refilled at <see cref="MostFramesPerSecond"/>. A tenth of a second of the refill, so a frame that
    /// comes a timer tick late and the next on time are both sent, where a strict thirtieth-of-a-second
    /// gap held the second back until a newer one replaced it.
    /// </summary>
    public const int FrameBurst = 3;

    /// <summary>
    /// The longest one screen frame may take to write. A frame is normally a few milliseconds of
    /// packets, but each packet may take up to the transport's timeout without failing, and the fan
    /// and pump commands and the status poll wait behind the whole frame: past this, the rest of the
    /// frame is dropped, as if a write had failed, and the next complete frame puts the screen right.
    /// </summary>
    public static readonly TimeSpan FrameTimeLimit = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long no frames are sent after one that ran over <see cref="FrameTimeLimit"/>, so a struggling
    /// cooler keeps answering its status poll. The cooler shows the last whole frame meanwhile.
    /// </summary>
    public static readonly TimeSpan SlowFramePause = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How long the cooler has to answer the status request that follows a frame, from when the request is
    /// written, before the loop goes on without. The answer is what paces the frames: the next one waits for
    /// it, on the inference that a cooler which answers has taken the frame before it. Short enough that a
    /// cooler that never answers holds up the duties and the status poll by about a tenth of a second a
    /// frame. A request that takes longer than this to write is a sign that the cooler is behind, as no
    /// answer is (<see cref="UnansweredFramePause"/>). (A write, or a driver that does not take the read
    /// back, holds the loop for up to the transport's own second.)
    /// </summary>
    public static readonly TimeSpan FrameAnswerTimeLimit = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// How long no frames are sent after one that a cooler which has answered others left unanswered, or
    /// whose status request took longer than <see cref="FrameAnswerTimeLimit"/> to write: a sign that it
    /// is behind, and its USB side has been seen to hang for good under a steady stream of
    /// frames sent without waiting. A cooler that has never answered one is not held back by this.
    /// </summary>
    public static readonly TimeSpan UnansweredFramePause = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How many frames may cost the handle, without <see cref="FramesHealthyAfter"/> of working frames in
    /// between, while the cooler still answers its status, before no more are sent: each one closes the handle the readings come through, so a cooler (or a driver) that
    /// refuses them all would never be read again, though nothing else is wrong with it.
    /// </summary>
    public const int FrameFaultLimit = 3;

    /// <summary>How long no frames are sent once <see cref="FrameFaultLimit"/> is reached, before one is tried again.</summary>
    public static readonly TimeSpan FirstFrameHold = TimeSpan.FromMinutes(10);

    /// <summary>How long after each later try that failed as well. A plugin that starts again tries at once.</summary>
    public static readonly TimeSpan LaterFrameHold = TimeSpan.FromHours(1);

    /// <summary>
    /// How long frames must go out without a fault before the ones that failed no longer count: the time
    /// a reopened handle takes to count as recovered, so one good frame between two bad ones is not enough.
    /// </summary>
    public static readonly TimeSpan FramesHealthyAfter = TimeSpan.FromMilliseconds(ReopenSchedule.HealthyAfterMilliseconds);

    // A cooler that answers some frames and not others, or is slow to take the request, is logged at most
    // this often; the tally's line has the numbers.
    private static readonly TimeSpan UnansweredFrameLogInterval = TimeSpan.FromMinutes(1);

    // The most reports read while waiting for the answer after a frame: another program's may come before it.
    private const int MaxReportsPerFrameAnswer = 32;

    // The bucket counts in ticks' worth of refill: a frame costs a second's ticks and every tick of the
    // clock adds MostFramesPerSecond, so a thirtieth of a second is not rounded to whole ticks.
    private const long FrameCost = TimeSpan.TicksPerSecond;
    private const long FrameCreditLimit = FrameBurst * FrameCost;

    // A cooler woken for each frame still has its status polled no more than twice a second, since the
    // readings need no more: L-Connect asks once a second. This holds for the poll only: the cooler gets a
    // status request behind every frame as well (AwaitFrameTaken), and answered each of them at 28.6 frames
    // a second, after 27 ms on average and 49 ms at most (dev PC, 2026-12-24).
    private static readonly TimeSpan MinimumHandshakeGap = TimeSpan.FromMilliseconds(500);

    // Polls come every second; with none for this long the PC slept, and the time before the sleep says
    // nothing about the cooler after it.
    private static readonly TimeSpan PollPause = TimeSpan.FromMinutes(1);
#if ENABLE_LIGHTING

    // The ring's built-in effects need a moment between 0x83 writes, or the ring can keep showing an
    // older one (register note), and a direct look is sent at most ten times a second: enough for an
    // OpenRGB effect to move, and well inside what the screen's B packets already carry.
    private static readonly TimeSpan MinimumEffectGap = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MinimumDirectGap = TimeSpan.FromMilliseconds(100);
#endif

    // The name the cooler's sensors and controls start with. A Galahad II Vision LCD is named as Lian
    // Li sells it, "GA II LCD": every variant (280, 360, SL-INF, TL Wireless) reports the same product
    // ids, so the model is as far as the name can go, and it carries no number because the ids, not
    // the names, tell two coolers apart. Every other Galahad keeps the numbered name it has always had.
    private const string VisionName = "Lian Li GA II LCD";

    private readonly int _index;
    private readonly string _name;
    private readonly IDeviceTransport _transport;
    private readonly int _productId;
    private readonly bool _reportsCoolant;     // an LCD cooler, whose handshake reply carries the coolant
    private readonly bool _pumpFollowsMotherboard; // the pump is handed to the motherboard header
    private readonly IClock _clock;
    private readonly ILog _log;
    private readonly CoolerHandoff? _handoff;      // a Vision LCD's screen frames; null on every other cooler

    private readonly object _lock = new object();
    private long _polls;                       // polls made so far, the age of a reading (PolledReading); guarded by _lock
    private readonly int[] _target = { ChannelWriteDecision.Unassigned, ChannelWriteDecision.Unassigned };      // commanded duty %
    private readonly int[] _lastWritten = { ChannelWriteDecision.NotWritten, ChannelWriteDecision.NotWritten }; // last duty written
    private readonly DateTime[] _lastWriteUtc = { DateTime.MinValue, DateTime.MinValue };
    private readonly RpmReading[] _rpm = new RpmReading[Channels]; // last measured RPM, nothing until one is read
    private PolledReading _coolant;                        // last coolant temperature and the poll that took it, nothing when not measured

    // The cooler needs no setup writes of its own, but a re-enumerated one may have been
    // power-cycled and lost its saved look, so once the transport has reopened it, that is replayed
    // and both duties re-sent before the next write, the speeds logged for the first three
    // reconnects in an hour. Worker-thread only; the replay is registered before the worker starts.
    private readonly ReconnectSetup _reconnect;

    // Whether the first speeds of this build go unlogged: a build past the third of this controller
    // in an hour, which only a FanControl refreshing again and again makes. A logged reconnect logs
    // its speeds again. Worker-thread only after the constructor.
    private bool _firstSpeedsQuiet;

    // A run of unanswered handshakes, and each channel's run of implausible readings, logged when it
    // starts and ends (and summed up once an hour for a cooler that keeps starting them), and whether
    // any handshake has been answered, so the line when one is says which. Worker only.
    private const string HandshakeKey = "handshake";
    private readonly RunLog _runs;
    private bool _handshakeAnswered;

    // When the first of the handshakes not answered since the last answer went out; null while the last
    // one was answered. Worker only.
    private DateTime? _unansweredSinceUtc;

    // Whether the cooler is taken as not answering, and its condition as of the last tick: worker only,
    // except that any thread reads the condition.
    private bool _silent;
    private bool _silenceLogged;
    private volatile DeviceCondition _condition = DeviceCondition.Ok;

    // The last screen frame, written whole or not, for the line that says the cooler stopped answering:
    // whether it stops behind a large frame or a slow write is what that line is there to show.
    private int _lastFrameBytes;
    private DateTime _lastFrameStartedUtc;
    private DateTime _lastFrameEndedUtc;

    // What a frame that fails leaves in the log, to tell a transfer that goes wrong now and then from a
    // cooler that falls behind: frames and packets written since the last failure, and when the cooler last
    // answered a status request; and the frames since the plugin started. Worker only.
    private long _framesSinceStart;
    private long _framesSinceFailure;
    private long _packetsSinceFailure;
    private DateTime? _lastAnswerUtc;

    // When the last handshake went out; the screen's token bucket and when it was last refilled; and
    // whether the last frame failed and any has been shown, so the log says each once. Worker only.
    private DateTime? _lastHandshakeUtc;
    private long _frameCredit = FrameCreditLimit;
    private DateTime? _frameCreditUtc;
    private bool _framesFailing;
    private bool _frameFaultLogged;                // the packet that failed is in the log, once until a frame is sent
    private bool _framesShown;
    private DateTime? _framesPausedUtc;            // when frames were paused after a slow or unanswered one
    private TimeSpan _framesPause;                 // and for how long
    private bool _flatFrameTaken;                  // a flat picture was let through this pause after a slow frame
    private bool _frameAnswered;                   // the cooler has answered a frame, ever
    private bool _frameAnswerMissing;              // the log's last word is that a frame went unanswered
    private DateTime? _frameAnswerLateLoggedUtc;   // when it last said that, or that a request was slow to write
    private bool _frameAnswerFailing;              // reading an answer failed, logged once until one is read
    private readonly ScreenFrameTally _frameTally = new ScreenFrameTally();

    // Frames that cost the handle. One counts once the cooler has answered its status after it, which is
    // what tells it from a cooler that has hung, and no other frame goes out before that. Worker only.
    private bool _frameFaultPending;               // one failed, and the status has not been answered since
    private int _frameFaults;                      // counted, with no healthy spell in between
    private DateTime _frameTrialUtc;               // when the last one failed, or frames were tried again after a hold
    private DateTime? _framesHeldUtc;              // when frames were stopped for them; null while they are not
    private TimeSpan _framesHold;                  // and for how long
    private bool _framesHeldLogged;                // the log's last word is that frames are stopped
#if ENABLE_LIGHTING
    private DateTime? _lastEffectUtc;
    private DateTime? _lastDirectUtc;
    private bool _ringFailing;
    private bool _ringHandedBack;          // the ring shows L-Connect's look, so the hand-back is logged once per change of owner
#endif

    public Galahad2Controller(int index, IDeviceTransport transport, int productId, IClock clock, ILog log, LogBudgets? budgets = null)
        : this(index, transport, productId, clock, log, null, budgets) {
    }

    /// <summary>
    /// A cooler that also takes screen frames from <paramref name="handoff"/>; null for a cooler
    /// without a screen, or with nothing to show on it.
    /// </summary>
    public Galahad2Controller(int index, IDeviceTransport transport, int productId, IClock clock, ILog log, CoolerHandoff? handoff, LogBudgets? budgets = null) {
        _index = index;
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _productId = productId;
        _reportsCoolant = Galahad2Protocol.IsLcdCooler(productId);
        _name = Galahad2Protocol.HasScreen(productId)
            ? VisionName
            : string.Format(CultureInfo.InvariantCulture, "Lian Li Galahad #{0}", index + 1);
        _pumpFollowsMotherboard = Galahad2PumpSourceDecision.FollowsMotherboard(productId);
        if (_pumpFollowsMotherboard) {
            _target[PumpChannel] = MotherboardPumpTarget;
        }

        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _handoff = handoff;
        string owner = "G" + index.ToString(CultureInfo.InvariantCulture);
        _reconnect = new ReconnectSetup(_transport, _clock, LogBudgets.WindowOf(budgets, owner + " reconnects", _clock));
        for (int ch = 0; ch < Channels; ch++) {
            _rpm[ch] = new RpmReading(string.Format(CultureInfo.InvariantCulture, "G{0}:{1}", index, ch));
        }

        _runs = new RunLog(owner, _log, _clock, budgets);
        _firstSpeedsQuiet = !LogBudgets.WindowOf(budgets, owner + " builds", _clock).IsLogged();
    }

    /// <summary>The Galahad exposes two channels: the fan and the pump.</summary>
    public int ChannelCount => Channels;

    /// <summary>
    /// The Galahad's two channels - fan and pump - are both physical parts of the AIO, so both are
    /// populated, except that a pump which follows the motherboard header is not shown as a control:
    /// FanControl drives it through the header's own control. Its RPM is still reported.
    /// </summary>
    public bool IsChannelPopulated(int channel) => !IsMotherboardPump(channel);

    /// <inheritdoc />
    public IReadOnlyCollection<string> RetiredControlIds
        => _pumpFollowsMotherboard ? new[] { Describe(PumpChannel).ControlId } : Array.Empty<string>();

    /// <summary>One speed reading per channel, the fan's and the pump's, whether or not the channel is a control.</summary>
    public int FanSpeedCount => Channels;

    /// <summary>
    /// The sensor identity for a Galahad channel - fan (0) or pump (1). The ids share the stable
    /// LianLi/{index}/ch{channel} scheme so a saved curve binding survives a restart; only the names
    /// depend on the model (a binding keys on the id, so renaming never orphans it).
    /// </summary>
    public ChannelDescriptor Describe(int channel) {
        string role = channel == PumpChannel ? "Pump" : "Fan";
        return new ChannelDescriptor(
            $"LianLi/{_index}/ch{channel}/ctl",
            $"{_name} {role}",
            $"LianLi/{_index}/ch{channel}/fan",
            $"{_name} {role} RPM");
    }

    /// <summary>
    /// The identity of a channel's speed reading: the channel's own RPM identity, so a reading keeps
    /// the id and name it has always had.
    /// </summary>
    public FanSpeedDescriptor DescribeFanSpeed(int index) {
        ChannelDescriptor channel = Describe(index);
        return new FanSpeedDescriptor(channel.RpmId, channel.RpmName);
    }

    /// <summary>
    /// An LCD cooler reports one temperature, the coolant's; the Trinity reports none, so no
    /// temperature sensor is registered for it.
    /// </summary>
    public int TemperatureCount => _reportsCoolant ? CoolantTemperatures : 0;

    /// <summary>
    /// The sensor identity for the coolant temperature, keyed on the controller's index like the fan
    /// and pump, named after the cooler as they are, and given the id the HydroShift II OLED Curve
    /// gives its own coolant.
    /// </summary>
    public TemperatureDescriptor DescribeTemperature(int index) {
        return new TemperatureDescriptor(
            $"LianLi/{_index}/coolant/temp",
            $"{_name} Coolant");
    }

    /// <inheritdoc />
    public DeviceCondition Condition => _condition;

    /// <inheritdoc />
    public void ReplayOnReconnect(Func<bool> replay) => _reconnect.Register(replay);

    // ---------- FanControl-thread methods (no I/O) ----------

    /// <summary>
    /// Set the commanded duty for a channel. The worker pushes it to hardware. A pump that follows
    /// the motherboard header keeps following it: a duty for it (from a control remembered from a
    /// build that had one) is ignored.
    /// </summary>
    public void SetTarget(int channel, int duty) {
        if (IsMotherboardPump(channel)) {
            return;
        }

        lock (_lock) {
            _target[channel] = duty;
        }
    }

    /// <summary>
    /// Release a channel so the keepalive stops asserting it (used by Reset). A pump that follows the
    /// motherboard header is never released, so the command that hands it to the header keeps going out.
    /// </summary>
    public void ReleaseChannel(int channel) {
        if (IsMotherboardPump(channel)) {
            return;
        }

        lock (_lock) {
            _target[channel] = ChannelWriteDecision.Unassigned;
        }
    }

    /// <summary>Read the last measured RPM for a channel, or null until one is read or once it has not been refreshed for too many polls (<see cref="PolledReading"/>).</summary>
    public float? GetRpm(int channel) {
        lock (_lock) {
            return _rpm[channel].ValueAt(_polls);
        }
    }

    /// <inheritdoc />
    public float? GetTemperature(int index) {
        lock (_lock) {
            return _coolant.ValueAt(_polls);
        }
    }

    /// <inheritdoc />
    public float? GetFanSpeed(int index) => GetRpm(index);

    // ---------- worker-thread I/O (the only place HID is touched) ----------

    /// <summary>Push any changed-or-stale channel targets to the hardware.</summary>
    public void ApplyPending() {
        ReplaySetupIfReconnected();

        for (int i = 0; i < Channels; i++) {
            // A pump that follows the motherboard's header is handed to it before the fan is written, so a
            // fan write that keeps failing never leaves the pump on an earlier source.
            int ch = _pumpFollowsMotherboard ? Channels - 1 - i : i;
            int target;
            int lastWritten;
            DateTime lastWrite;
            lock (_lock) {
                target = _target[ch];
                lastWritten = _lastWritten[ch];
                lastWrite = _lastWriteUtc[ch];
            }

            if (!ChannelWriteDecision.ShouldWrite(
                    target, lastWritten, lastWrite, _clock.UtcNow, ChannelWriteDecision.RefreshInterval)) {
                continue;
            }

            WriteDuty(ch, target);

            DateTime writtenAt = _clock.UtcNow;
            lock (_lock) {
                _lastWritten[ch] = target;
                _lastWriteUtc[ch] = writtenAt;
            }

            // Only the first speed after the controller is set up (at start or after a reconnect) is
            // logged, to show it is being driven. Each later change and the 15-second keepalive
            // re-send are not: a curve moves the speed hundreds of times a day.
            bool logged = lastWritten < 0 && !_firstSpeedsQuiet;
            if (logged && IsMotherboardPump(ch)) {
                _log.Write(string.Format(
                    CultureInfo.InvariantCulture, "Set G{0}:pump to follow the motherboard's PWM header", _index));
            } else if (logged) {
                _log.Write(string.Format(
                    CultureInfo.InvariantCulture,
                    "Set G{0}:{1} = {2}%",
                    _index,
                    ch == PumpChannel ? "pump" : "fan",
                    target));
            }
        }

        SendScreenFrame();
        LogScreenFrameTally();
#if ENABLE_LIGHTING
        SendRingLook();
#endif
    }

    /// <inheritdoc />
    public void ForgetReadings() {
        lock (_lock) {
            for (int ch = 0; ch < Channels; ch++) {
                _rpm[ch].Forget();
            }

            _coolant = default;
        }
    }

    /// <summary>
    /// Write a handshake and decode the reply into the fan and pump RPM cache and, on an LCD cooler,
    /// the coolant temperature. A reply that answers without a coolant reading (too short, or its valid
    /// flag clear) leaves the coolant not measured rather than at its last value.
    /// </summary>
    public PollOutcome PollRpm() {
        _runs.SumUpIfDue();
        try {
            return Poll();
        } finally {
            UpdateCondition();
        }
    }

    private PollOutcome Poll() {
        if (HandshakeIsRecent()) {
            return PollOutcome.Skipped;
        }

        lock (_lock) {
            _polls++;
        }

        // Without an answer the readings stay as they were, as L-Connect leaves them, until thirty
        // polls have passed without a fresh one (PolledReading).
        if (Handshake() is not byte[] reply) {
            return PollOutcome.Skipped;
        }

        Galahad2Reading reading = Galahad2Protocol.DecodeHandshake(reply);

        List<(string Key, string? Failure, string Line)>? transitions = null;
        lock (_lock) {
            UpdateRpm(FanChannel, reading.FanRpm, ref transitions);
            UpdateRpm(PumpChannel, reading.PumpRpm, ref transitions);
            if (_reportsCoolant) {
                _coolant = new PolledReading(reading.CoolantTemperature, _polls);
            }
        }

        if (transitions != null) {
            foreach ((string key, string? failure, string line) in transitions) {
                _runs.Record(key, failure, line);
            }
        }

        return PollOutcome.Polled;
    }

    public void Dispose() {
        _runs.Flush();
        _transport.Dispose();
    }

    // The transport's word for it, unless its transfers all succeed and it is only the answers to the
    // handshake that are missing. Once the cooler is taken as not answering, its readings go at once
    // rather than after thirty polls, so no curve follows a frozen coolant, and no frame is taken for it
    // until it answers.
    private void UpdateCondition() {
        DeviceCondition condition = _transport.Condition;
        if (condition.Health == DeviceHealth.Ok && _unansweredSinceUtc is DateTime since) {
            // A clock that stepped back says nothing yet; the next handshake starts the time again.
            long unanswered = Math.Max(0, (long)(_clock.UtcNow - since).TotalMilliseconds);
            condition = DeviceCondition.Failing(unanswered, DeviceCondition.NotAnsweringAfterFailedTries, DeviceFaultReason.NoReply);
        }

        if (condition.IsSilent && !_silent) {
            ForgetReadings();
        }

        // Said to be back only once it is well again: a cooler that answers for a moment after each
        // reopen would otherwise cost two lines every half minute.
        if (condition.IsSilent && !_silenceLogged) {
            _silenceLogged = true;
            _log.WriteFault(string.Format(
                CultureInfo.InvariantCulture,
                "G{0}: the cooler is {1} ({2}), for {3} s now, so its readings are cleared and no screen frames are sent until it answers; last frame: {4}",
                _index,
                condition.Health == DeviceHealth.Missing ? "not connected" : "not answering",
                condition.Reason,
                condition.Seconds,
                DescribeLastFrame()));
        } else if (_silenceLogged && condition.Health == DeviceHealth.Ok) {
            _silenceLogged = false;
            _log.WriteFault(string.Format(CultureInfo.InvariantCulture, "G{0}: the cooler answers again", _index));
        }

        _silent = condition.IsSilent;
        _handoff?.TakeFrames(!_silent && !FramesHeld(_clock.UtcNow));
        _condition = condition;
    }

    private static string Milliseconds(DateTime? from, DateTime to)
        => from is DateTime start
            ? string.Format(CultureInfo.InvariantCulture, "{0:0} ms", (to - start).TotalMilliseconds)
            : "unknown";

    // The tail of the lines that say where frames broke off: enough to read one on its own, long after the
    // ordinary log has been written over.
    private string DescribeFramesSoFar()
        => string.Format(
            CultureInfo.InvariantCulture,
            "since the last failure: {0} frames, {1} packets; since the plugin started: {2} frames; plugin {3}",
            _framesSinceFailure,
            _packetsSinceFailure,
            _framesSinceStart,
            PluginVersion.Of(typeof(Galahad2Controller).Assembly));

    // Every failure starts the count again, logged or not.
    private void CountFramesFromHere() {
        _framesSinceFailure = 0;
        _packetsSinceFailure = 0;
    }

    private string DescribeLastFrame() {
        if (_lastFrameBytes == 0) {
            return "none";
        }

        return string.Format(
            CultureInfo.InvariantCulture,
            "{0} bytes, {1:0} ms to write, {2:0} s ago",
            _lastFrameBytes,
            (_lastFrameEndedUtc - _lastFrameStartedUtc).TotalMilliseconds,
            (_clock.UtcNow - _lastFrameEndedUtc).TotalSeconds);
    }

    // Write a handshake and read to the reply that answers it, past whatever else arrives after the
    // write. Gives up once HandshakeTimeLimit has passed as well as after MaxReportsPerHandshake
    // reports, so a stream of other reports cannot hold the tick. Null when none answers it.
    private byte[]? Handshake() {
        DateTime started = _clock.UtcNow;
        if (_lastHandshakeUtc is DateTime last && ClockSpan.Since(started, last) > PollPause) {
            _unansweredSinceUtc = null;
        }

        _lastHandshakeUtc = started;
        _unansweredSinceUtc ??= started;
        _transport.Write(Galahad2Protocol.EncodeHandshakeRequest());
        int reads = 0;
        byte lastCommand = 0;
        for (int read = 0; read < MaxReportsPerHandshake && !HandshakeTimedOut(read, started); read++) {
            byte[] reply = _transport.Read(HandshakeReplyLength);
            reads++;
            if (Galahad2Protocol.IsHandshakeReply(reply)) {
                _unansweredSinceUtc = null;
                _lastAnswerUtc = _clock.UtcNow;
                RecordHandshake(answered: true, reads, lastCommand);
                CountFrameFault();
                return reply;
            }

            lastCommand = CommandPacket.CommandOf(reply);
        }

        RecordHandshake(answered: false, reads, lastCommand);
        return null;
    }

    // A cooler with a handoff is woken for every frame it is handed, and the status is not asked for
    // on each of those ticks. A clock that stepped back counts as long ago, so the poll goes ahead.
    private bool HandshakeIsRecent()
        => _handoff != null
            && _lastHandshakeUtc is DateTime last
            && ClockSpan.Since(_clock.UtcNow, last) < MinimumHandshakeGap;

    // Send the newest frame waiting for the screen, between two status polls, as 0x0E SendJpeg in
    // B packets, and never again: the handoff gives a frame out once, and a tick sends at most one. A
    // frame that arrives while the screen's token bucket is empty stays waiting for a later tick - the
    // next frame's wake, or the one-second tick - replaced by any newer one (and is dropped if it waits
    // five seconds); one that arrives while the cooler is off the bus waits the same way, so a frame is
    // never the write that reopens the cooler. The cooler sends nothing back for a frame, so the tick
    // asks for its status behind it and waits for that (AwaitFrameTaken) before the next. A write that fails
    // costs only this frame - the next complete one puts the screen right - and is logged once until a frame
    // goes out again; the duties and the poll go on regardless. The next frame then waits until the cooler
    // has answered its status, so a frame never takes the reopened handle before the readings have had it.
    private void SendScreenFrame() {
        if (_handoff is null || _transport.IsFaulted) {
            return;
        }

        DateTime now = _clock.UtcNow;
        if (_silent || _frameFaultPending || FramesHeld(now) || !HasFrameToken(now)) {
            return;
        }

        // The black picture SpaceDeck ends with comes once when its service stops, so a pause after a slow
        // frame would lose it and leave old readings on the screen: one flat picture gets through each pause.
        bool paused = FramesPaused(now);
        if (paused && (_flatFrameTaken || _framesPause != SlowFramePause)) {
            return;
        }

        if ((paused ? _handoff.TakeFlatFrame() : _handoff.TakeFrame()) is not byte[] jpeg) {
            return;
        }

        _flatFrameTaken = paused;

        if (_framesHeldUtc != null) {
            // Tried again after a hold: how this one ends is news, though frames have failed since before it.
            _framesHeldUtc = null;
            _frameTrialUtc = now;
            _frameFaultLogged = false;
            _frameAnswerFailing = false;
        }

        _frameCredit -= FrameCost;
        DateTime? previousEndedUtc = _lastFrameBytes == 0 ? null : _lastFrameEndedUtc;
        _lastFrameBytes = jpeg.Length;
        _lastFrameStartedUtc = now;
        _lastFrameEndedUtc = now;
        IReadOnlyList<byte[]> packets = Galahad2ScreenEncoder.EncodeJpeg(jpeg);
        int written = 0;
        try {
            foreach (byte[] packet in packets) {
                // Measured from the frame's start; a clock that stepped back mid-frame reads as no time.
                if (_clock.UtcNow - now > FrameTimeLimit) {
                    PauseSlowFrames(now, cut: true);
                    return;
                }

                _transport.Write(packet);
                written++;
                _packetsSinceFailure++;
            }

            _lastFrameEndedUtc = _clock.UtcNow;
            _framesSinceFailure++;
            _framesSinceStart++;
            _frameTally.Sent(jpeg.Length, now, _lastFrameEndedUtc);

            // The check above runs only before a packet, so a frame that ran over on its last packet
            // (or its only one) is whole, but the cooler struggled all the same.
            if (_lastFrameEndedUtc - now > FrameTimeLimit) {
                PauseSlowFrames(now, cut: false);
                return;
            }
        } catch (IOException ex) {
            // A screen frame that cannot be written costs only that frame, never the duties or the
            // status poll. Only a transfer that failed is dropped here - the transports report every
            // one as an IOException, and fault their handle for the reopen themselves; anything else
            // is a bug, and reaches the controller loop's per-controller catch.
            _lastFrameEndedUtc = _clock.UtcNow;
            _framesFailing = true;
            FrameFaulted(_lastFrameEndedUtc);
            if (!_frameFaultLogged) {
                _frameFaultLogged = true;
                _log.WriteFault(string.Format(
                    CultureInfo.InvariantCulture,
                    "G{0}: packet {1} of {2} (a {3}-byte report handed to Windows as {4} bytes; frame of {5} bytes) failed {6:0} ms into the frame: {7}; {8} after the frame before; last status answer {9} before; {10}",
                    _index,
                    written + 1,
                    packets.Count,
                    packets[0].Length,
                    _transport.HandedOverLength(packets[0].Length),
                    jpeg.Length,
                    (_lastFrameEndedUtc - now).TotalMilliseconds,
                    ex.Message,
                    Milliseconds(previousEndedUtc, now),
                    Milliseconds(_lastAnswerUtc, _lastFrameEndedUtc),
                    DescribeFramesSoFar()));
                _log.Write(string.Format(
                    CultureInfo.InvariantCulture,
                    "G{0}: a screen frame could not be sent, so it was dropped (logged once until one is sent): {1}",
                    _index,
                    ex.Message));
            }

            CountFramesFromHere();
            return;
        }

        // Not before the status behind it went through as well: a failure there is the frame's too.
        AwaitFrameTaken();
        if (paused) {
            return; // let through a pause: frames are not sent again yet, and it is no healthy spell
        }

        if (!_frameFaultPending && (_framesFailing || !_framesShown)) {
            _log.Write(string.Format(
                CultureInfo.InvariantCulture,
                _framesFailing ? "G{0}: screen frames are sent again ({1} bytes in {2} packets)" : "G{0}: showing SpaceDeck's screen frames ({1} bytes in {2} packets)",
                _index,
                jpeg.Length,
                packets.Count));
            _framesFailing = false;
            _frameFaultLogged = false;
            _framesShown = true;
        }

        ForgetFrameFaults();
    }

    // The handle was lost on a frame, or on the status request right behind one.
    private void FrameFaulted(DateTime now) {
        _frameFaultPending = true;
        _frameTrialUtc = now;
    }

    // The cooler answered its status: a frame that failed before that is the frame's fault, not the sign of
    // a cooler that has hung (that one answers nothing, and is left to the reopen schedule). Too many of
    // them and frames stop, for ten minutes and then for an hour after each try that fails as well, and
    // the handle is left to the duties and the readings.
    private void CountFrameFault() {
        if (!_frameFaultPending) {
            return;
        }

        _frameFaultPending = false;
        _frameFaults++;
        if (_frameFaults < FrameFaultLimit) {
            return;
        }

        _framesHold = _frameFaults == FrameFaultLimit ? FirstFrameHold : LaterFrameHold;
        _framesHeldUtc = _clock.UtcNow;
        if (!_framesHeldLogged) {
            _framesHeldLogged = true;
            _log.WriteFault(string.Format(
                CultureInfo.InvariantCulture,
                "G{0}: {1} screen frames failed without {4:0} s of working frames in between, while the cooler still answers its status, so no more are sent and its coolant, pump and fan readings go on; one is tried again after {2:0} minutes, then every {3:0} minutes, and when the plugin starts (logged once until frames work again)",
                _index,
                FrameFaultLimit,
                FirstFrameHold.TotalMinutes,
                LaterFrameHold.TotalMinutes,
                FramesHealthyAfter.TotalSeconds));
        }
    }

    private bool FramesHeld(DateTime now)
        => _framesHeldUtc is DateTime held && ClockSpan.Since(now, held) < _framesHold;

    // A frame went out: the ones that failed before it are forgotten once frames have worked for a while.
    private void ForgetFrameFaults() {
        if (_frameFaultPending || _frameFaults == 0 || ClockSpan.Since(_clock.UtcNow, _frameTrialUtc) < FramesHealthyAfter) {
            return;
        }

        _frameFaults = 0;
        if (_framesHeldLogged) {
            _framesHeldLogged = false;
            _log.WriteFault(string.Format(
                CultureInfo.InvariantCulture, "G{0}: screen frames work again, so they are sent as before", _index));
        }
    }

    // Write a status request behind the frame just written and read to its answer, past whatever else
    // arrives before it (an answer carries no number to tie it to its request, so a late one to an earlier
    // request counts too), for up to FrameAnswerTimeLimit from when the request is
    // written: the cooler takes what it is sent in order, so it has read the frame once it answers (that it
    // does is inferred, not documented). A GA II LCD on firmware 1.6 sends nothing back for 0x0E itself,
    // though other programs read for it. The answer's readings are left to the poll, which keeps its own schedule. No answer is not a fault: the frame went
    // out, and the poll is what says whether the cooler still answers. A request that took longer than the
    // limit to write pauses the frames as no answer does, even when its answer comes. A transfer that fails
    // has faulted the transport, which reopens it on its own schedule; it counts as the frame's (FrameFaulted).
    private void AwaitFrameTaken() {
        DateTime now;
        try {
            _transport.Write(Galahad2Protocol.EncodeHandshakeRequest());
            DateTime asked = _clock.UtcNow;
            now = asked;
            for (int read = 0; read < MaxReportsPerFrameAnswer; read++) {
                // Rounded up, so a remainder under a millisecond is still waited for; a clock that stepped
                // back ends the wait.
                int left = (int)Math.Ceiling((FrameAnswerTimeLimit - ClockSpan.Since(now, asked)).TotalMilliseconds);
                if (left <= 0 || _transport.ReadIfAnswered(HandshakeReplyLength, left) is not byte[] report) {
                    break;
                }

                now = _clock.UtcNow;
                if (Galahad2Protocol.IsHandshakeReply(report)) {
                    _lastAnswerUtc = now;
                    _frameTally.Answered(_lastFrameEndedUtc, now);
                    RecordFrameAnswer(now, asked - _lastFrameEndedUtc);
                    return;
                }
            }
        } catch (IOException ex) {
            FrameFaulted(_clock.UtcNow);
            if (!_frameAnswerFailing) {
                _frameAnswerFailing = true;
                _log.WriteFault(string.Format(
                    CultureInfo.InvariantCulture,
                    "G{0}: the status after a screen frame could not be asked for or read (logged once until it is): {1}; {2}",
                    _index,
                    ex.Message,
                    DescribeFramesSoFar()));
            }

            CountFramesFromHere();
            return;
        }

        now = _clock.UtcNow;
        if (_frameAnswered) {
            PauseUnansweredFrames(now);
        }

        if (!_frameAnswerMissing && FrameAnswerLogIsDue(now)) {
            _frameAnswerMissing = true;
            _frameAnswerLateLoggedUtc = now;
            _log.Write(string.Format(
                CultureInfo.InvariantCulture,
                _frameAnswered
                    ? "G{0}: the cooler did not answer the status request after a screen frame within {1:0} ms, so no frames are sent for {2:0} s after each one like it (logged once until it answers one, and at most once a minute)"
                    : "G{0}: the cooler did not answer the status request after a screen frame within {1:0} ms; frames go on, each after such a wait (logged once until it answers one)",
                _index,
                FrameAnswerTimeLimit.TotalMilliseconds,
                UnansweredFramePause.TotalSeconds));
        }
    }

    // An answer read at now to a request that took asking to write; a clock that stepped back meanwhile
    // makes that negative, which is not slow.
    private void RecordFrameAnswer(DateTime now, TimeSpan asking) {
        _frameAnswerFailing = false;
        _frameAnswered = true;
        if (_frameAnswerMissing) {
            _frameAnswerMissing = false;
            _log.Write(string.Format(CultureInfo.InvariantCulture, "G{0}: the cooler answers after screen frames again", _index));
        }

        if (asking <= FrameAnswerTimeLimit) {
            return;
        }

        PauseUnansweredFrames(now);
        if (FrameAnswerLogIsDue(now)) {
            _frameAnswerLateLoggedUtc = now;
            _log.Write(string.Format(
                CultureInfo.InvariantCulture,
                "G{0}: the status request after a screen frame took longer than {1:0} ms to write ({2:0} ms), so no frames are sent for {3:0} s after each one like it (logged at most once a minute)",
                _index,
                FrameAnswerTimeLimit.TotalMilliseconds,
                asking.TotalMilliseconds,
                UnansweredFramePause.TotalSeconds));
        }
    }

    private bool FrameAnswerLogIsDue(DateTime now)
        => _frameAnswerLateLoggedUtc is not DateTime logged || ClockSpan.Since(now, logged) >= UnansweredFrameLogInterval;

    // A clock that stepped back since the pause began ends it (ClockSpan.Since), rather than holding
    // frames back for as long as it went.
    private bool FramesPaused(DateTime now) {
        if (_framesPausedUtc is DateTime paused && ClockSpan.Since(now, paused) < _framesPause) {
            return true;
        }

        _framesPausedUtc = null;
        return false;
    }

    // Never shortens a pause after a slow frame, in which the frame behind this may have been let through.
    private void PauseUnansweredFrames(DateTime now) {
        if (!FramesPaused(now)) {
            _framesPausedUtc = now;
            _framesPause = UnansweredFramePause;
        }
    }

    private void PauseSlowFrames(DateTime started, bool cut) {
        _lastFrameEndedUtc = _clock.UtcNow;
        _framesPausedUtc = _lastFrameEndedUtc;
        _framesPause = SlowFramePause;

        // No frames go out in the pause, so it is no healthy spell (ForgetFrameFaults).
        _frameTrialUtc = _lastFrameEndedUtc + SlowFramePause;
        if (!_framesFailing) {
            _framesFailing = true;
            _log.Write(string.Format(
                CultureInfo.InvariantCulture,
                cut
                    ? "G{0}: a screen frame took longer than {1:0} ms to write ({2:0} ms so far), so the rest of it was dropped and no frames are sent for {3:0} s (logged once until one is sent)"
                    : "G{0}: a screen frame took longer than {1:0} ms to write ({2:0} ms), so no frames are sent for {3:0} s (logged once until one is sent)",
                _index,
                FrameTimeLimit.TotalMilliseconds,
                (_lastFrameEndedUtc - started).TotalMilliseconds,
                SlowFramePause.TotalSeconds));
        }
    }

    // Refill the screen's token bucket for the time since it was last refilled, and whether it holds a
    // frame's worth. A second refills more than the whole bucket, so the time is counted up to a second,
    // and a clock that stepped back counts as long ago (ClockSpan.Since), which fills it: a frame is
    // never held back by a clock correction.
    private bool HasFrameToken(DateTime now) {
        if (_frameCreditUtc is DateTime then) {
            long elapsed = Math.Min(ClockSpan.Since(now, then).Ticks, TimeSpan.TicksPerSecond);
            _frameCredit = Math.Min(FrameCreditLimit, _frameCredit + (elapsed * MostFramesPerSecond));
        }

        _frameCreditUtc = now;
        return _frameCredit >= FrameCost;
    }

    // Once a minute while frames go out, one line of what they cost, with the frames the handoff
    // dropped meanwhile; a screen nobody draws on logs nothing.
    private void LogScreenFrameTally() {
        if (_handoff is null || !_frameTally.IsDue(_clock.UtcNow)) {
            return;
        }

        _log.Write(_frameTally.Close(_index, _handoff.TakeDroppedFrames(), _clock.UtcNow));
    }

#if ENABLE_LIGHTING
    // Send the ring's newest look handed over by the OpenRGB server, between two status polls: a
    // direct look as 0x14, at most ten a second, an effect as 0x83, at least a second apart. One that
    // is not due yet stays waiting, and a newer one replaces it there, so the ring always ends on the
    // newest. Like a frame, it waits while the cooler is off the bus, and a write that fails costs only
    // that look and is logged once until one is sent again. A ring handed back to L-Connect has its
    // look replayed as after a reconnect - by the next tick's replay, which the Lighting build
    // registered and which shows L-Connect's look now that the handoff holds none of OpenRGB's. That
    // replay writes the ring's effect again, so a hand-back is paced like an effect: one taken less than
    // a second after the last effect or hand-back stays waiting in the handoff, where any number of
    // hand-backs meanwhile are one, so a client sending nothing but hand-backs costs one replay a second.
    private void SendRingLook() {
        if (_handoff is null) {
            return;
        }

        DateTime now = _clock.UtcNow;
        if (!IsWithin(_lastEffectUtc, now, MinimumEffectGap) && _handoff.TakeHandBack()) {
            _lastEffectUtc = now;
            _reconnect.OweAgain();
            if (!_ringHandedBack) {
                _ringHandedBack = true;
                _log.Write(string.Format(CultureInfo.InvariantCulture, "G{0}: the screen ring is handed back to L-Connect's look", _index));
            }
        }

        // A pause after a slow or unanswered frame spares the cooler everything but its duties and polls.
        if (_silent || _transport.IsFaulted || FramesPaused(now) || _handoff.PeekLook() is not Galahad2RingLook look) {
            return;
        }

        bool direct = look.Mode == Galahad2RingMode.Direct;
        if (IsWithin(direct ? _lastDirectUtc : _lastEffectUtc, now, direct ? MinimumDirectGap : MinimumEffectGap)) {
            return;
        }

        _handoff.Taken(look);
        _ringHandedBack = false;
        if (direct) {
            _lastDirectUtc = now;
        } else {
            _lastEffectUtc = now;
        }

        try {
            foreach (byte[] packet in Galahad2RingEncoder.Encode(look)) {
                _transport.Write(packet);
            }
        } catch (IOException ex) {
            // A ring look that cannot be written costs only that look, never the duties or the status
            // poll; as for a screen frame, only a transfer that failed (an IOException) is dropped here.
            if (!_ringFailing) {
                _ringFailing = true;
                _log.Write(string.Format(
                    CultureInfo.InvariantCulture,
                    "G{0}: the screen ring's {1} look could not be sent (logged once until one is sent): {2}",
                    _index,
                    look.Mode,
                    ex.Message));
            }

            return;
        }

        if (_ringFailing) {
            _ringFailing = false;
            _log.Write(string.Format(CultureInfo.InvariantCulture, "G{0}: the screen ring's looks are sent again", _index));
        }
    }

    // Whether less than gap has passed since last; never when there is no last, or the clock went back.
    private static bool IsWithin(DateTime? last, DateTime now, TimeSpan gap)
        => last is DateTime then && ClockSpan.Since(now, then) < gap;

#endif
    // The first read always goes ahead, so a slow write never costs the poll its answer; every later
    // read waits on the limit. A clock that stepped back counts as within it, and the report count
    // still bounds the poll.
    private bool HandshakeTimedOut(int read, DateTime started)
        => read > 0 && ClockSpan.IsOlderThan(_clock.UtcNow, started, HandshakeTimeLimit);

    // A cooler that stops answering the handshake tends to stay that way for a while, so the log says
    // so on the change only: once when it stops, with how far the poll got and the command the last
    // report read echoed, and once when it answers - again, or for the first time when it never had.
    private void RecordHandshake(bool answered, int reads, byte lastCommand) {
        if (answered) {
            bool answeredBefore = _handshakeAnswered;
            _handshakeAnswered = true;
            if (_runs.IsFailing(HandshakeKey)) {
                _runs.Recovered(HandshakeKey, string.Format(
                    CultureInfo.InvariantCulture,
                    answeredBefore ? "G{0}: the cooler answers the handshake again" : "G{0}: the cooler answers the handshake for the first time",
                    _index));
            }

            return;
        }

        _runs.Failed(HandshakeKey, "the cooler did not answer", string.Format(
            CultureInfo.InvariantCulture,
            "G{0}: the cooler did not answer the handshake ({1} report(s) read, the last echoing command 0x{2:X2}); RPM left as it was (logged once until it does)",
            _index,
            reads,
            lastCommand));
    }

    // A reopened transport means the cooler was re-enumerated and may have come back reset (see
    // ReconnectSetup; the next poll's handshake is what reopens it). Once it is back, replay the
    // saved look (if the Lighting build registered one) and forget every last-written duty so the
    // loop that follows re-sends the fan and pump now. A throw leaves the reconnect uncompleted, so
    // the replay is retried on the next tick; a look that reports failure stays owed and is tried
    // again on its own.
    private void ReplaySetupIfReconnected() {
        if (_reconnect.Pending() is not int generation) {
            return;
        }

        _reconnect.Replay(generation);
        bool logged = _reconnect.Complete(generation);
        _firstSpeedsQuiet &= !logged;
        lock (_lock) {
            for (int ch = 0; ch < Channels; ch++) {
                _lastWritten[ch] = ChannelWriteDecision.LastWrittenAfterReconnect(logged, _target[ch]);
            }
        }

        if (logged) {
            _log.Write(string.Format(
                CultureInfo.InvariantCulture,
                "G{0} reconnected: setup replayed (transport generation {1})",
                _index,
                generation));
        }
    }

    private void WriteDuty(int channel, int duty) {
        // Fan and pump take distinct commands; the pump duty is floored inside the encoder so a
        // FanControl curve can never command a stopped pump on an AIO. A pump that follows the
        // motherboard header gets the command that hands it to the header instead of a duty.
        byte[] command;
        if (IsMotherboardPump(channel)) {
            command = Galahad2Protocol.EncodeFollowMotherboardPump();
        } else if (channel == PumpChannel) {
            command = Galahad2Protocol.EncodeSetPump(motherboardSync: false, dutyPercent: duty);
        } else {
            command = Galahad2Protocol.EncodeSetFan(_productId, motherboardSync: false, dutyPercent: duty);
        }

        _transport.Write(command);
    }

    private bool IsMotherboardPump(int channel) => _pumpFollowsMotherboard && channel == PumpChannel;

    // Caller holds _lock. Mirrors FanController: cache plausible readings, keep the last good value
    // on a garbage read, and collect each onset/recovery transition for the channel's runs (_runs).
    private void UpdateRpm(int channel, int rpm, ref List<(string Key, string? Failure, string Line)>? transitions) {
        if (_rpm[channel].Take(rpm, _polls) is (var failure, var line)) {
            (transitions ??= new List<(string, string?, string)>()).Add((RpmKey(channel), failure, line));
        }
    }

    private static string RpmKey(int channel) => "rpm " + channel.ToString(CultureInfo.InvariantCulture);
}
