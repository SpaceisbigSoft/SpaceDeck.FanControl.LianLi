using System;
using System.IO;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Tests.Fakes;
using FanControl.LianLi.Transport;
using Xunit;

namespace FanControl.LianLi.Tests.Devices;

/// <summary>
/// Where L-Connect keeps each document the plugin reads. The layout is L-Connect's own, so each
/// path is pinned exactly: a slip here reads nothing, silently.
/// </summary>
public class LConnectLocationsTests {
    private static readonly string Root = Path.Combine("data", "L-Connect 3");

    private static LConnectLocations Locations()
        => new LConnectLocations(Root, new FakeFileOwnerApi(), new DeviceCallGate(new InlineDeviceCallRunner(), new FakeDeviceCallClock(), new FakeLogger()));

    [Fact]
    public void EveryLocationSitsUnderTheDataDirectory() {
        var locations = Locations();

        Assert.Equal(Root, locations.DataDirectory);
        Assert.Equal(Path.Combine(Root, "device"), locations.DeviceDirectory);
        Assert.Equal(Path.Combine(Root, "profile"), locations.ProfileDirectory);
        Assert.Equal(Path.Combine(Root, "slv3", "config"), locations.WirelessDirectory);
    }

    [Fact]
    public void WirelessPumpSettingsAreNamedByLConnectsOwnHashes() {
        // md5("lwireless-controller") and md5("pump"), with L-Connect's fixed ".0" extension.
        Assert.Equal(
            Path.Combine(Root, "device", "137b3f244d3c5d1568121556b5b076e5", "cf82720db122ae41719df5b05503b749.0"),
            Locations().WirelessPumpSettingPath);
    }

    [Fact]
    public void WirelessFanScreenSettingsAreNamedByLConnectsOwnHashes() {
        // md5("lwireless-controller") and md5("wirelesslcd") (LWirelessController.SettingTypes.WirelessLCD, lowercased).
        Assert.Equal(
            Path.Combine(Root, "device", "137b3f244d3c5d1568121556b5b076e5", "a5692a84184f4b582184b66a7cfa4ddc.0"),
            Locations().WirelessFanScreenSettingPath);
    }

    // A per-device wireless setting is keyed by RfDevice.MacStr, lowercase hex pairs with colons:
    // md5("aa:bb:cc:dd:ee:ff") and md5("motherboardargbsync").
    [Fact]
    public void WirelessDeviceSettingsAreKeyedByTheColonSeparatedAddress() {
        Assert.Equal(
            Path.Combine(Root, "device", "6424e2dce251d76b3113dfa5a4b7d2d2", "ef7cf195f0086f46da49f61fae8af1e9.0"),
            LConnectLocations.WirelessDeviceSettingPath(Path.Combine(Root, "device"), "aabbccddeeff", "MotherboardARGBSync"));
        Assert.Throws<ArgumentNullException>(() => LConnectLocations.WirelessDeviceSettingPath(Root, null!, "MotherboardARGBSync"));
        Assert.Throws<ArgumentException>(() => LConnectLocations.WirelessDeviceSettingPath(Root, "aabbccddeef", "MotherboardARGBSync"));
    }

    [Fact]
    public void MachineLocationIsLConnectsProgramDataFolder() {
        string expected = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Lian-Li", "L-Connect 3");

        Assert.Equal(expected, LConnectLocations.Machine(new FakeLogger()).DataDirectory);
    }

    [Fact]
    public void NullArgumentsThrow() {
        var gate = new DeviceCallGate(new InlineDeviceCallRunner(), new FakeDeviceCallClock(), new FakeLogger());
        Assert.Throws<ArgumentNullException>(() => new LConnectLocations(null!, new FakeFileOwnerApi(), gate));
        Assert.Throws<ArgumentNullException>(() => new LConnectLocations(Root, null!, gate));
        Assert.Throws<ArgumentNullException>(() => new LConnectLocations(Root, new FakeFileOwnerApi(), null!));
    }
}
