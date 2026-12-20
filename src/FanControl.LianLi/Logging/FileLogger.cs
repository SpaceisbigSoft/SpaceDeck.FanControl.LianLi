using System;
using System.Globalization;
using System.IO;

namespace FanControl.LianLi.Logging;

/// <summary>
/// Crash-safe file logger. Writes timestamped lines to
/// <c>%LOCALAPPDATA%\FanControl.LianLi\plugin.log</c>, falling back to the
/// user's temp directory if that location cannot be created - but never for a service account such
/// as SYSTEM, whose temp directory is one every user can write to (see <see cref="FallbackDirectory"/>);
/// it then logs nothing rather than log there. Every operation
/// is guarded so that logging can never throw into the caller. The file is kept to
/// a bounded size: once it passes the limit it becomes <c>plugin.log.1</c>
/// (replacing the one before) and a fresh file starts, so a machine that runs for
/// months holds at most two files' worth. The few lines that say a device stopped answering, or is back,
/// also go to <c>plugin-faults.log</c> beside it, rotated the same way at a size of its own, so what
/// started a fault can still be read however much has been logged since.
/// </summary>
internal sealed class FileLogger : ILog {
    // Several of these can write the same file at once: FanControl creates a new plugin object
    // (and so a new logger) on every refresh, while the last one's threads may still be logging.
    // One process-wide gate keeps their lines whole and the rotation single.
    private static readonly object Gate = new object();

    // Big enough to hold weeks of an ordinary run, and every line around a fault; small enough to
    // attach to an issue.
    private const long DefaultMaximumBytes = 4 * 1024 * 1024;

    // A fault writes a few hundred bytes, so this is years of them.
    private const long FaultMaximumBytes = 256 * 1024;

    private readonly string _filePath;
    private readonly string _faultFilePath;
    private readonly long _maximumBytes;

    // Under Gate: whether the last rotation failed, so the failure is noted once, not on every line.
    private bool _rotationFailed;
    private bool _faultRotationFailed;

    public FileLogger()
        : this(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FanControl.LianLi"),
            DefaultMaximumBytes,
            FallbackDirectory(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                Path.GetTempPath())) {
    }

    /// <summary>Log to <c>plugin.log</c> in <paramref name="directory"/>, or in TEMP if it cannot be created.</summary>
    internal FileLogger(string directory)
        : this(directory, DefaultMaximumBytes) {
    }

    /// <summary>As <see cref="FileLogger(string)"/>, rotating once the file passes <paramref name="maximumBytes"/>.</summary>
    internal FileLogger(string directory, long maximumBytes)
        : this(directory, maximumBytes, Path.GetTempPath()) {
    }

    /// <summary>
    /// As <see cref="FileLogger(string, long)"/>, logging in <paramref name="fallbackDirectory"/> when
    /// <paramref name="directory"/> cannot be created, or nowhere when that is null.
    /// </summary>
    internal FileLogger(string directory, long maximumBytes, string? fallbackDirectory) {
        if (maximumBytes <= 0) {
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        }

        _maximumBytes = maximumBytes;
        string dir = directory;
        try {
            Directory.CreateDirectory(dir);
        }
#pragma warning disable CA1031 // logging must never throw: any failure falls back, or leaves every write to fail quietly
        catch (Exception) {
            dir = fallbackDirectory ?? directory;
        }
#pragma warning restore CA1031
        _filePath = Path.Combine(dir, "plugin.log");
        _faultFilePath = Path.Combine(dir, "plugin-faults.log");
    }

    /// <summary>
    /// Where to log when the plugin's own folder cannot be created: <paramref name="temporaryDirectory"/>,
    /// unless <paramref name="localApplicationData"/> is under <paramref name="windowsDirectory"/>. That is
    /// a service account's profile (<c>System32\config\systemprofile</c> for SYSTEM, <c>ServiceProfiles</c>
    /// for LocalService and NetworkService), whose temp directory is the shared <c>C:\Windows\Temp</c>, where
    /// any user can create files: a SYSTEM log there could be read, or its rotation's delete and move
    /// redirected, by a standard user. So a service account gets null, and logs nothing instead.
    /// </summary>
    internal static string? FallbackDirectory(string localApplicationData, string windowsDirectory, string temporaryDirectory) {
        bool serviceAccount = windowsDirectory.Length > 0
            && localApplicationData.StartsWith(
                windowsDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);
        return serviceAccount ? null : temporaryDirectory;
    }

    /// <summary>The resolved path the logger appends to (for diagnostics/tests).</summary>
    public string FilePath => _filePath;

    /// <summary>Where the previous file goes when the current one is rotated.</summary>
    public string PreviousFilePath => _filePath + ".1";

    /// <summary>The path the lines about devices that stopped answering are kept in as well.</summary>
    public string FaultFilePath => _faultFilePath;

    public void Write(string message) => Append(_filePath, _maximumBytes, ref _rotationFailed, message);

    public void WriteFault(string message) {
        Write(message);
        Append(_faultFilePath, Math.Min(FaultMaximumBytes, _maximumBytes), ref _faultRotationFailed, message);
    }

    private static void Append(string path, long maximumBytes, ref bool rotationFailed, string message) {
        try {
            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)
                + "  " + message + Environment.NewLine;
            lock (Gate) {
                // A rotation that fails (the old file held open without sharing, say) must not cost
                // the line: it is written to the current file, which keeps growing until a later
                // write's rotation succeeds, and the failure is noted in it once.
                try {
                    RotateIfFull(path, maximumBytes);
                    rotationFailed = false;
                } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) {
                    if (!rotationFailed) {
                        rotationFailed = true;
                        line = line + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)
                            + "  log rotation failed, this file keeps growing until it succeeds: " + ex.Message + Environment.NewLine;
                    }
                }

                File.AppendAllText(path, line);
            }
        }
#pragma warning disable CA1031 // logging must never throw
        catch (Exception) {
            // Swallowed here: a logging failure must never disrupt fan control.
        }
#pragma warning restore CA1031
    }

    // Caller holds Gate. Throws when the old file cannot be moved aside; Write keeps the line.
    private static void RotateIfFull(string path, long maximumBytes) {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length < maximumBytes) {
            return;
        }

        string previous = path + ".1";
        if (File.Exists(previous)) {
            File.Delete(previous);
        }

        File.Move(path, previous);
    }
}
