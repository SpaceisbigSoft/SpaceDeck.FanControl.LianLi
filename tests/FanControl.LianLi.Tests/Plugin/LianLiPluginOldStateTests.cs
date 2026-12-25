using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FanControl.LianLi.Plugin;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Tests.Fakes;
using FanControl.LianLi.Tests.Protocol;
using FanControl.LianLi.Transport;
using Xunit;

namespace FanControl.LianLi.Tests.Plugin;

/// <summary>
/// An update of SpaceDeck's build over a PC that has run an earlier one: a GA II LCD numbered 1 and one
/// L-Wireless pair numbered 0, remembered in a file of the layout every version up to 2.0.184 wrote. The
/// ids FanControl binds its curves to must be the ones it already knows, whatever the scan finds and
/// however long the PC was off.
/// </summary>
public sealed class LianLiPluginOldStateTests : IDisposable {
    private const string CoolerPath = @"\\?\hid#vid_0416&pid_7395&mi_01#8&1a2b3c4d&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}";
    private const string TransmitterPath = @"\\?\usb#vid_0416&pid_8040#6&1&0&2#{dee824ef-729b-4a0e-9c14-b7117d33a817}";
    private const string ReceiverPath = @"\\?\usb#vid_0416&pid_8041#6&1&0&3#{dee824ef-729b-4a0e-9c14-b7117d33a817}";
    private const string Group = "LianLi/wa00000000001";

    // When the earlier version last built both.
    private static readonly DateTime LastRun = new DateTime(2026, 12, 24, 20, 0, 0, DateTimeKind.Utc);

    private static readonly string[] Controls = { "LianLi/1/ch0/ctl", Group + "/ctl" };

