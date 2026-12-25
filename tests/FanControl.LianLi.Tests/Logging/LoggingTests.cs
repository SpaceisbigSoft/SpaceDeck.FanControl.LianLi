using System;
using System.IO;
using FanControl.LianLi.Logging;
using FanControl.LianLi.Tests.Fakes;
using FanControl.Plugins;
using Xunit;

namespace FanControl.LianLi.Tests.Logging;

public class LoggingTests {
    // The plugin's folder is this account's local application data; the test run moves the folder in
    // use to one of its own, so the default logger is checked there and the real folder is never written.
    [Fact]
    public void FileLogger_DefaultsToThePluginsFolder_WhichIsTheLocalAppDataFolder() {
        Assert.Equal(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FanControl.LianLi"),
            PluginDataFolder.Machine);
        Assert.Equal(TestDataFolder.Path, PluginDataFolder.Current);

        Assert.Equal(Path.Combine(TestDataFolder.Path, "plugin.log"), new FileLogger().FilePath);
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
            TempDirectory.Delete(dir);
        }
    }

    // Text from L-Connect's files, which any local account can write, reaches messages. A line break
    // in one wrote a complete, correctly timestamped forged line. Every line of the file that starts
    // at its first column is now one the logger started: a break inside a message is indented, and
    // any other control character but a tab is written as its code.
    [Fact]
    public void FileLogger_ALineBreakInAMessage_CannotStartALineOfItsOwn() {
        string dir = Path.Combine(Path.GetTempPath(), "lianli-log-" + Guid.NewGuid().ToString("N"));
        try {
            var logger = new FileLogger(dir);

            logger.Write("first\r\n2026-12-12 03:00:00.000  FORGED\nsecond\rthird\tfourth\u001b[2J");

            string[] lines = File.ReadAllLines(logger.FilePath);
            Assert.Equal(4, lines.Length);
            Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3}  first$", lines[0]);
            Assert.Equal("    2026-12-12 03:00:00.000  FORGED", lines[1]);
            Assert.Equal("    second", lines[2]);
            Assert.Equal("    third\tfourth\\u001b[2J", lines[3]);
        } finally {
            TempDirectory.Delete(dir);
        }
    }

    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("a\r", "a{0}    ")]
    [InlineData("a\rb", "a{0}    b")]
    [InlineData("a\r\nb", "a{0}    b")]
    [InlineData("a\n\rb", "a{0}    {0}    b")]
    [InlineData("a\0b", "a\\u0000b")]
    public void Contained_IndentsEveryBreak_AndWritesOtherControlCharactersAsTheirCode(string message, string expected)
        => Assert.Equal(string.Format(System.Globalization.CultureInfo.InvariantCulture, expected, Environment.NewLine), FileLogger.Contained(message));

    // A channel file of 900 KB once grew the log by 900 KB in one read. A message is cut at 8 KiB,
    // saying how much was cut.
    [Fact]
    public void Contained_CutsAMessageAtItsLimit_SayingHowMuchWasCut() {
        Assert.Equal(new string('x', FileLogger.MaximumMessageLength), FileLogger.Contained(new string('x', FileLogger.MaximumMessageLength)));
        Assert.Equal(
            new string('x', FileLogger.MaximumMessageLength) + " ... (10 more characters cut)",
            FileLogger.Contained(new string('x', FileLogger.MaximumMessageLength + 10)));

        // A break cut in half by the limit is still a break.
        Assert.Equal(
            new string('x', FileLogger.MaximumMessageLength - 1) + Environment.NewLine + "     ... (1 more characters cut)",
            FileLogger.Contained(new string('x', FileLogger.MaximumMessageLength - 1) + "\r\n"));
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
            TempDirectory.Delete(dir);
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
            TempDirectory.Delete(dir);
        }
    }

    // A rotation that fails costs no line: the current file keeps growing, the failure is noted
    // once, and a later rotation that succeeds carries on as usual.
    [Fact]
    public void FileLogger_ARotationThatFails_KeepsEveryLine_AndNotesItOnce() {
        string dir = Path.Combine(Path.GetTempPath(), "lianli-log-" + Guid.NewGuid().ToString("N"));
        try {
            var logger = new FileLogger(dir, maximumBytes: 1024);
            logger.Write(new string('a', 1100));
            Directory.CreateDirectory(logger.PreviousFilePath); // nothing can be moved there

            logger.Write("second");
            logger.Write("third");

            string[] lines = File.ReadAllLines(logger.FilePath);
            Assert.Contains(lines, l => l.EndsWith("  second", StringComparison.Ordinal));
            Assert.Contains(lines, l => l.EndsWith("  third", StringComparison.Ordinal));
            Assert.Single(lines, l => l.Contains("log rotation failed, this file keeps growing to twice its limit until it succeeds"));

            Directory.Delete(logger.PreviousFilePath);
            logger.Write("fourth");
            Assert.EndsWith("  fourth", Assert.Single(File.ReadAllLines(logger.FilePath)));
        } finally {
            TempDirectory.Delete(dir);
        }
    }

    // A previous file that cannot be replaced (read-only here) fails every rotation. The current file
    // may grow past the limit only to twice it, where it is emptied in place and says so.
    [Fact]
    public void FileLogger_ARotationThatKeepsFailing_StillHoldsTheFileToTwiceItsLimit() {
        string dir = Path.Combine(Path.GetTempPath(), "lianli-log-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var logger = new FileLogger(dir, maximumBytes: 1024);
        File.WriteAllText(logger.PreviousFilePath, "an older log");
        File.SetAttributes(logger.PreviousFilePath, FileAttributes.ReadOnly);
        try {
            string line = new string('x', 100);
            for (int i = 0; i < 500; i++) {
                logger.Write(line);
            }

            Assert.InRange(new FileInfo(logger.FilePath).Length, 0, 2048 + 512);
            Assert.Equal("an older log", File.ReadAllText(logger.PreviousFilePath));
            Assert.Contains(File.ReadAllLines(logger.FilePath), l => l.Contains("log rotation failed and this file reached twice its limit, so it was emptied"));
            Assert.False(File.Exists(logger.RotatingFilePath));
        } finally {
            File.SetAttributes(logger.PreviousFilePath, FileAttributes.Normal);
            TempDirectory.Delete(dir);
        }
    }

    // The cap is twice the limit itself, not just past it, and a reader that shares everything (one
    // following the file) does not stop the emptying: the line and the note go into the emptied file.
    [Fact]
    public void FileLogger_AtExactlyTwiceItsLimit_IsEmptied_WhileAReaderSharingEverythingHoldsIt() {
        string dir = Path.Combine(Path.GetTempPath(), "lianli-log-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var logger = new FileLogger(dir, maximumBytes: 64);
        File.WriteAllText(logger.PreviousFilePath, "an older log");
        File.SetAttributes(logger.PreviousFilePath, FileAttributes.ReadOnly);
        try {
            File.WriteAllText(logger.FilePath, new string('a', 128)); // exactly twice the limit
            using (new FileStream(logger.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
                logger.Write("after");
            }

            string[] lines = File.ReadAllLines(logger.FilePath);
            Assert.Equal(2, lines.Length);
            Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3}  after$", lines[0]);
            Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3}  log rotation failed and this file reached twice its limit, so it was emptied: ", lines[1]);
        } finally {
            File.SetAttributes(logger.PreviousFilePath, FileAttributes.Normal);
            TempDirectory.Delete(dir);
        }
    }

    // A file at exactly its limit is full: the next line goes into a new one.
    [Fact]
    public void FileLogger_AFileAtExactlyItsLimit_IsRotatedByTheNextLine() {
        string dir = Path.Combine(Path.GetTempPath(), "lianli-log-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try {
            var logger = new FileLogger(dir, maximumBytes: 64);
            File.WriteAllText(logger.FilePath, new string('a', 64));

            logger.Write("next");

            Assert.Equal(new string('a', 64), File.ReadAllText(logger.PreviousFilePath));
            Assert.EndsWith("  next", Assert.Single(File.ReadAllLines(logger.FilePath)));
        } finally {
            TempDirectory.Delete(dir);
        }
    }

    // A reader that holds plugin.log open without delete sharing (Get-Content -Wait, a tail) makes
    // the rotation's move fail. The previous file is kept, and the current one stays capped.
    [Fact]
    public void FileLogger_ARotationAReaderRefuses_KeepsThePreviousFile_AndTheCap() {
        string dir = Path.Combine(Path.GetTempPath(), "lianli-log-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try {
            var logger = new FileLogger(dir, maximumBytes: 1024);
            string line = new string('x', 100);
            logger.Write(line);
            File.WriteAllText(logger.PreviousFilePath, "the file before this one");
            using (new FileStream(logger.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) {
                for (int i = 0; i < 50; i++) {
                    logger.Write(line);
                }
            }

            Assert.Equal("the file before this one", File.ReadAllText(logger.PreviousFilePath));
            Assert.InRange(new FileInfo(logger.FilePath).Length, 0, 2048 + 512);

            // Once the reader lets go the rotation works again: whichever of these two passes the
            // limit, the second write starts a fresh file.
            logger.Write(new string('y', 1024));
            logger.Write("after the reader let go");
            Assert.EndsWith("  after the reader let go", Assert.Single(File.ReadAllLines(logger.FilePath)));
        } finally {
            TempDirectory.Delete(dir);
        }
    }

    // A reader that shares neither writing nor deleting refuses the rotation, the emptying at twice the
    // limit and the append alike, so the line is dropped and nothing is thrown into the caller. No
    // sharing mode refuses the emptying while letting the append through, so this cannot tell the
    // emptying's refusal from the append's: the cap itself is proved by the reader tests above.
    [Fact]
    public void FileLogger_AFileAReaderSharesNeitherWritingNorDeleting_DropsTheLine_WithoutThrowing() {
        string dir = Path.Combine(Path.GetTempPath(), "lianli-log-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try {
            var logger = new FileLogger(dir, maximumBytes: 64);
            logger.Write(new string('a', 200)); // already past twice the limit
            long length = new FileInfo(logger.FilePath).Length;

            using (new FileStream(logger.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read)) {
                logger.Write("dropped");
                Assert.Equal(length, new FileInfo(logger.FilePath).Length);
            }
        } finally {
            TempDirectory.Delete(dir);
        }
    }

    // A rotation that ended with the process leaves its full file aside; the next one clears it.
    [Fact]
    public void FileLogger_AFileLeftAsideByAnEarlierRotation_IsClearedByTheNext() {
        string dir = Path.Combine(Path.GetTempPath(), "lianli-log-" + Guid.NewGuid().ToString("N"));
        try {
            var logger = new FileLogger(dir, maximumBytes: 64);
            logger.Write(new string('a', 80));
            File.WriteAllText(logger.RotatingFilePath, "left aside");

            logger.Write("second");

            Assert.False(File.Exists(logger.RotatingFilePath));
            Assert.EndsWith("  second", Assert.Single(File.ReadAllLines(logger.FilePath)));
            Assert.Single(File.ReadAllLines(logger.PreviousFilePath));
        } finally {
            TempDirectory.Delete(dir);
        }
    }

    // A rotation whose put-back was refused, or that raced another copy of the plugin, can leave no
    // plugin.log behind while the rotation still throws: the cap check that follows takes a missing
    // file as empty, so the line starts a new file instead of being dropped by a FileNotFoundException.
    [Fact]
    public void FileLogger_LengthOf_AFileThatIsNotThere_IsZero() {
        string dir = Path.Combine(Path.GetTempPath(), "lianli-log-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try {
            string path = Path.Combine(dir, "plugin.log");
            Assert.Equal(0, FileLogger.LengthOf(path));

            File.WriteAllText(path, "12345");
            Assert.Equal(5, FileLogger.LengthOf(path));
        } finally {
            TempDirectory.Delete(dir);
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

