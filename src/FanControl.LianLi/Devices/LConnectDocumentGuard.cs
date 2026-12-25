using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using FanControl.LianLi.Transport;

namespace FanControl.LianLi.Devices;

/// <summary>
/// What every L-Connect document passes before the plugin reads it. FanControl may run the plugin as
/// LocalSystem inside its service, and L-Connect's data directory sits under ProgramData, where any
/// standard user can create files and folders (and owns what they create) but cannot change, move or
/// delete what L-Connect or an administrator wrote. So a document is read only when it, and every
/// directory between it and the data directory (the data directory included), is owned by SYSTEM, the
/// Administrators group or TrustedInstaller and none of them is a reparse point (a junction or link
/// that could send the read somewhere else). L-Connect's own service runs as SYSTEM, so what it saves
/// passes. A standard user can neither plant such a document nor swap one of those directories after
/// the check, so what passed is what is opened. Anything else is refused with an
/// <see cref="UnauthorizedAccessException"/> naming the path and its owner, which every reader already
/// logs and skips as an unusable setting
/// (<see cref="LConnectWirelessConfiguration.IsSettingsFault"/>).
///
/// A user can still hold even a trusted document open in a way that stalls the next open of it (an
/// opportunistic lock), so every read runs inside <see cref="Bounded"/>: on a throwaway thread through
/// <see cref="DeviceCallGate"/>, given up on with an <see cref="IOException"/> after
/// <see cref="ReadTimeoutMilliseconds"/>, and while a read given up on has not returned, every later one
/// fails fast instead of leaving another thread behind it. The guard handed to the read checks the
/// bound's token before each file system call it makes, so a read given up on stops at the next one;
/// the readers make every file system call through it for that reason.
/// </summary>
internal sealed class LConnectDocumentGuard {
    /// <summary>How long a read of L-Connect's documents may take; a real one takes milliseconds.</summary>
    public const int ReadTimeoutMilliseconds = 3000;

    // The gate's key: one for every document, so a stalled read holds back the next instead of each
    // leaving a thread of its own.
    private const string GateKey = "L-Connect's documents";

