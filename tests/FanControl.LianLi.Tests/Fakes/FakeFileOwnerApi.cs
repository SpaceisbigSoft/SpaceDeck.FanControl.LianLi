using System;
using System.Collections.Generic;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Transport;

namespace FanControl.LianLi.Tests.Fakes;

/// <summary>
/// Owners and reparse points a test sets by path; every other path is owned by SYSTEM and is no
/// reparse point, as L-Connect's own files are. Set up before the code under test runs, then only read.
/// </summary>
internal sealed class FakeFileOwnerApi : IFileOwnerApi {
    public const string SystemSid = "S-1-5-18";
    public const string AdministratorsSid = "S-1-5-32-544";
    public const string TrustedInstallerSid = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    public const string UserSid = "S-1-5-21-1004336348-1177238915-682003330-1001";

    public Dictionary<string, string> Owners { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> ReparsePoints { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Thrown for the path it names instead of an answer, when set.</summary>
    public KeyValuePair<string, Exception>? Fails { get; set; }

    /// <summary>A guard over <paramref name="root"/> asking <paramref name="owners"/> (everything SYSTEM's when null), whose reads run inline.</summary>
    public static LConnectDocumentGuard Guard(string root, FakeFileOwnerApi? owners = null)
        => new LConnectDocumentGuard(root, owners ?? new FakeFileOwnerApi(), new DeviceCallGate(new InlineDeviceCallRunner(), new FakeDeviceCallClock(), new FakeLogger()));

    public bool IsReparsePoint(string path) {
        ThrowIfFailing(path);
        return ReparsePoints.Contains(path);
    }

    public string OwnerOf(string path) {
        ThrowIfFailing(path);
        return Owners.TryGetValue(path, out string? owner) ? owner : SystemSid;
    }

    // The L-Connect readers never ask this; every path allows SYSTEM alone, fully.
    public IReadOnlyList<KeyValuePair<string, int>> AllowedAccessOf(string path) {
        ThrowIfFailing(path);
        return new[] { new KeyValuePair<string, int>(SystemSid, 0x1F01FF) };
    }

    private void ThrowIfFailing(string path) {
        if (Fails is KeyValuePair<string, Exception> fails && string.Equals(fails.Key, path, StringComparison.OrdinalIgnoreCase)) {
            throw fails.Value;
        }
    }
}
