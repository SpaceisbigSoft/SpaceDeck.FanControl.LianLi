using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Tests.Fakes;
using FanControl.LianLi.Transport;
using Xunit;

namespace FanControl.LianLi.Tests.Devices;

/// <summary>
/// What an L-Connect document passes before it is read: it and every directory down to it from the
/// data directory owned by SYSTEM, Administrators or TrustedInstaller and none a reparse point, and
/// every read inside a bound that a document someone holds open cannot outlast.
/// </summary>
public sealed class LConnectDocumentGuardTests : IDisposable {
    private const string NotTrusted = ", not by SYSTEM, Administrators or TrustedInstaller, so L-Connect's settings in it are not trusted";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "lianli-guard-" + Guid.NewGuid().ToString("N"));
    private readonly string _folder;
    private readonly string _document;
    private readonly FakeFileOwnerApi _owners = new FakeFileOwnerApi();
    private readonly FakeDeviceCallRunner _runner = new FakeDeviceCallRunner();
    private readonly FakeLogger _log = new FakeLogger();
    private readonly LConnectDocumentGuard _guard;

    public LConnectDocumentGuardTests() {
        _folder = Path.Combine(_root, "device", "4b0a3c1d");
        _document = Path.Combine(_folder, "9e8f.0");
        Directory.CreateDirectory(_folder);
        using (FileStream file = File.Create(_document))
        using (var gzip = new GZipStream(file, CompressionMode.Compress)) {
            byte[] bytes = Encoding.UTF8.GetBytes("{\"Type\":\"Pump\"}");
            gzip.Write(bytes, 0, bytes.Length);
        }

        _guard = new LConnectDocumentGuard(_root, _owners, new DeviceCallGate(_runner, new FakeDeviceCallClock(), _log));
    }

    public void Dispose() {
        if (Directory.Exists(_root)) {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void ADocumentOwnedBySystemAdministratorsOrTrustedInstaller_IsRead() {
        _owners.Owners[_root] = FakeFileOwnerApi.AdministratorsSid;
        _owners.Owners[_folder] = FakeFileOwnerApi.TrustedInstallerSid;
        string plain = Path.Combine(_folder, "112233445566.config");
        File.WriteAllText(plain, "21");

        Assert.Equal("Pump", _guard.ReadJson(_document).Member("Type")!.AsString());
        Assert.Equal("{\"Type\":\"Pump\"}", _guard.ReadText(_document));
        Assert.Equal("21", _guard.ReadPlainText(plain));
        _guard.Trust(_root);
    }

    [Fact]
    public void ADocumentOwnedByAnyoneElse_IsRefused_NamingItsOwner() {
        _owners.Owners[_document] = FakeFileOwnerApi.UserSid;

        var refused = Assert.Throws<UnauthorizedAccessException>(() => _guard.ReadJson(_document));
        Assert.Equal(_document + " is owned by " + FakeFileOwnerApi.UserSid + NotTrusted, refused.Message);
        Assert.Throws<UnauthorizedAccessException>(() => _guard.ReadText(_document));
        Assert.Throws<UnauthorizedAccessException>(() => _guard.ReadPlainText(_document));
    }

    // A standard user can create a folder anywhere under ProgramData's L-Connect directory, and
    // owns it; nothing under it is trusted, and nor is anything when the data directory is theirs.
    [Theory]
    [InlineData("folder")]
    [InlineData("root")]
    public void ADocumentUnderADirectoryOwnedByAnyoneElse_IsRefused_NamingTheDirectory(string which) {
        string directory = which == "root" ? _root : _folder;
        _owners.Owners[directory] = FakeFileOwnerApi.UserSid;

        Assert.Equal(
            directory + " is owned by " + FakeFileOwnerApi.UserSid + NotTrusted,
            Assert.Throws<UnauthorizedAccessException>(() => _guard.Trust(_document)).Message);
    }

    // A junction or link could send the read anywhere SYSTEM can read.
    [Fact]
    public void ADocumentUnderAReparsePoint_OrOneItself_IsRefused() {
        _owners.ReparsePoints.Add(Path.Combine(_root, "device"));
        Assert.Equal(
            Path.Combine(_root, "device") + " is a reparse point (a junction or link), so L-Connect's settings under it are not trusted",
            Assert.Throws<UnauthorizedAccessException>(() => _guard.Trust(_document)).Message);

        _owners.ReparsePoints.Clear();
        _owners.ReparsePoints.Add(_document);
        Assert.Throws<UnauthorizedAccessException>(() => _guard.Trust(_document));
    }

    [Fact]
    public void APathOutsideTheDataDirectory_IsRefused() {
        string beside = _root + "-beside" + Path.DirectorySeparatorChar + "a.0";

        Assert.Equal(
            beside + " is not under L-Connect's data directory " + _root + ", so it is not trusted",
            Assert.Throws<UnauthorizedAccessException>(() => _guard.Trust(beside)).Message);
    }

    [Fact]
    public void AnOwnerThatCannotBeLookedAt_Propagates() {
        _owners.Fails = new KeyValuePair<string, Exception>(_document, new FileNotFoundException("gone", _document));

        Assert.Throws<FileNotFoundException>(() => _guard.ReadJson(_document));
    }

    [Fact]
    public void TheFileSystemCalls_AreTheMachines() {
        Assert.True(_guard.FileExists(_document));
        Assert.False(_guard.FileExists(Path.Combine(_folder, "absent.0")));
        Assert.True(_guard.DirectoryExists(_folder));
        Assert.Equal(new[] { Path.Combine(_root, "device") }, _guard.Directories(_root));
        Assert.Equal(new[] { _document }, _guard.Files(_folder, "*.0", 64));
    }

    [Fact]
    public void Files_StopsAtTheMostAsked() {
        File.WriteAllText(Path.Combine(_folder, "another.0"), "x");
        File.WriteAllText(Path.Combine(_folder, "third.0"), "x");

        Assert.Equal(2, _guard.Files(_folder, "*.0", 2).Count);
        Assert.Equal(3, _guard.Files(_folder, "*.0", 64).Count);
    }

    [Fact]
    public void Bounded_RunsTheRead_WithAGuardOverTheSameDocuments_AndRethrowsWhatItThrew() {
        JsonValue? read = null;
        _guard.Bounded("a read", documents => read = documents.ReadJson(_document));

        Assert.Equal("Pump", read!.Member("Type")!.AsString());
        Assert.Equal(LConnectDocumentGuard.ReadTimeoutMilliseconds, _runner.TimeoutOf("a read"));

        _owners.Owners[_document] = FakeFileOwnerApi.UserSid;
        Assert.Throws<UnauthorizedAccessException>(() => _guard.Bounded("a read", documents => documents.ReadJson(_document)));
    }

    // A document someone holds open (an opportunistic lock) stalls its open: the bound gives up, and
    // later reads fail fast instead of each leaving a thread behind, until the first returns.
    [Fact]
    public void Bounded_AReadThatDoesNotFinish_IsGivenUpOn_AndTheNextFailsFastUntilItReturns() {
        _runner.TimesOut = operation => operation == "a stalled read";

        Assert.Equal(
            "a stalled read did not finish within 3000 ms; something may be holding an L-Connect document open",
            Assert.Throws<IOException>(() => _guard.Bounded("a stalled read", documents => documents.ReadJson(_document))).Message);
        Assert.Equal(
            "the next read not started: the earlier a stalled read was given up on and has not returned.",
            Assert.Throws<IOException>(() => _guard.Bounded("the next read", documents => documents.ReadJson(_document))).Message);

        // The read given up on stops at its next file system call, then returns.
        Assert.Throws<OperationCanceledException>(() => _runner.Abandoned[0](FakeDeviceCallRunner.Cancelled));
        bool ran = false;
        _guard.Bounded("the next read", documents => ran = documents.FileExists(_document));
        Assert.True(ran);
    }

    [Fact]
    public void AGuardWhoseBoundHasGivenUp_StopsBeforeEachFileSystemCall() {
        _runner.TimesOut = _ => true;
        var calls = new List<Action<LConnectDocumentGuard>> {
            documents => documents.FileExists(_document),
            documents => documents.DirectoryExists(_folder),
            documents => _ = documents.Directories(_root).Count(),
            documents => documents.Files(_folder, "*.0", 64),
            documents => documents.Trust(_document),
            documents => documents.ReadJson(_document),
            documents => documents.ReadText(_document),
            documents => documents.ReadPlainText(_document),
        };

        for (int i = 0; i < calls.Count; i++) {
            Action<LConnectDocumentGuard> call = calls[i];
            var gate = new DeviceCallGate(_runner, new FakeDeviceCallClock(), _log);
            _ = Assert.Throws<IOException>(() => new LConnectDocumentGuard(_root, _owners, gate).Bounded("read " + i, call));
            Assert.Throws<OperationCanceledException>(() => _runner.Abandoned[i](FakeDeviceCallRunner.Cancelled));
        }
    }

    [Fact]
    public void NullArguments_AreRejected() {
        var gate = new DeviceCallGate(_runner, new FakeDeviceCallClock(), _log);
        Assert.Throws<ArgumentNullException>(() => new LConnectDocumentGuard(null!, _owners, gate));
        Assert.Throws<ArgumentNullException>(() => new LConnectDocumentGuard(_root, null!, gate));
        Assert.Throws<ArgumentNullException>(() => new LConnectDocumentGuard(_root, _owners, null!));
        Assert.Throws<ArgumentNullException>(() => _guard.Bounded(null!, _ => { }));
        Assert.Throws<ArgumentNullException>(() => _guard.Bounded("a read", null!));
        Assert.Throws<ArgumentNullException>(() => _guard.Trust(null!));
    }
}