    // LocalSystem, BUILTIN\Administrators and NT SERVICE\TrustedInstaller: the owners only an
    // administrator or the system can give a file.
    private static readonly HashSet<string> TrustedOwners = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
        "S-1-5-18",
        "S-1-5-32-544",
        "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464",
    };

    private readonly string _dataDirectory;
    private readonly IFileOwnerApi _owners;
    private readonly DeviceCallGate _gate;
    private readonly CancellationToken _token;

    /// <summary>
    /// A guard for the documents under <paramref name="dataDirectory"/>, asking <paramref name="owners"/>
    /// who owns them and bounding reads through <paramref name="gate"/>.
    /// </summary>
    public LConnectDocumentGuard(string dataDirectory, IFileOwnerApi owners, DeviceCallGate gate)
        : this(dataDirectory, owners, gate, CancellationToken.None) {
    }

    private LConnectDocumentGuard(string dataDirectory, IFileOwnerApi owners, DeviceCallGate gate, CancellationToken token) {
        if (dataDirectory is null) {
            throw new ArgumentNullException(nameof(dataDirectory));
        }

        _dataDirectory = Path.GetFullPath(dataDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        _owners = owners ?? throw new ArgumentNullException(nameof(owners));
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
        _token = token;
    }

    /// <summary>
    /// Run <paramref name="read"/> - every read of L-Connect's documents, the file system calls around
    /// them included - on a throwaway thread for at most <see cref="ReadTimeoutMilliseconds"/>, handing it
    /// a guard that stops at its next file system call once the bound has given up. Rethrows what the
    /// read threw; throws an <see cref="IOException"/> naming <paramref name="operation"/> when the bound
    /// gave up, or when an earlier read it gave up on has not returned yet.
    /// </summary>
    public void Bounded(string operation, Action<LConnectDocumentGuard> read) {
        if (operation is null) {
            throw new ArgumentNullException(nameof(operation));
        }

        if (read is null) {
            throw new ArgumentNullException(nameof(read));
        }

        bool completed = _gate.TryRun(
            GateKey,
            operation,
            token => read(new LConnectDocumentGuard(_dataDirectory, _owners, _gate, token)),
            ReadTimeoutMilliseconds,
            () => { });
        if (!completed) {
            throw new IOException(string.Format(
                CultureInfo.InvariantCulture,
                "{0} did not finish within {1} ms; something may be holding an L-Connect document open",
                operation,
                ReadTimeoutMilliseconds));
        }
    }

    /// <summary>
    /// Throw an <see cref="UnauthorizedAccessException"/> unless <paramref name="path"/> and every
    /// directory up to the data directory are owned by SYSTEM, Administrators or TrustedInstaller and
    /// none is a reparse point; a path outside the data directory is refused too. Throws an
    /// <see cref="IOException"/> when one of them cannot be looked at (gone, say).
    /// </summary>
    public void Trust(string path) {
        if (path is null) {
            throw new ArgumentNullException(nameof(path));
        }

        string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!IsInside(full)) {
            throw new UnauthorizedAccessException(path + " is not under L-Connect's data directory " + _dataDirectory + ", so it is not trusted");
        }

        // From the data directory down, so a directory that is not trusted is named before what is in it.
        string current = _dataDirectory;
        TrustOne(current);
        foreach (string part in full.Substring(_dataDirectory.Length).Split(new[] { Path.DirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries)) {
            current = Path.Combine(current, part);
            TrustOne(current);
        }
    }

    /// <summary>Whether a file is at <paramref name="path"/>.</summary>
    public bool FileExists(string path) {
        _token.ThrowIfCancellationRequested();
        return File.Exists(path);
    }

    /// <summary>Whether a directory is at <paramref name="path"/>.</summary>
    public bool DirectoryExists(string path) {
        _token.ThrowIfCancellationRequested();
        return Directory.Exists(path);
    }

    /// <summary>
    /// The directories in <paramref name="directory"/>, listed as they are asked for, so a caller that
    /// stops early pays only for the ones it took.
    /// </summary>
    public IEnumerable<string> Directories(string directory) {
        _token.ThrowIfCancellationRequested();
        foreach (string found in Directory.EnumerateDirectories(directory)) {
            yield return found;
            _token.ThrowIfCancellationRequested();
        }
    }

    /// <summary>The first <paramref name="most"/> files in <paramref name="directory"/> that match <paramref name="pattern"/>.</summary>
    public IReadOnlyList<string> Files(string directory, string pattern, int most) {
        _token.ThrowIfCancellationRequested();
        var files = new List<string>();
        foreach (string found in Directory.EnumerateFiles(directory, pattern)) {
            files.Add(found);
            if (files.Count >= most) {
                break;
            }

            _token.ThrowIfCancellationRequested();
        }

        return files;
    }

    /// <summary>A gzipped JSON document (<see cref="LConnectFile.Read"/>), once <see cref="Trust"/> has passed it.</summary>
    public JsonValue ReadJson(string path) {
        Trust(path);
        _token.ThrowIfCancellationRequested();
        return LConnectFile.Read(path);
    }

    /// <summary>A gzipped document's text (<see cref="LConnectFile.ReadText"/>), once <see cref="Trust"/> has passed it.</summary>
    public string ReadText(string path) {
        Trust(path);
        _token.ThrowIfCancellationRequested();
        return LConnectFile.ReadText(path);
    }

    /// <summary>A plain document's text (<see cref="LConnectFile.ReadPlainText"/>), once <see cref="Trust"/> has passed it.</summary>
    public string ReadPlainText(string path) {
        Trust(path);
        _token.ThrowIfCancellationRequested();
        return LConnectFile.ReadPlainText(path);
    }

    private void TrustOne(string path) {
        _token.ThrowIfCancellationRequested();
        if (_owners.IsReparsePoint(path)) {
            throw new UnauthorizedAccessException(path + " is a reparse point (a junction or link), so L-Connect's settings under it are not trusted");
        }

        _token.ThrowIfCancellationRequested();
        string owner = _owners.OwnerOf(path);
        if (!TrustedOwners.Contains(owner)) {
            throw new UnauthorizedAccessException(path + " is owned by " + owner + ", not by SYSTEM, Administrators or TrustedInstaller, so L-Connect's settings in it are not trusted");
        }
    }

    // Whether path is the data directory or under it, by whole path components.
    private bool IsInside(string path)
        => string.Equals(path, _dataDirectory, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(_dataDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
