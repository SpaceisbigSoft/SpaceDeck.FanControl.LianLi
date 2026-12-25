# SpaceDeck.FanControl.LianLi — SpaceDeck's FanControl plugin for Lian Li

This repository (`SpaceisbigSoft/SpaceDeck.FanControl.LianLi`, renamed from `SpaceisbigSoft/FanControl.LianLi` on
2026-11-26) is a fork of [lewisgibson/FanControl.LianLi](https://github.com/lewisgibson/FanControl.LianLi)
(MIT, Copyright (c) 2026 Lewis Gibson) maintained for [SpaceDeck](https://github.com/SpaceisbigSoft/SpaceDeck), a
Windows hardware monitor. Upstream does all the hard work; this fork adds what SpaceDeck needs and offers every
general fix back upstream.

## Branches

- `main` mirrors upstream's `main`. Nothing of ours is committed to it.
- `upstream-pr/*`: one small fix each, started from upstream's `main`, offered upstream as a pull request.
- `spacedeck`: what SpaceDeck ships, upstream plus SpaceDeck's changes. Each upstream release tag is merged in
  (merged, not rebased, so released builds stay reachable). Merged so far: v1.1.50 (2026-12-24: numbering that
  survives months off, hourly limits on what a failing device logs, the original Uni Hub), and v1.1.47 (2026-11-30), which carries
  upstream's own fix for the LCD coolers' single HID interface and coolant temperature (148248f, from our upstream
  pull request #47) in place of this fork's earlier commits for the same thing.

## What SpaceDeck's build is

- The upstream **Lighting** variant, built as `FanControl.LianLi-SpaceDeck.dll`, version 2.0.x.
- The plugin's Name stays `Lian Li Uni (Lighting)` and every sensor id stays upstream's, so FanControl curves bound
  to the upstream Lighting build stay bound (FanControl keys a binding as `<plugin Name>/<sensor id>`).
- It also sends its readings to SpaceDeck's collector when one is installed (see "Readings into SpaceDeck").
- The plugin type stays `FanControl.LianLi.Plugin.LianLiPlugin`, so the plugin's copy guard sees this build and an
  upstream build as copies of one plugin and lets only one of them drive the devices (the higher version: this one).
- In the code, the fork adds two folders to the Plugin layer, `OpenRgb/` and `SpaceDeck/`, and three Transport
  adapters for their pipes, service query and socket (`WindowsNamedPipeApi`, `WindowsServiceControlApi`,
  `WindowsLoopbackListenerApi`). `AGENTS.md` and `.claude/rules/dotnet-architecture.md` describe where they sit.

## The Galahad II LCD's pump follows the motherboard header

The hand-over was tested on `0x7395` only. `0x7391`, the other id of the same cooler, gets the same command
**untested**: if it does not know the command, its pump should run at full speed (below); look at the pump's speed once
after installing.

On a Galahad II Vision LCD (`0x0416:0x7391` and `0x7395`) this build hands the pump to the motherboard's PWM
header instead of driving it over USB. It sends the cooler's set-pump command with the source byte at "follow the
motherboard" (`01 8A 00 00 00 02 01 64`) on the first tick after the cooler opens, again after every reconnect, and
again every 15 seconds on the keepalive. The duty in that packet is 100%, so a cooler that ignored the source byte
would run its pump at full speed, never slow. The plugin registers no pump control for it; the pump RPM and the
coolant temperature sensors stay, and the cooler's fan channel is a control as upstream. Every other cooler, the
Galahad II Trinity included, is driven exactly as upstream.

Why: a pump duty set over USB persists in the cooler across a full power cut, and the cooler has no thermal failsafe
of its own (measured on the Trinity, upstream issue #30, see `docs/protocol.md`). If FanControl or the plugin stops,
a USB-driven pump holds its last duty however hot the CPU gets. A pump that follows the header keeps following the
board, and its BIOS curve, whatever happens to FanControl.

What to set:

- In FanControl, put a curve on the motherboard's **Pump Fan** header control (the one the cooler's pump PWM lead is
  plugged into), with a minimum of 60%. The `Lian Li Galahad #1 Pump` control that an upstream build showed is gone;
  a curve bound to it no longer drives anything and can be deleted.
- In the BIOS, leave that header on a safe value (a fixed high duty, or a curve that reaches full speed well before
  the CPU's limit). It is what the pump follows when FanControl is not running.
- Put the radiator fans on a FanControl **mix** curve that takes the higher of the coolant's and the CPU's
  temperature. When the cooler stops answering, its coolant temperature goes away and FanControl lets go of every
  control that follows it alone, so those fans stay at whatever speed they had.
- If the pump ever runs too slow, set the motherboard Pump Fan header to 100% (in FanControl, or in the BIOS).

## Readings into SpaceDeck

This build also sends what it has registered with FanControl to SpaceDeck's collector, so SpaceDeck shows the
coolant temperatures, fan and pump speeds and fan duties next to its own sensors. Readings only: nothing on the pipe
is ever a command, nothing the collector could send is read (the pipe is write-only from the plugin's side), and the
plugin never reaches a device for it. FanControl, through the plugin, does all fan control, exactly as without it.

- **What is sent.** Every fan sensor (RPM), temperature sensor (degrees C) and control (the duty FanControl is
  applying, as the control last recorded it) the plugin registered, under its FanControl id (without the plugin's
  Name), grouped into one device per controller, cooler or wireless fan group: the id up to its second slash
  (`LianLi/1` for `LianLi/1/coolant/temp`, `LianLi/wa1b2c3d4e5f6` for a wireless group), named for what its readings'
  names share (`Lian Li GA II LCD`, `Lian Li Galahad #2`, `Lian Li UNI FAN TL V2 Wireless d4e5f6`), a `cooler` for a
  Galahad or HydroShift and `fans` otherwise. A `hello` line on connecting, the catalog after it and again whenever
  the set changes, and the values once a second, nulls for values FanControl has not updated for five seconds.
- **Where.** The local pipe `\\.\pipe\SpaceDeck.Plugins`, hosted by the collector's Windows service
  (`SpaceDeckCollector`), in the protocol SpaceDeck documents in its `docs/PLUGIN-PIPE.md`. The plugin connects from a
  thread of its own (`SpaceDeckPublisher`), never from FanControl's calls: 250 ms to connect, then a gap doubling
  from one second to thirty while the collector is away; a write that blocks for five seconds drops the connection.
  It logs the first failure of each run and each connection, not every try.
- **How each end checks the other.** The plugin connects as a write-only client at the identification level, so the
  collector can see who it is but never act as it, and before writing anything checks that the pipe's server
  (`GetNamedPipeServerProcessId`) is the `SpaceDeckCollector` service's own process (`QueryServiceStatusEx`, asking
  only for the query-status right), asked both before the connect and again after it, so a service that stopped in
  between cannot have left its process id to another program's pipe; any other server is disconnected without a
  word. The collector, for its part,
  checks that the client is `FanControl.exe` or `FanControl.Service.exe` in a folder only administrators can write
  to, and disconnects anything that breaks its rules, which the plugin keeps to in one place each (`SpaceDeckText`
  for ids and names, `SpaceDeckDeviceGrouping` for the devices, `SpaceDeckPipeEncoder` for the lines).
- **Without SpaceDeck.** On a PC without SpaceDeck's collector (no `SpaceDeckCollector` service) the plugin logs one
  line and goes on asking Windows for the service, at most every thirty seconds, so SpaceDeck can be installed, or
  updated (which removes the service for a moment), while FanControl runs. Whatever fails here - the catalog, a
  capture, the pipe - is logged and costs only the readings.
- **Whether the coolers answer.** See "A cooler that stops answering".

The plugin also logs when FanControl itself stalls: `FanControl did not update the plugin for 4200 ms` for each gap
of more than three seconds between two updates, at most twenty an hour (`UpdateGapDecision`). A PC that slept makes
one as well; a refresh does not.

In the code: the SpaceDeck-only Plugin-layer types are in `src/FanControl.LianLi/SpaceDeck/` (namespace
`FanControl.LianLi.SpaceDeck`); the two native calls are the Transport adapters `WindowsNamedPipeApi` and
`WindowsServiceControlApi`, behind `INamedPipeApi` and `IServiceControlApi`, and every write is bounded by the same
`IDeviceCallRunner` the device transfers use. Beyond upstream's permitted exception swallows this adds the
publisher's own thread (a thread the plugin starts itself) and two guards at the composition root, around preparing
the catalog in `Load` and capturing the values in `Update`, in the same spirit as the opt-in lighting path. FanControl
creates a new plugin object on every refresh, so each object is one connection with its own `instance` id; the
collector keeps its catalog across them.

## A cooler that stops answering

A cooler's USB side can hang: Windows still lists it and still opens it, but no transfer on it ever completes, and
closing FanControl does not help (restarting the device in Windows does). The pump of a Vision LCD is not affected,
since it follows the motherboard's header. The plugin goes on trying the cooler, says so, and stays out of the way:

- **The tries.** A handle that faults is reopened at once, then after a gap that doubles from five seconds to thirty
  (`ReopenSchedule`, shared by the HID and the WinUSB transport). An open that succeeds no longer ends that: only a
  transfer that succeeds ten seconds or more after the open, with no fault in between, does. One that takes writes at
  a try and fails after them is tried every five seconds, so it still gets its speeds. Between two tries the fans and
  the pump hold their last speed, or follow the header or the hub's own control. A cooler that opens and
  fails again has its handles closed at once, so Windows can restart it while FanControl runs. Nothing is sent to it
  but the duties and the status request it is sent anyway. The plugin never resets or
  restarts a cooler.
- **The state.** `recovering` for the first moments, which is what a wake looks like. After fifteen seconds and three
  failed tries, `notAnswering`, or `missing` when Windows has no such device; `notAnswering` too when the transfers
  succeed but the status request has gone unanswered for fifteen seconds. The readings are then cleared at once, so
  no curve follows a frozen coolant temperature, and screen frames are neither taken nor allowed to wake the cooler's
  loop until it answers a read.
- **One recovery after error 31 (an experiment).** Every hang of a Vision LCD so far began with one write that
  failed with error 31. So after such a write both handles are closed and nothing is sent for three seconds; then the
  first try asks for the status (0x81) with `WriteFile`, and if that brings no answer, the next one asks with
  `HidD_SetOutputReport`, which should go over the control endpoint, and then with `WriteFile` once more. Each request and what came of it
  is a line in `plugin-faults.log`. Then the tries go on as above. At most three an hour. Whether any of it cures a hang is not known: nothing a HID program can call resets a stuck
  endpoint by itself, as far as Microsoft documents. No other device gets this.
- **On the pipe.** One line for every Galahad II and HydroShift LCD in the catalog, on connecting, with the values
  after a change, and every thirty seconds; at most one a second, so with the values at most two:

  ```json
  {"t":"health","devices":[{"id":"LianLi/1","state":"notAnswering","seconds":420,"reason":"write-timeout"}]}
  ```

  `state` is `ok`, `recovering`, `notAnswering` or `missing`; `seconds` is how long ago the cooler stopped answering
  (0 when it answers); `reason`, left out when the state is `ok`, is `write-timeout`, `read-timeout`,
  `transfer-failed`, `open-failed`, `not-found` or `no-reply`. A collector that does not know the line ignores it.
- **In the log.** The first error, the first reopen, one line when the cooler is taken as not answering (with the
  first error, the last good transfer, and the last screen frame's size and write time), a summary after ten minutes,
  after an hour and then hourly, and one line when it is back. The lines that say it stopped and that it is back, and
  the one that says where a screen frame broke off, are also kept in `plugin-faults.log` beside `plugin.log` (256 KB, and one previous file), which the ordinary log's
  rotation does not reach.
- **How it is plugged in matters.** See "The cooler's screen freezes" in `docs/troubleshooting.md`.
- **The wireless dongles** are tried the same way. Unlike a cooler they do get reset, as L-Connect does it: a
  dongle that failed five writes in a row (or read nothing five times, whatever the other one answers) is reset
  through the other one. Only tries of
  the dongle itself count (a transfer, or a reopen that failed), not the transfers refused between two tries, so a
  dongle with a passing fault is not reset. A dead one is reset after about thirty-five seconds, and is then tried
  again within five. Each reset is a line in the log, so a dongle that stays dead costs about one a minute.

## The GA II LCD's screen

SpaceDeck can show one of its dashboards on a Galahad II Vision LCD's own 480x480 screen (`0x0416:0x7391` and
`0x7395`). The app draws the frame, the collector passes it on, and this build sends it to the cooler, because the
plugin is the only program that opens the cooler. Only pictures: nothing on the screen pipe is a fan, pump or
lighting command, and the plugin builds every USB packet itself; the only bytes from the pipe that reach the cooler
are a JPEG's.

- **The catalog.** The cooler's hardware entry in the `catalog` line carries
  `"screen":{"width":480,"height":480,"format":"jpeg"}`, so SpaceDeck's Settings can list it under "Cooler screens".
  No other device has one.
- **Where.** The local pipe `\\.\pipe\SpaceDeck.Screen`, hosted by the collector's service, in the binary framing of
  SpaceDeck's `docs/SCREEN-PIPE.md`. The plugin connects from a thread of its own (`SpaceDeckScreenClient`) as a
  read-only client at the identification level, checks that the server is the `SpaceDeckCollector` service's process
  (asked before the connect and again after it, as the publisher does) before reading anything, and connects with the publisher's timing (250 ms, then a gap doubling from one second to
  thirty). Nothing is ever written to it. It starts only when the readings are sent and a Vision LCD is registered,
  and with no `SpaceDeckCollector` service it goes on asking for it, as the publisher does.
- **What is checked.** Every message (`SpaceDeckScreenDecoder`): the `SDSF` magic, version 1, kind 1, an id of 1 to
  128 characters by the catalog's id rule, a payload of 1 byte to 256 KiB that starts `FF D8` and ends `FF D9`, and no
  more than 30 messages a second on average (a burst of 60). A message that breaks a rule drops the connection; a frame
  for a device without a screen is ignored. Each kind of failure is logged once per plugin object.
- **How a frame reaches the screen.** The client puts the frame in the cooler's slot (`CoolerHandoff`, one per cooler
  for the life of the process): a newer frame replaces the one waiting, nothing queues, and one that has waited five
  seconds is dropped. Handing it over wakes that cooler's loop alone, which sends it after the duties and before the
  status poll, as 0x0E SendJpeg in 1024-byte B packets (report 0x02) of 1013 payload bytes each (`Galahad2ScreenEncoder`), at most
  one a tick and never twice. The frames a cooler is sent are rationed by a token bucket of 3, refilled at thirty a
  second (on the injected clock; a clock that steps back fills it): a frame with a token goes out at once, so frames
  at up to thirty a second that come a timer tick early or late are all sent, and one without a token waits for a
  later tick, replaced by any newer one. A strict thirtieth of a second between frames held back each frame that came
  a little early until the next replaced it. A frame is sent between two ticks' duties, so it delays a fan or pump
  write by one frame's transfer plus the status request behind it and the wait for its answer (below). A frame still
  being written after 1 s has the rest of its packets dropped, and the cut comes only between packets, so a frame's
  transfer takes about 1 s plus one bounded HID write at worst; the request is one more bounded write, and the wait is
  up to 100 ms. Since a frame wakes the loop, the status poll runs at most every half second however often the loop is
  woken; that holds for the poll only, since the cooler gets a status request behind every frame as well. A frame is
  never the write that reopens a cooler that is off the bus: it waits (and expires) instead. While the cooler
  does not answer, frames are dropped as they come.
- **1024-byte packets only.** The dev PC's cooler (0x7395, firmware 1.6) hung on USB five times on 2026-12-24 with
  moving pictures in 1024-byte B packets (report 0x02), the fifth time with the wait below in place, and the times in
  the log suggest that a packet in the middle of a frame fails. 512-byte C packets (report 0x03) are no way out: on
  2026-12-25 the same cooler took about 1,500 frames in them, at one and at 23 a second, with every status request
  answered, and showed its own logo throughout. The hang has no known cure. When a frame breaks off, `plugin.log` and
  `plugin-faults.log` say at which packet, after how many ms and with which Windows error, how long after the frame
  before and the last status answer, how much went out since the last failure, how many frames since the plugin
  started, and the plugin's version. When it is the status request right behind a frame that fails, they say that
  instead.
- **A cooler that refuses frames.** A frame that fails costs the handle the readings come through. So the next frame
  waits until the cooler has answered its status, and after three failed frames in a row (with no ten good seconds in
  between), each with the status answered after it, no more are sent: the coolant, pump and fan readings and the duties go
  on, and the cooler keeps the last picture it got. One frame is tried again after ten minutes and then an hour after each try
  that failed, and frames start afresh with the plugin. It is logged once, in both logs, and so is the end of it. A cooler
  that answers no status either has hung, and is handled as in "A cooler that stops answering".
- **Waiting for the cooler.** The cooler sends nothing back for a frame (listened to on the dev PC, `0x7395` firmware
  1.6, 2026-12-24: 40 seconds of frames, status replies only), though lian-li-linux and CaseHUD read for an answer. So
  behind each frame the plugin sends the status request (0x81), which the cooler does answer, and waits up to 100 ms
  from when the request is written for that before it sends anything else, reading past other reports. The next frame
  thus waits for the answer; that a cooler which answers has finished with the frame before it is an inference, not
  documented. Measured on the dev PC (2026-12-24): 28.6 frames a second, every one answered, 27 ms on average and 49 ms
  at most. **It paces the frames; it does not prevent the USB hang.** With frames sent blind (until 2.0.180) the cooler's
  USB side hung four times within 18 hours of moving pictures at 24 to 30 a second (2026-12-24); with this wait
  (2.0.183) it hung again the same evening, after about 192,800 answered frames. An earlier hang (2026-12-18) had the
  same time-out and the same cure. The cause is not known. A missing answer is not an error, since the status
  poll says whether the cooler answers; but once it has answered behind a frame, one it leaves unanswered stops frames
  for a second, and so does a status request that takes longer than 100 ms to write, even when its answer comes. A
  cooler that never answers is sent them all, each after its wait. The readings in these answers are not used: the poll
  keeps its own schedule.
- **What it costs.** Once a minute while frames are sent, `plugin.log` has one line per cooler (`ScreenFrameTally`):
  `G0: screen frames in the last minute: 1740 sent, 12 dropped before sending (replaced by a newer one or expired),
  21.4 ms average and 48.0 ms longest to write one, 38211 bytes average, 1740 answered after 9.8 ms on average and 31.0
  ms at most`. A screen nobody draws on logs nothing.
- **When the pictures stop.** The cooler keeps showing the last picture it was sent (measured on `0x7395`, firmware
  1.6: five minutes and more), so when SpaceDeck stops drawing - or FanControl, the plugin or the collector stops -
  old readings may stay on the screen until something else draws there or the cooler loses power. A
  frame write that fails costs only that frame (the next complete one puts the screen right) and is logged once until
  one is sent again; the duties and the status poll go on once the handle is reopened. A frame that took more than 1 s (cut, or whole
  but slow on its last packet) stops frames for 15 s, but for one picture of a single flat color (the black one the collector
  ends with, `FlatPicture`), while the last picture stays, logged once until one is sent: `G0: a screen frame took longer than 1000 ms to write (1200 ms so far), so the
  rest of it was dropped and no frames are sent for 15 s (logged once until one is sent)`. Commands that could change the cooler for good
  (0x0F upload, 0x8E reset, 0x0D streaming, 0x0C test mode) are never sent.

In the code: the reading thread is another thread the plugin starts itself, and the frame write is guarded in
`Galahad2Controller` like the opt-in lighting path, a failure costing only the frame. The read-only pipe connection is
the `WindowsNamedPipeApi` adapter's, behind `INamedPipeApi.TryConnectForReading`.

## Lighting through OpenRGB

This build (the Lighting variant) also serves the Galahad II Vision LCD's screen ring - the twelve LEDs round the
screen - to [OpenRGB](https://openrgb.org) through OpenRGB's own SDK network protocol, so OpenRGB can set it beside
everything else it drives. The plugin stays the only program that opens the cooler.

**When it runs.** The server starts by itself whenever a Galahad II Vision LCD is registered and there is no switch for
it yet. It listens on this PC only (`127.0.0.1`, port 6743), takes colours for the ring and nothing else, sends out
nothing but the ring's description, and cannot reach a fan, the pump or the screen. Any program on this PC may connect,
four at once at most, so four idle ones can keep OpenRGB out until they leave.

**Connecting OpenRGB.** In OpenRGB, open **Settings → SDK Client**, add the server `127.0.0.1` port `6743`, and
connect. The cooler appears as a device named `Lian Li GA II LCD` (type Cooler) with one zone, `Screen ring`, of 12
LEDs. The port is 6743, not OpenRGB's own 6742, so OpenRGB's own SDK server can run beside it. The plugin log says
`OpenRGB: SDK server listening on 127.0.0.1:6743` once it is up.

- **Modes.** Direct (one colour per LED, sent as 0x14 SetLEDColors on the screen path), Off, Static, Breathing,
  Rainbow, Rainbow Morph, Runway and Meteor (the cooler's own effects, sent as 0x83 SetPumpLighting). Speed and
  brightness are 0 to 4, the cooler's own scale; Static, Breathing, Runway and Meteor take 1 to 4 colours of their
  own; Rainbow, Runway and Meteor go left (counter-clockwise) or right (clockwise). Every 0x83 is sent with the scope
  byte at outer (1). ll-control reported that on the Vision only outer or all light the ring; on the dev PC
  (`0x7395`, firmware 1.6) inner, which L-Connect and upstream's Lighting build write, lights it too.
- **Back to L-Connect's look.** The last mode, `L-Connect`, puts no look of its own on the ring: picking it hands the
  ring back to the look L-Connect saved for it. L-Connect saves the LCD coolers' looks under their model name
  (`Galahad2LCD`, `Galahad2LCDV2`), not their device path, and since v1.1.47 the reader finds them there. The plugin forgets the OpenRGB look, and the cooler's worker replays
  L-Connect's lighting as it does after a reconnect (on its next tick; the log says `G<n>: the screen ring is handed
  back to L-Connect's look`, once each time the ring changes hands). The replay rewrites the ring's effect, so it is
  paced like one: at most once a second, any hand-backs in between folded into one. "Save to device" on it also removes the cooler's entry from `openrgb-looks.json`, so
  L-Connect's look stays after FanControl restarts; without saving, a restart shows the saved OpenRGB look again. When
  L-Connect saved no ring look for the cooler (or one that follows a live sensor), the ring keeps what it shows.
- **How a command reaches the ring.** Nothing a client sends is written to the cooler as it is: a command only
  changes the server's view of the ring, which hands the resulting look to the cooler's own worker thread through the
  same slot as the screen frames (`CoolerHandoff`, newest wins), and the worker builds the packets itself
  (`Galahad2RingEncoder`). An effect is written at least a second after the last one (several in quick succession
  can leave the ring on an older one), a Direct update at most ten times a second; one that is not due yet waits,
  replaced by any newer one. A write that fails costs only that look, and is logged once until one is sent again.
- **Saving.** OpenRGB's "Save to device" (SAVEMODE) keeps the look in `openrgb-looks.json` beside
  `remembered-controllers.json` in `%LOCALAPPDATA%\FanControl.LianLi` (or the SYSTEM profile's, when FanControl
  runs as its service). A saved look - and, until FanControl restarts, the last look set through OpenRGB - is shown
  again at each start and after every reconnect instead of L-Connect's saved ring; L-Connect's fan light is still
  replayed. A file that is missing, locked or corrupt is logged and L-Connect's ring is replayed as before. A save
  that changes nothing writes nothing; the file is written at most once every two seconds (a save that comes sooner
  is kept and written by the next one, or when the server stops), and saving is logged at most once a minute.
- **Protocol.** The server speaks SDK protocol versions 0 to 6, agreeing on the lower of the client's and 6, and
  describes the controller in the layout of the agreed version (checked field by field against lian-li-linux's
  server). It answers REQUEST_CONTROLLER_COUNT, REQUEST_CONTROLLER_DATA (in the version the request asks for),
  REQUEST_PROTOCOL_VERSION, SET_CLIENT_NAME and the profile and plugin list requests (empty), and acts on
  UPDATELEDS, UPDATEZONELEDS, UPDATESINGLELED, SETCUSTOMMODE, UPDATEMODE and SAVEMODE. UPDATEZONEMODE (version 6) is
  taken and ignored once its controller is checked: the ring's one zone has no modes of its own. Any other packet is
  ignored, as OpenRGB's own server ignores one. The controller list is fixed for the life of a server: the plugin
  starts one per plugin object (Load) and stops it at Close, so a FanControl refresh disconnects the clients and
  OpenRGB reconnects to the new one by itself; DEVICE_LIST_UPDATED therefore never falls due.
- **Treated as hostile.** The listener is on the loopback address only, but it may run as LocalSystem (inside
  `FanControl.Service`) and any program on this PC can connect. So: at most 4 clients (another is closed as it
  connects), a packet is at most 64 KiB and must arrive whole within 10 seconds of its first byte, and every packet
  must decode exactly - its size fields, no bytes left over, a controller, zone, LED and mode the ring has, the
  mode's own name, colour mode, colour count and direction. Anything else closes that client; each kind of failure
  is logged once per server. A client must send its first packet within 10 seconds of connecting (OpenRGB sends one
  at once); after that an idle client stays connected, as OpenRGB's clients do. The names clients give are logged for
  the first 8 clients per server only. A connection that fails before it is accepted is logged once and costs only
  itself: the listener waits 250 ms and listens on.

In the code: the OpenRGB types are in `src/FanControl.LianLi/OpenRgb/` (namespace `FanControl.LianLi.OpenRgb`,
Plugin layer); the sockets are the Transport adapter `WindowsLoopbackListenerApi`, behind `ILoopbackListenerApi`.
The server's threads are threads the plugin starts itself. In `Galahad2Controller` a ring look (or a screen frame)
whose write fails with an `IOException`, the transports' one type for a failed transfer, costs only that look and
is logged once until one is sent; any other exception reaches the controller loop's per-controller catch.

## Building

The `SpaceDeck build` workflow (`.github/workflows/spacedeck.yaml`) runs on every push to `spacedeck`: format check,
the standard and Lighting test suites with upstream's full-coverage gate, then the shipped DLL as a zip with this
file, the licence and the third-party notices. It never publishes a release.

- **Tests and the shipped DLL run apart.** The tests run in one job; the DLL is built in a second job, on a fresh
  runner, that restores only the plugin project. The test packages (xunit, coverlet, whose MSBuild tasks run during
  the build) never run where the DLL SpaceDeck installs into a SYSTEM service is built.
- **Actions are pinned by commit SHA**, with the release tag in a comment beside each, so a moved tag cannot change
  what runs. Dependabot bumps both.
- **Version.** `2.0.<run number>`. GitHub keeps the run number per workflow file: if `spacedeck.yaml` is ever renamed,
  or deleted and re-created, it starts again at 1, so raise the minor then (`2.1.x`), or the new builds would rank
  below copies already installed and the copy guard would leave the old one driving the devices.
- **Upstream's own workflows here.** `lint.yaml` and `security.yaml` run on `spacedeck` as well as `main`, and with
  `build.yaml` they pin their actions by commit and keep no credentials in the checkout; the secret scan hides what it
  finds. `release.yaml` does nothing outside upstream's repository. `dependabot-auto-merge.yml` is deleted: a person
  merges every update here.

## Installing

FanControl must be installed in a folder only administrators can write to, such as
`C:\Program Files (x86)\FanControl`. FanControl's service runs every plugin as SYSTEM, so a Plugins folder a standard
user can write to lets that user run code as SYSTEM, by dropping a DLL there. The plugin checks the Plugins folder's
permissions once per start; when anyone but SYSTEM, Administrators and TrustedInstaller owns it or can change it, or it
is a link, it logs a warning and renames and deletes nothing there (see `docs/deployment.md`). The same goes for a file
in a subfolder of which that is true.

1. Close FanControl.
2. Move any other copy of the plugin (for example `Plugins\FanControl.LianLi.Lighting.dll`) **out of FanControl's
   Plugins folder**, to a backup folder elsewhere: FanControl loads every `FanControl*.dll` anywhere under Plugins.
3. Unblock the downloaded DLL (right-click → Properties → Unblock).
4. Start FanControl, open the menu, **Install plugin**, and pick `FanControl.LianLi-SpaceDeck.dll`.
5. Check `%LOCALAPPDATA%\FanControl.LianLi\plugin.log` (or, when FanControl runs as its service,
   `C:\Windows\System32\config\systemprofile\AppData\Local\FanControl.LianLi\plugin.log`).

To go back: close FanControl, remove `Plugins\LianLi-SpaceDeck\`, put the backup copy back.

## Licence

MIT, as upstream: see `LICENSE`. SpaceDeck's additions are MIT too.
