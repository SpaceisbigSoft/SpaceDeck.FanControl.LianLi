using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace FanControl.LianLi.Tests.Fakes;

/// <summary>
/// Removes a directory a test made, and everything in it. On Windows an antivirus scan or the search
/// indexer can still hold a file the test has just closed, and the delete then fails for a moment; a
/// loaded CI runner makes that moment longer. So a failing delete is tried again for up to five
/// seconds, and one that still fails is thrown: a file the test itself left open is a leak it should
/// fail on.
/// </summary>
internal static class TempDirectory {
    private const int Attempts = 50;
    private const int PauseMilliseconds = 100;

    /// <summary>
    /// Make <paramref name="link"/> a link to the folder <paramref name="target"/>: a junction on Windows,
    /// which takes no right a test run may lack, as a symbolic link there does.
    /// </summary>
    public static void LinkFolder(string link, string target) {
        if (!OperatingSystem.IsWindows()) {
            Directory.CreateSymbolicLink(link, target);
            return;
        }

        using Process made = Process.Start(new ProcessStartInfo("cmd.exe", "/c mklink /J \"" + link + "\" \"" + target + "\"") {
            CreateNoWindow = true,
            UseShellExecute = false,
        })!;
        made.WaitForExit();
        if (made.ExitCode != 0) {
            throw new IOException("mklink /J failed with exit code " + made.ExitCode);
        }
    }

    /// <summary>Delete <paramref name="path"/> and its contents, if it is there.</summary>
    public static void Delete(string path) {
        for (int attempt = 1; ; attempt++) {
            try {
                if (Directory.Exists(path)) {
                    Directory.Delete(path, recursive: true);
                }

                return;
            } catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && attempt < Attempts) {
                // A file still being deleted (delete pending) gives UnauthorizedAccessException, not IOException.
                Thread.Sleep(PauseMilliseconds);
            }
        }
    }
}
