using System;
using System.Collections.Generic;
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
    // SE_FILE_OBJECT, and OWNER_SECURITY_INFORMATION / DACL_SECURITY_INFORMATION: the owner, or the
    // access list, alone, either of which needs only READ_CONTROL.
    private const int FileObject = 1;
    private const uint OwnerSecurityInformation = 0x00000001;
    private const uint DaclSecurityInformation = 0x00000004;

    // ACL: AclRevision (1 byte), Sbz1 (1), AclSize (2), then AceCount (2) at byte 4.
    private const int AclAceCountOffset = 4;

    // ACCESS_ALLOWED_ACE: the ACE_HEADER (AceType, AceFlags, AceSize), then the access mask at byte 4
    // and the trustee's SID from byte 8. ACCESS_ALLOWED_ACE_TYPE is 0.
    private const byte AccessAllowedAceType = 0;

    // ACE_HEADER.AceFlags (byte 1): INHERIT_ONLY_ACE (0x08) marks an entry that applies only to new children,
    // never to the folder itself, so it grants nothing on the folder.
    private const int AceFlagsOffset = 1;
    private const byte InheritOnlyAce = 0x08;
    private const int AceMaskOffset = 4;
    private const int AceSidOffset = 8;

    // What a missing access list means: Everyone (S-1-1-0) holds GENERIC_ALL.
    private const string EveryoneSid = "S-1-1-0";
    private const int GenericAll = 0x10000000;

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

    public IReadOnlyList<KeyValuePair<string, int>> AllowedAccessOf(string path) {
        int error = NativeMethods.GetNamedSecurityInfoDaclW(
            path, FileObject, DaclSecurityInformation, IntPtr.Zero, IntPtr.Zero, out IntPtr acl, IntPtr.Zero, out IntPtr descriptor);
        if (error != 0) {
            throw new IOException("The access list of " + path + " could not be read: " + new Win32Exception(error).Message, new Win32Exception(error));
        }

        try {
            var entries = new List<KeyValuePair<string, int>>();
            if (acl == IntPtr.Zero) {
                entries.Add(new KeyValuePair<string, int>(EveryoneSid, GenericAll));
                return entries;
            }

            int count = (ushort)Marshal.ReadInt16(acl, AclAceCountOffset);
            for (int index = 0; index < count; index++) {
                if (!NativeMethods.GetAce(acl, index, out IntPtr ace)) {
                    var failure = new Win32Exception(Marshal.GetLastWin32Error());
                    throw new IOException("The access list of " + path + " could not be read: " + failure.Message, failure);
                }

                if (Marshal.ReadByte(ace) != AccessAllowedAceType || (Marshal.ReadByte(ace, AceFlagsOffset) & InheritOnlyAce) != 0) {
                    continue;
                }

                entries.Add(new KeyValuePair<string, int>(SidText(IntPtr.Add(ace, AceSidOffset), path), Marshal.ReadInt32(ace, AceMaskOffset)));
            }

            return entries;
        } finally {
            _ = NativeMethods.LocalFree(descriptor);
        }
    }

    private static string SidText(IntPtr sid, string path) {
        if (!NativeMethods.ConvertSidToStringSidW(sid, out IntPtr text)) {
            var failure = new Win32Exception(Marshal.GetLastWin32Error());
            throw new IOException("A trustee in the access list of " + path + " could not be written out: " + failure.Message, failure);
        }

        try {
            return Marshal.PtrToStringUni(text) ?? string.Empty;
        } finally {
            _ = NativeMethods.LocalFree(text);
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

        // The same call asking for the access list instead of the owner; the list points into the
        // descriptor, and is null when the object has none.
        [DllImport("advapi32.dll", EntryPoint = "GetNamedSecurityInfoW", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern int GetNamedSecurityInfoDaclW(
            string objectName,
            int objectType,
            uint securityInfo,
            IntPtr owner,
            IntPtr group,
            out IntPtr discretionaryAcl,
            IntPtr systemAcl,
            out IntPtr securityDescriptor);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ConvertSidToStringSidW(IntPtr sid, out IntPtr stringSid);

        // The ACE points into the access list; nothing to free.
        [DllImport("advapi32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetAce(IntPtr acl, int aceIndex, out IntPtr ace);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern IntPtr LocalFree(IntPtr memory);
    }
}
