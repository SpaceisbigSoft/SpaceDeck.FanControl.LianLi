using System;
using System.IO;
using FanControl.LianLi.Logging;
using FanControl.LianLi.Tests.Fakes;
using FanControl.Plugins;
using Xunit;

namespace FanControl.LianLi.Tests.Logging;

public class LoggingTests {
    [Fact]
    public void FileLogger_DefaultsToThePluginsLocalAppDataFolder() {
        string expected = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FanControl.LianLi", "plugin.log");

        Assert.Equal(expected, new FileLogger().FilePath);
    }

    [Fact]
    public void FileLogger_AppendsTimestampedLines() {
        string dir = Path.Combine(Path.GetTempPath(), "lianli-log-" + Guid.NewGuid().ToString("N"));
        try {
            var logger = new FileLogger(dir);

            logger.Write("first");
            logger.Write("second");

            Assert.Equal(Path.Combine(dir, "plugin.log"), logger.FilePath);
            string[] lines = File.ReadAllLines(logger.FilePath);
            Assert.Equal(2, lines.Length);
            Assert.EndsWith("  first", lines[0]);
            Assert.EndsWith("  second", lines[1]);
            Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3}  ", lines[0]);
        } finally {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void FileLogger_FallsBackToTemp_WhenItsFolderCannotBeCreated() {
        // A folder cannot be created beneath a file.
        string file = Path.GetTempFileName();
        try {
            var logger = new FileLogger(Path.Combine(file, "FanControl.LianLi"));

            Assert.Equal(Path.Combine(Path.GetTempPath(), "plugin.log"), logger.FilePath);
        } finally {
            File.Delete(file);
        }
    }

    // As SYSTEM the temp directory is C:\Windows\Temp, where any user can create files: a logger with
    // no fallback whose folder cannot be created logs nowhere, and never throws.
    [Fact]
    public void FileLogger_WithNoFallback_LogsNowhere_WhenItsFolderCannotBeCreated() {
        string file = Path.GetTempFileName();
        try {
            string directory = Path.Combine(file, "FanControl.LianLi");
            var logger = new FileLogger(directory, 1024, fallbackDirectory: null);

            logger.Write("lost");

            Assert.Equal(Path.Combine(directory, "plugin.log"), logger.FilePath);
            Assert.False(File.Exists(logger.FilePath));
        } finally {
            File.Delete(file);
        }
    }

    // A service account's profile is under the Windows folder (SYSTEM's in System32\config, LocalService's
    // and NetworkService's in ServiceProfiles); only a user's own gets the temp directory to fall back to.
    [Fact]
    public void FileLogger_FallsBackToTemp_OnlyOutsideAServiceAccountsProfile() {
        string windows = Path.Combine(Path.GetTempPath(), "Windows");
        string temp = Path.Combine(windows, "Temp");

        Assert.Null(FileLogger.FallbackDirectory(Path.Combine(windows, "System32", "config", "systemprofile", "AppData", "Local"), windows, temp));
        Assert.Null(FileLogger.FallbackDirectory(Path.Combine(windows, "ServiceProfiles", "LocalService", "AppData", "Local"), windows + Path.DirectorySeparatorChar, temp));
        Assert.Equal(temp, FileLogger.FallbackDirectory(Path.Combine(Path.GetTempPath(), "Users", "someone", "AppData", "Local"), windows, temp));
        Assert.Equal(temp, FileLogger.FallbackDirectory(windows + "Old", windows, temp));
        Assert.Equal(temp, FileLogger.FallbackDirectory(Path.Combine(windows, "x"), string.Empty, temp));
    }

    [Fact]
    public void FileLogger_WriteFailure_NeverThrows() {
        // The log "file" is a directory, so every append fails; the logger must swallow it.
        string dir = Path.Combine(Path.GetTempPath(), "lianli-log-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "plugin.log"));
        try {
            var logger = new FileLogger(dir);

            logger.Write("lost");

            Assert.True(Directory.Exists(logger.FilePath));
        } finally {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void FileLogger_RotatesOnceFull_KeepingOnePreviousFile() {
        string dir = Path.Combine(Path.GetTempPath(), "lianli-log-" + Guid.NewGuid().ToString("N"));
        try {
            var logger = new FileLogger(dir, maximumBytes: 64);

            logger.Write(new string('a', 80)); // passes the limit
            logger.Write("second");            // rotates, then starts a new file
            logger.Write(new string('b', 80));
            logger.Write("fourth");            // rotates again, replacing the first previous file

            Assert.EndsWith("  fourth", Assert.Single(File.ReadAllLines(logger.FilePath)));
            string[] previous = File.ReadAllLines(logger.PreviousFilePath);
            Assert.Equal(2, previous.Length);
            Assert.EndsWith("  second", previous[0]);
        } finally {
            Directory.Delete(dir, recursive: true);
        }
    }

    // A rotation that fails costs no line: the current file keeps growing, the failure is noted
    // once, and a later rotation that succeeds carries on as usual.
    [Fact]
    public void FileLogger_ARotationThatFails_KeepsEveryLine_AndNotesItOnce() {
        string dir = Path.Combine(Path.GetTempPath(), "lianli-log-" + Guid.NewGuid().ToString("N"));
        try {
            var logger = new FileLogger(dir, maximumBytes: 64);
            logger.Write(new string('a', 80));
            Directory.CreateDirectory(logger.PreviousFilePath); // nothing can be moved there

            logger.Write("second");
            logger.Write("third");

            string[] lines = File.ReadAllLines(logger.FilePath);
            Assert.Contains(lines, l => l.EndsWith("  second", StringComparison.Ordinal));
            Assert.Contains(lines, l => l.EndsWith("  third", StringComparison.Ordinal));
            Assert.Single(lines, l => l.Contains("log rotation failed, this file keeps growing until it succeeds"));

            Directory.Delete(logger.PreviousFilePath);
            logger.Write("fourth");
            Assert.EndsWith("  fourth", Assert.Single(File.ReadAllLines(logger.FilePath)));
        } finally {
            Directory.Delete(dir, recursive: true);
        }
    }

    // A fault's lines are kept in a file of their own as well, which the ordinary log's rotation does
    // not reach.
    [Fact]
    public void FileLogger_AFaultsLine_IsStillInItsOwnFile_OnceTheLogHasBeenWrittenOver() {
        string dir = Path.Combine(Path.GetTempPath(), "lianli-log-" + Guid.NewGuid().ToString("N"));
        try {
            var logger = new FileLogger(dir, maximumBytes: 64);
            logger.Write("ordinary");
            logger.WriteFault("not answering");
            Assert.Equal(Path.Combine(dir, "plugin-faults.log"), logger.FaultFilePath);
            Assert.EndsWith("  not answering", File.ReadAllLines(logger.FilePath)[1]);

            for (int i = 0; i < 4; i++) {
                logger.Write(new string('a', 80));
            }

            Assert.DoesNotContain("not answering", File.ReadAllText(logger.FilePath) + File.ReadAllText(logger.PreviousFilePath));
            Assert.EndsWith("  not answering", Assert.Single(File.ReadAllLines(logger.FaultFilePath)));
        } finally {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void FileLogger_RejectsANonPositiveLimit()
        => Assert.Throws<ArgumentOutOfRangeException>(() => new FileLogger(Path.GetTempPath(), 0));
}

