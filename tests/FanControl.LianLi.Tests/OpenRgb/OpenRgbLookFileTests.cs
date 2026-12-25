#if ENABLE_LIGHTING
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FanControl.LianLi.Devices;
using FanControl.LianLi.OpenRgb;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Tests.Fakes;
using Xunit;

namespace FanControl.LianLi.Tests.OpenRgb;

/// <summary>The looks saved through OpenRGB: what it writes reads back exactly, and anything else is logged and taken as none.</summary>
public sealed class OpenRgbLookFileTests : IDisposable {
    private static readonly RgbColor Red = new RgbColor(255, 0, 0);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "lianli-openrgb-" + Guid.NewGuid().ToString("N"));
    private readonly FakeLogger _log = new FakeLogger();
    private readonly FakeDeviceCallClock _clock = new FakeDeviceCallClock();

    public void Dispose() {
        if (Directory.Exists(_directory)) {
            Directory.Delete(_directory, recursive: true);
        }

        if (File.Exists(_directory)) {
            File.Delete(_directory);
        }
    }

    private OpenRgbLookFile Looks() => new OpenRgbLookFile(_directory, new FakeDeviceCallClock());

    private void WriteText(string text) {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Looks().FilePath, text);
    }

    private const string NotRead = "OpenRGB: no saved screen ring look read from ";

    [Fact]
    public void NoFile_IsNoLook_AndNothingLogged() {
        Assert.Empty(Looks().Load(_log));
        Assert.Empty(_log.Messages);
    }

    [Fact]
    public void SavedLooks_ReadBack_EachUnderItsCooler() {
        var runway = new Galahad2RingLook(Galahad2RingMode.Runway, 3, 2, Galahad2RingLook.CounterClockwise, new[] { Red, new RgbColor(1, 2, 3) });
        Galahad2RingLook direct = Galahad2RingLook.DirectOf(new RgbColor(9, 8, 7));

        Looks().Save("LianLi/0", runway, _log);
        Looks().Save("LianLi/2", direct, _log);
        IReadOnlyDictionary<string, Galahad2RingLook> looks = Looks().Load(_log);

        Assert.Equal(2, looks.Count);
        Galahad2RingLook read = looks["LianLi/0"];
        Assert.Equal((Galahad2RingMode.Runway, 3, 2, 1), (read.Mode, read.Speed, read.Brightness, read.Direction));
        Assert.Equal(runway.Colors, read.Colors);
        Assert.Equal(direct.Colors, looks["LianLi/2"].Colors);
        Assert.Contains("OpenRGB: the screen ring's Runway look for LianLi/0 is saved in " + Looks().FilePath, _log.Messages);
        Assert.Equal(new[] { Looks().FilePath }, Directory.GetFiles(_directory));
    }

    [Fact]
    public void Format_IsTheFileThisWrites() {
        var looks = new[] {
            new KeyValuePair<string, Galahad2RingLook>("LianLi/0", new Galahad2RingLook(Galahad2RingMode.Static, 0, 4, 0, new[] { Red })),
            new KeyValuePair<string, Galahad2RingLook>("a\"b\\c", new Galahad2RingLook(Galahad2RingMode.Off, 0, 0, 0, Array.Empty<RgbColor>())),
        };

        Assert.Equal(
            "{\"version\":1,\"rings\":[{\"id\":\"LianLi/0\",\"mode\":\"Static\",\"speed\":0,\"brightness\":4,\"direction\":0,\"colors\":[[255,0,0]]},"
                + "{\"id\":\"a\\\"b\\\\c\",\"mode\":\"Off\",\"speed\":0,\"brightness\":0,\"direction\":0,\"colors\":[]}]}",
            OpenRgbLookFile.Format(looks));
        Assert.Equal("a\"b\\c", Assert.Single(OpenRgbLookFile.Parse(JsonValue.Parse(OpenRgbLookFile.Format(new[] { looks[1] }))).Keys));
    }

    [Fact]
    public void AFileWithNoRings_OrALookWithNoColours_IsRead() {
        WriteText("{\"version\":1}");
        Assert.Empty(Looks().Load(_log));

        WriteText("{\"version\":1,\"rings\":[{\"id\":\"LianLi/0\",\"mode\":\"Rainbow\",\"speed\":1,\"brightness\":2,\"direction\":0}]}");
        Assert.Empty(Looks().Load(_log)["LianLi/0"].Colors);
        Assert.Empty(_log.Messages);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"rings\":[]}")]
    [InlineData("{\"version\":2,\"rings\":[]}")]
    [InlineData("{\"version\":1,\"rings\":[{\"mode\":\"Static\",\"speed\":0,\"brightness\":4,\"direction\":0}]}")]
    [InlineData("{\"version\":1,\"rings\":[{\"id\":\"LianLi/0\",\"speed\":0,\"brightness\":4,\"direction\":0}]}")]
    [InlineData("{\"version\":1,\"rings\":[{\"id\":\"LianLi/0\",\"mode\":\"Spin\",\"speed\":0,\"brightness\":4,\"direction\":0}]}")]
    [InlineData("{\"version\":1,\"rings\":[{\"id\":\"LianLi/0\",\"mode\":\"42\",\"speed\":0,\"brightness\":4,\"direction\":0}]}")]
    [InlineData("{\"version\":1,\"rings\":[{\"id\":\"LianLi/0\",\"mode\":\"Static\",\"brightness\":4,\"direction\":0}]}")]
    [InlineData("{\"version\":1,\"rings\":[{\"id\":\"LianLi/0\",\"mode\":\"Static\",\"speed\":9,\"brightness\":4,\"direction\":0}]}")]
    [InlineData("{\"version\":1,\"rings\":[{\"id\":\"LianLi/0\",\"mode\":\"Static\",\"speed\":0,\"brightness\":4,\"direction\":0,\"colors\":[[1,2]]}]}")]
    [InlineData("{\"version\":1,\"rings\":[{\"id\":\"LianLi/0\",\"mode\":\"Static\",\"speed\":0,\"brightness\":4,\"direction\":0,\"colors\":[[1,2,\"x\"]]}]}")]
    [InlineData("{\"version\":1,\"rings\":[{\"id\":\"LianLi/0\",\"mode\":\"Static\",\"speed\":0,\"brightness\":4,\"direction\":0,\"colors\":[[1,-2,3]]}]}")]
    [InlineData("{\"version\":1,\"rings\":[{\"id\":\"LianLi/0\",\"mode\":\"Static\",\"speed\":0,\"brightness\":4,\"direction\":0,\"colors\":[[1,2,256]]}]}")]
    public void AFileThisDidNotWrite_IsLogged_AndHoldsNoLook(string text) {
        WriteText(text);

        Assert.Empty(Looks().Load(_log));
        Assert.Single(_log.Messages, m => m.StartsWith(NotRead, StringComparison.Ordinal) && m.EndsWith("; L-Connect's look is replayed instead", StringComparison.Ordinal));
    }

    [Fact]
    public void AnOversizedFile_IsNotRead() {
        WriteText("{\"version\":1,\"rings\":[]," + new string(' ', 64 * 1024) + "}");

        Assert.Empty(Looks().Load(_log));
        Assert.Contains(_log.Messages, m => m.Contains("larger than 65536 bytes"));
    }

    // A save while another program holds the file would write it over with this one look alone.
    [Fact]
    public void AFileHeldAtTheRead_IsNotWrittenOver_AndKeepsItsLooksOnceItIsFree() {
        OpenRgbLookFile before = Looks();
        before.Save("LianLi/0", Galahad2RingLook.DirectOf(Red), _log);
        before.Save("LianLi/2", Galahad2RingLook.DirectOf(Red), _log);
        before.Flush(_log);
        OpenRgbLookFile looks = Looks();
        using (new FileStream(looks.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) {
            Assert.Empty(looks.Load(_log));
            looks.Flush(_log); // nothing was changed yet, so there is nothing to write
            looks.Save("LianLi/1", Galahad2RingLook.DirectOf(Red), _log);
            looks.Remove("LianLi/0", _log);
            looks.Flush(_log);
        }

        Assert.Equal(new[] { "LianLi/0", "LianLi/2" }, Looks().Load(_log).Keys.OrderBy(id => id, StringComparer.Ordinal));

        // What was saved and forgotten meanwhile is done now, beside what the file holds.
        looks.Flush(_log);
        Assert.Equal(new[] { "LianLi/1", "LianLi/2" }, Looks().Load(_log).Keys.OrderBy(id => id, StringComparer.Ordinal));
    }

    // FanControl reads the looks again at every refresh: one chosen a moment ago is not lost to a program
    // that holds the file just then.
    [Fact]
    public void ALookNotWrittenYet_SurvivesALoadWhileTheFileIsHeld() {
        OpenRgbLookFile looks = Looks();
        looks.Save("LianLi/0", Galahad2RingLook.DirectOf(Red), _log);
        looks.Save("LianLi/1", Galahad2RingLook.DirectOf(Red), _log); // too soon after the first: kept
        File.Delete(looks.FilePath);
        Directory.CreateDirectory(looks.FilePath); // no file can be put where a folder is
        Assert.Equal(new[] { "LianLi/0", "LianLi/1" }, looks.Load(_log).Keys.OrderBy(id => id, StringComparer.Ordinal));

        Directory.Delete(looks.FilePath);
        looks.Flush(_log);
        Assert.Equal(new[] { "LianLi/0", "LianLi/1" }, Looks().Load(_log).Keys.OrderBy(id => id, StringComparer.Ordinal));

        using (new FileStream(looks.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) {
            Assert.Equal(new[] { "LianLi/0", "LianLi/1" }, looks.Load(_log).Keys.OrderBy(id => id, StringComparer.Ordinal));
        }
    }

    // FanControl may run as SYSTEM: a link in place of the folder or the file is not written through.
    [Fact]
    public void ALinkInPlaceOfTheFile_IsNotWrittenThrough() {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "making a symbolic link takes a right a Windows test run may not have");
        string elsewhere = Path.Combine(_directory, "elsewhere.txt");
        Directory.CreateDirectory(_directory);
        File.WriteAllText(elsewhere, "{\"version\":1,\"rings\":[]}");
        File.CreateSymbolicLink(Looks().FilePath, elsewhere);

        Looks().Save("LianLi/0", Galahad2RingLook.DirectOf(Red), _log);

        Assert.Equal("{\"version\":1,\"rings\":[]}", File.ReadAllText(elsewhere));
        Assert.Contains(_log.Messages, m => m.Contains("is a link, so nothing is written through it", StringComparison.Ordinal));
        Assert.Equal(2, Directory.GetFileSystemEntries(_directory).Length); // no temporary file is left
    }

    [Fact]
    public void ALinkInPlaceOfTheFolder_IsNotWrittenThrough() {
        string elsewhere = _directory + "-elsewhere";
        Directory.CreateDirectory(elsewhere);
        try {
            TempDirectory.LinkFolder(_directory, elsewhere);

            Looks().Save("LianLi/0", Galahad2RingLook.DirectOf(Red), _log);

            Assert.Empty(Directory.GetFileSystemEntries(elsewhere));
            Assert.EndsWith(_directory + " is a link, so nothing is written through it", Assert.Single(_log.Messages), StringComparison.Ordinal);
        } finally {
            TempDirectory.Delete(elsewhere);
        }
    }

    [Fact]
    public void ALockedFile_IsLogged_AndHoldsNoLook() {
        Looks().Save("LianLi/0", Galahad2RingLook.DirectOf(Red), _log);
        string path = Looks().FilePath;
        FileStream? held = null;
        if (OperatingSystem.IsWindows()) {
            held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        } else {
            File.SetUnixFileMode(path, UnixFileMode.None);
        }

        try {
            Assert.Empty(Looks().Load(_log));
            Assert.Contains(_log.Messages, m => m.StartsWith(NotRead, StringComparison.Ordinal));
        } finally {
            held?.Dispose();
            if (!OperatingSystem.IsWindows()) {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
    }

    [Fact]
    public void ASaveThatCannotWrite_IsLogged() {
        File.WriteAllText(_directory, "not a directory");

        Looks().Save("LianLi/0", Galahad2RingLook.DirectOf(Red), _log);

        Assert.Contains(_log.Messages, m => m.StartsWith("OpenRGB: the screen ring's look for LianLi/0 could not be saved to ", StringComparison.Ordinal));
    }

    [Fact]
    public void Remove_ForgetsOneCoolersLook_AndKeepsTheOthers() {
        Looks().Save("LianLi/0", Galahad2RingLook.DirectOf(Red), _log);
        Looks().Save("LianLi/2", Galahad2RingLook.DirectOf(Red), _log);

        Looks().Remove("LianLi/0", _log);

        Assert.Equal(new[] { "LianLi/2" }, Looks().Load(_log).Keys);
        Assert.Contains(
            "OpenRGB: the screen ring's look for LianLi/0 is forgotten, so L-Connect's is replayed at the next start: " + Looks().FilePath,
            _log.Messages);
        Assert.Equal(new[] { Looks().FilePath }, Directory.GetFiles(_directory));
    }

    [Fact]
    public void Remove_OfACoolerWithNoSavedLook_WritesNothing() {
        Looks().Remove("LianLi/0", _log);

        Assert.False(File.Exists(Looks().FilePath));
        Assert.Equal(new[] { "OpenRGB: no screen ring look was saved for LianLi/0; L-Connect's look is replayed at the next start" }, _log.Messages);
    }

    [Fact]
    public void ARemoveThatCannotWrite_IsLogged() {
        Looks().Save("LianLi/0", Galahad2RingLook.DirectOf(Red), _log);
        OpenRgbLookFile looks = Looks();
        _ = looks.Load(_log);
        File.Delete(looks.FilePath);
        Directory.CreateDirectory(looks.FilePath); // no file can be put where a folder is
        _clock.NowMilliseconds += OpenRgbLookFile.MinimumLineGapMilliseconds;

        looks.Remove("LianLi/0", _log);

        Assert.Contains(_log.Messages, m => m.StartsWith("OpenRGB: the screen ring's look for LianLi/0 could not be forgotten in ", StringComparison.Ordinal));
        Assert.Empty(Directory.GetFiles(_directory)); // nor is a temporary file left
    }

    private Galahad2RingLook SavedLook() => new OpenRgbLookFile(_directory, new FakeDeviceCallClock()).Load(new FakeLogger())["LianLi/0"];

    // Any program on the PC can send SAVEMODE as fast as it likes: a save that changes nothing writes
    // nothing and says nothing.
    [Fact]
    public void ASaveThatChangesNothing_WritesNothing_AndLogsNothing() {
        var looks = new OpenRgbLookFile(_directory, _clock);
        looks.Save("LianLi/0", Galahad2RingLook.DirectOf(Red), _log);
        File.Delete(looks.FilePath);

        _clock.NowMilliseconds += OpenRgbLookFile.MinimumLineGapMilliseconds;
        looks.Save("LianLi/0", Galahad2RingLook.DirectOf(Red), _log);
        looks.Flush(_log);

        Assert.False(File.Exists(looks.FilePath));
        Assert.Single(_log.Messages);
    }

    // Saves closer together than the write gap are kept, the newest written by the next save that is
    // due, by Load, or by Flush.
    [Fact]
    public void SavesCloserThanTheWriteGap_AreKept_AndTheNewestWrittenLater() {
        var looks = new OpenRgbLookFile(_directory, _clock);
        looks.Save("LianLi/0", Galahad2RingLook.DirectOf(new RgbColor(1, 0, 0)), _log);
        _clock.NowMilliseconds = OpenRgbLookFile.MinimumWriteGapMilliseconds - 1;
        looks.Save("LianLi/0", Galahad2RingLook.DirectOf(new RgbColor(2, 0, 0)), _log);
        Assert.Equal(new RgbColor(1, 0, 0), SavedLook().Colors[0]);

        _clock.NowMilliseconds = OpenRgbLookFile.MinimumWriteGapMilliseconds;
        looks.Save("LianLi/0", Galahad2RingLook.DirectOf(new RgbColor(3, 0, 0)), _log);
        Assert.Equal(new RgbColor(3, 0, 0), SavedLook().Colors[0]);

        looks.Save("LianLi/0", Galahad2RingLook.DirectOf(new RgbColor(4, 0, 0)), _log);
        Assert.Equal(new RgbColor(4, 0, 0), looks.Load(_log)["LianLi/0"].Colors[0]);
        Assert.Equal(new RgbColor(4, 0, 0), SavedLook().Colors[0]);

        looks.Remove("LianLi/0", _log);
        Assert.Equal(new RgbColor(4, 0, 0), SavedLook().Colors[0]);
        looks.Flush(_log);
        Assert.False(new OpenRgbLookFile(_directory, new FakeDeviceCallClock()).Load(_log).ContainsKey("LianLi/0"));
        Assert.Equal("OpenRGB: the screen ring looks saved meanwhile are written to " + looks.FilePath, _log.Messages[^1]);
    }

    // FanControl can be ended without a Close, so a save that came too soon is written once the gap is over:
    // one write for all that came meanwhile, and no line of its own within the minute.
    [Fact]
    public void ASaveThatCameTooSoon_IsWrittenOnceTheGapIsOver() {
        var asked = new List<KeyValuePair<int, Action>>();
        var looks = new OpenRgbLookFile(_directory, _clock, (wait, write) => asked.Add(new KeyValuePair<int, Action>(wait, write)));
        looks.Save("LianLi/0", Galahad2RingLook.DirectOf(new RgbColor(1, 0, 0)), _log);
        Assert.Empty(asked);
        _clock.NowMilliseconds = 500;
        looks.Save("LianLi/0", Galahad2RingLook.DirectOf(new RgbColor(2, 0, 0)), _log);
        looks.Save("LianLi/0", Galahad2RingLook.DirectOf(new RgbColor(3, 0, 0)), _log);
        Assert.Equal(new RgbColor(1, 0, 0), SavedLook().Colors[0]);

        KeyValuePair<int, Action> only = Assert.Single(asked);
        Assert.Equal(OpenRgbLookFile.MinimumWriteGapMilliseconds - 500, only.Key);
        _clock.NowMilliseconds = OpenRgbLookFile.MinimumWriteGapMilliseconds;
        only.Value();

        Assert.Equal(new RgbColor(3, 0, 0), SavedLook().Colors[0]);
        Assert.Single(_log.Messages);

        looks.Save("LianLi/0", Galahad2RingLook.DirectOf(new RgbColor(4, 0, 0)), _log);
        Assert.Equal(2, asked.Count);
    }

    [Fact]
    public void RunLater_RunsTheAction() {
        using var ran = new System.Threading.ManualResetEventSlim(false);
        OpenRgbLookFile.RunLater(1, ran.Set);
        Assert.True(ran.Wait(TestWait.Eventually, TestContext.Current.CancellationToken));
    }

    // A save is logged at most once a minute, the next line saying how many were left out.
    [Fact]
    public void SaveLines_AreLoggedAtMostOnceAMinute_CountingThoseLeftOut() {
        var looks = new OpenRgbLookFile(_directory, _clock);
        for (int i = 0; i < 4; i++) {
            looks.Save("LianLi/0", Galahad2RingLook.DirectOf(new RgbColor((byte)i, 0, 0)), _log);
            _clock.NowMilliseconds += OpenRgbLookFile.MinimumWriteGapMilliseconds;
        }

        looks.Remove("LianLi/2", _log);
        _clock.NowMilliseconds = OpenRgbLookFile.MinimumLineGapMilliseconds;
        looks.Save("LianLi/0", Galahad2RingLook.DirectOf(Red), _log);

        Assert.Equal(
            new[] {
                "OpenRGB: the screen ring's Direct look for LianLi/0 is saved in " + looks.FilePath,
                "OpenRGB: the screen ring's Direct look for LianLi/0 is saved in " + looks.FilePath + " (4 earlier line(s) about saved looks left out)",
            },
            _log.Messages);
        Assert.Equal(Red, SavedLook().Colors[0]);
    }

    [Fact]
    public void Flush_WithNothingKept_WritesNothing() {
        var looks = new OpenRgbLookFile(_directory, _clock);
        looks.Flush(_log);
        Assert.Empty(looks.Load(_log));
        looks.Flush(_log);

        Assert.False(File.Exists(looks.FilePath));
        Assert.Empty(_log.Messages);
    }

    [Fact]
    public void Machine_IsBesideThePluginLog()
        => Assert.Equal(
            Path.Combine(FanControl.LianLi.Logging.PluginDataFolder.Current, "openrgb-looks.json"),
            OpenRgbLookFile.Machine.FilePath);

    [Fact]
    public void MissingArguments_AreRejected() {
        Assert.Throws<ArgumentNullException>(() => new OpenRgbLookFile(null!, _clock));
        Assert.Throws<ArgumentNullException>(() => new OpenRgbLookFile(_directory, null!));
        Assert.Throws<ArgumentNullException>(() => Looks().Flush(null!));
        Assert.Throws<ArgumentNullException>(() => Looks().Load(null!));
        Assert.Throws<ArgumentNullException>(() => Looks().Save(null!, Galahad2RingLook.DirectOf(Red), _log));
        Assert.Throws<ArgumentNullException>(() => Looks().Save("a", null!, _log));
        Assert.Throws<ArgumentNullException>(() => Looks().Save("a", Galahad2RingLook.DirectOf(Red), null!));
        Assert.Throws<ArgumentNullException>(() => Looks().Remove(null!, _log));
        Assert.Throws<ArgumentNullException>(() => Looks().Remove("a", null!));
    }
}
#endif