    private static readonly string[] Readings = {
        "LianLi/1/ch0/fan", "LianLi/1/ch1/fan", "LianLi/1/coolant/temp", Group + "/f0/fan", Group + "/f1/fan", Group + "/f2/fan",
    };

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "lianli-oldstate-" + Guid.NewGuid().ToString("N"));
    private readonly FakeClock _clock = new FakeClock();
    private readonly FakeLogger _log = new FakeLogger();

    public LianLiPluginOldStateTests() {
        Directory.CreateDirectory(_directory);
        _clock.Advance(LastRun - _clock.UtcNow);
        File.WriteAllText(Path.Combine(_directory, "remembered-controllers.json"), OldFile);
    }

    public void Dispose() => TempDirectory.Delete(_directory);

    // Written by the earlier version itself (f6036df), run on these three devices. It has no time it was
    // saved and no kept indices.
    private const string WrittenByTheOldVersion = """
        {"version":1,"controllers":[{"key":"\\\\?\\usb#vid_0416&pid_8040#6&1&0&2#{dee824ef-729b-4a0e-9c14-b7117d33a817}","lastSeen":"2026-12-24T20:00:00.0000000Z","kind":"WirelessTransmitter","index":0,"devices":[{"vendorId":1046,"productId":32832,"path":"\\\\?\\usb#vid_0416&pid_8040#6&1&0&2#{dee824ef-729b-4a0e-9c14-b7117d33a817}","containerId":null,"maxOutputReportLength":0},{"vendorId":1046,"productId":32833,"path":"\\\\?\\usb#vid_0416&pid_8041#6&1&0&3#{dee824ef-729b-4a0e-9c14-b7117d33a817}","containerId":null,"maxOutputReportLength":0}],
        "channels":[{"controlId":"LianLi/wa00000000001/ctl","controlName":"Lian Li UNI FAN Wireless 000001","rpmId":"LianLi/wa00000000001/f0/fan","rpmName":"Lian Li UNI FAN Wireless 000001 Fan 1 RPM","lastSeen":"2026-12-24T20:00:00.0000000Z"}],
        "fanSpeeds":[{"id":"LianLi/wa00000000001/f0/fan","name":"Lian Li UNI FAN Wireless 000001 Fan 1 RPM","lastSeen":"2026-12-24T20:00:00.0000000Z"},{"id":"LianLi/wa00000000001/f1/fan","name":"Lian Li UNI FAN Wireless 000001 Fan 2 RPM","lastSeen":"2026-12-24T20:00:00.0000000Z"},{"id":"LianLi/wa00000000001/f2/fan","name":"Lian Li UNI FAN Wireless 000001 Fan 3 RPM","lastSeen":"2026-12-24T20:00:00.0000000Z"}],
        "temperatures":[]},
        {"key":"\\\\?\\hid#vid_0416&pid_7395&mi_01#8&1a2b3c4d&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}","lastSeen":"2026-12-24T20:00:00.0000000Z","kind":"Galahad2","index":1,"devices":[{"vendorId":1046,"productId":29589,"path":"\\\\?\\hid#vid_0416&pid_7395&mi_01#8&1a2b3c4d&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}","containerId":null,"maxOutputReportLength":1024}],
        "channels":[{"controlId":"LianLi/1/ch0/ctl","controlName":"Lian Li GA II LCD Fan","rpmId":"LianLi/1/ch0/fan","rpmName":"Lian Li GA II LCD Fan RPM","lastSeen":"2026-12-24T20:00:00.0000000Z"}],
        "fanSpeeds":[{"id":"LianLi/1/ch0/fan","name":"Lian Li GA II LCD Fan RPM","lastSeen":"2026-12-24T20:00:00.0000000Z"},{"id":"LianLi/1/ch1/fan","name":"Lian Li GA II LCD Pump RPM","lastSeen":"2026-12-24T20:00:00.0000000Z"}],
        "temperatures":[{"id":"LianLi/1/coolant/temp","name":"Lian Li GA II LCD Coolant","lastSeen":"2026-12-24T20:00:00.0000000Z"}]}]}
        """;

    // As it is on a PC whose first version still showed the pump's control, before the pump was handed to
    // the board's header.
    private const string PumpControl =
        """,{"controlId":"LianLi/1/ch1/ctl","controlName":"Lian Li Galahad #2 Pump","rpmId":"LianLi/1/ch1/fan","rpmName":"Lian Li Galahad #2 Pump RPM","lastSeen":"2026-12-24T18:00:00.0000000Z"}""";

    private static string OldFile {
        get {
            int cooler = WrittenByTheOldVersion.IndexOf("LianLi/1/ch0/ctl", StringComparison.Ordinal);
            return WrittenByTheOldVersion.Insert(WrittenByTheOldVersion.IndexOf('}', cooler) + 1, PumpControl);
        }
    }

    private static LocatedDevice Cooler(string path = CoolerPath) => new LocatedDevice(0x0416, 0x7395, path, null, null, 1024);

    private static LocatedDevice[] Everything => new[] {
        Cooler(), new LocatedDevice(0x0416, 0x8040, TransmitterPath, null), new LocatedDevice(0x0416, 0x8041, ReceiverPath, null),
    };

    private (string[] Controls, string[] Readings) Start(params LocatedDevice[] located) {
        var radio = new FakeWirelessRig();
        var group = new FakeWirelessRecord(new byte[] { 0xA0, 0, 0, 0, 0, 1 }, FakeWirelessRig.MasterMac) { FanCountByte = 3 };
        byte[] list = WirelessProtocolTests.ListReply(1, group.ToBytes());
        var enumerator = new FakeEnumerator(located) {
            ConfigureTransport = (info, transport) => transport.ReplyFor = info.ProductId switch {
                0x8040 => _ => radio.MasterReply() ?? new byte[64],
                0x8041 => _ => list,
                _ => _ => CommandPacket.Build(0x81, 0x04, 0xB0, 0x0A, 0xF0, 1, 30, 5),
            },
        };
        var runtime = new PluginRuntime(_clock, new RememberedControllerFile(_directory));
        using LianLiPlugin plugin = PluginFixture.NewPlugin(enumerator, runtime, _log, _clock);
        FakeSensorsContainer container = PluginFixture.Load(plugin);
        plugin.Close();
        return (
            container.ControlSensors.Select(control => control.Id).OrderBy(id => id, StringComparer.Ordinal).ToArray(),
            container.FanSensors.Concat(container.TempSensors).Select(sensor => sensor.Id).OrderBy(id => id, StringComparer.Ordinal).ToArray());
    }

    private static void AssertSame((string[] Controls, string[] Readings) registered) {
        Assert.Equal(Controls, registered.Controls);
        Assert.Equal(Readings, registered.Readings);
    }

    // The old file still has the pump's control, from before the pump was handed to the board's header:
    // duties for it were ignored, so it goes at once while its speed reading stays.
    [Fact]
    public void AfterTheUpdate_EveryIdIsTheOneItWas_AndStaysSoAtTheNextStart() {
        AssertSame(Start(Everything));
        AssertSame(Start(Everything));
        Assert.DoesNotContain(_log.Messages, m => m.Contains("remembered controllers not read", StringComparison.Ordinal));
    }

    // Before the numbering survived time off, the path order gave the cooler 0 after thirty days.
    [Theory]
    [InlineData(31)]
    [InlineData(400)]
    public void AfterMonthsOff_EveryIdIsTheOneItWas(int days) {
        _clock.Advance(TimeSpan.FromDays(days));
        AssertSame(Start(Everything));
    }

    // A stand-in has no screen to show a picture on, so none waits for it.
    [Fact]
    public void ACoolerStoodInFor_TakesNoPictures() {
        var runtime = new PluginRuntime(_clock, new RememberedControllerFile(_directory));
        using LianLiPlugin plugin = PluginFixture.NewPlugin(new FakeEnumerator(Everything) { FailOpen = true }, runtime, _log, _clock);
        _ = PluginFixture.Load(plugin);

        runtime.Coolers.For(1).OfferFrame(new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });

        Assert.Equal(1, runtime.Coolers.For(1).TakeDroppedFrames());
        Assert.Null(runtime.Coolers.For(1).TakeFrame());
        plugin.Close();
    }

    [Fact]
    public void ACoolerThatIsNotThereAtTheStart_OrOnAnotherPort_KeepsItsNumber() {
        // Stood in for, it still has every sensor the file gives it, the pump's dead control included.
        (string[] controls, string[] readings) = Start(Everything.Skip(1).ToArray());
        Assert.Equal(new[] { "LianLi/1/ch0/ctl", "LianLi/1/ch1/ctl", Group + "/ctl" }, controls);
        Assert.Equal(Readings, readings);

        string moved = CoolerPath.Replace("8&1a2b3c4d", "7&99887766", StringComparison.Ordinal);
        AssertSame(Start(new[] { Cooler(moved) }.Concat(Everything.Skip(1)).ToArray()));
    }
}
