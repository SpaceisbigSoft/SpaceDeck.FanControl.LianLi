using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Transport;

namespace FanControl.LianLi.Tests.Fakes;

// A throwaway stand-in for L-Connect's data directory, so no test ever reads the machine's own
// (a developer running the suite on Windows may well have L-Connect installed). Created empty;
// a test writes whatever documents it needs under Locations, and Dispose removes the lot. Every
// document in it is SYSTEM's, as L-Connect's own are, unless a test says otherwise through Owners,
// and its reads run inline.
internal sealed class LConnectDirectory : IDisposable {
    public LConnectDirectory() {
        Locations = NewLocations(Path.Combine(Path.GetTempPath(), "lianli-lconnect-" + Guid.NewGuid().ToString("N")), Owners);
        Directory.CreateDirectory(Locations.DataDirectory);
    }

    // Locations under a directory that does not exist: L-Connect was never installed.
    public static LConnectLocations Absent => NewLocations(
        Path.Combine(Path.GetTempPath(), "lianli-no-lconnect-" + Guid.NewGuid().ToString("N")), new FakeFileOwnerApi());

    public FakeFileOwnerApi Owners { get; } = new FakeFileOwnerApi();

    public LConnectLocations Locations { get; }

    // One of L-Connect's settings documents as it saves them: gzip-compressed JSON in <name>.0.
    public static void WriteGzip(string folder, string name, string json) {
        using FileStream file = File.Create(Path.Combine(folder, name + ".0"));
        using var gzip = new GZipStream(file, CompressionMode.Compress);
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        gzip.Write(bytes, 0, bytes.Length);
    }

    public void Dispose() => TempDirectory.Delete(Locations.DataDirectory);

    private static LConnectLocations NewLocations(string dataDirectory, FakeFileOwnerApi owners)
        => new LConnectLocations(dataDirectory, owners, new DeviceCallGate(new InlineDeviceCallRunner(), new FakeDeviceCallClock(), new FakeLogger()));
}
