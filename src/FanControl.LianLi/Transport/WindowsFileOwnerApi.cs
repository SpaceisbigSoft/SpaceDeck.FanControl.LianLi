using System;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.InteropServices;

namespace FanControl.LianLi.Transport;

/// <summary>
/// <see cref="IFileOwnerApi"/> over the file system's attributes and <c>advapi32</c>'s security calls.
/// </summary>
// Excluded from coverage: nothing here but the calls themselves. Every decision made on their results
// is LConnectDocumentGuard's, unit-tested through a fake; the Windows-only tests run this against
// the real APIs.
[ExcludeFromCodeCoverage]
internal sealed class WindowsFileOwnerApi : IFileOwnerApi {
    // SE_FILE_OBJECT, and OWNER_SECURITY_INFORMATION: the owner alone, which needs only READ_CONTROL.
    private const int FileObject = 1;
    private const uint OwnerSecurityInformation = 0x00000001;

    /// <summary>The single instance; it holds no state.</summary>
    public static readonly WindowsFileOwnerApi Instance = new WindowsFileOwnerApi();

    private WindowsFileOwnerApi() {
    }

    public bool IsReparsePoint(string path)
        => (File.GetAttributes(path) & FileAttributes.ReparsePoint) == FileAttributes.ReparsePoint;

    public string OwnerOf(string path) {
        int error = NativeMethods.GetNamedSecurityInfoW(
            path, FileObject, OwnerSecurityInformation, out IntPtr owner, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out IntPtr descriptor);
        if (error != 0) {
            throw new IOException("The owner of " + path + " could not be read: " + new Win32Exception(error).Message, new Win32Exception(error));
        }

        try {
            if (!NativeMethods.ConvertSidToStringSidW(owner, out IntPtr text)) {
                var failure = new Win32Exception(Marshal.GetLastWin32Error());
                throw new IOException("The owner of " + path + " could not be written out: " + failure.Message, failure);
            }

            try {
                return Marshal.PtrToStringUni(text) ?? string.Empty;
            } finally {
                _ = NativeMethods.LocalFree(text);
            }
        } finally {
            _ = NativeMethods.LocalFree(descriptor);
        }
    }

    private static class NativeMethods {
        // Returns the Win32 error itself rather than setting the last error. The owner pointer points
        // into the descriptor, which the caller frees with LocalFree.
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern int GetNamedSecurityInfoW(
            string objectName,
            int objectType,
            uint securityInfo,
            out IntPtr owner,
            IntPtr group,
            IntPtr discretionaryAcl,
            IntPtr systemAcl,
            out IntPtr securityDescriptor);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ConvertSidToStringSidW(IntPtr sid, out IntPtr stringSid);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern IntPtr LocalFree(IntPtr memory);
    }
}
