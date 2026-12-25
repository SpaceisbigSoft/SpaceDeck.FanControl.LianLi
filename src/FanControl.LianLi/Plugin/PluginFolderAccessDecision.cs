using System;
using System.Collections.Generic;

namespace FanControl.LianLi.Plugin;

/// <summary>
/// Whether FanControl's Plugins folder can be changed by anyone but the system and administrators,
/// decided on its access list. The copy guard renames and deletes files there, and FanControl may run
/// the plugin as LocalSystem inside its service: in a folder a standard user can write to, that user
/// could swap a file or a subfolder for a link between the guard's check and its rename or delete, and
/// so have SYSTEM rename or delete a file of their choosing. FanControl installed under Program Files
/// has a Plugins folder only administrators can write to; a portable copy unpacked into a user's own
/// folder does not. Only the Plugins folder itself is asked about: a folder a user can change above it
/// already lets them replace FanControl itself. Pure, so the rule is testable on its own.
/// </summary>
internal static class PluginFolderAccessDecision {
    // LocalSystem, BUILTIN\Administrators and NT SERVICE\TrustedInstaller, as for L-Connect's documents
    // (LConnectDocumentGuard); and CREATOR OWNER, whose entry grants its rights only to whoever creates a
    // child, so to no one who could not already create one. Program Files carries one, inherit-only.
    private static readonly HashSet<string> TrustedTrustees = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
        "S-1-5-18",
        "S-1-5-32-544",
        "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464",
        CreatorOwner,
    };

    private const string CreatorOwner = "S-1-3-0";

    // The rights over a folder that let their holder put a file or folder in it (FILE_ADD_FILE 0x2,
    // FILE_ADD_SUBDIRECTORY 0x4), remove one (FILE_DELETE_CHILD 0x40), remove or rename the folder
    // (DELETE 0x10000), or change who may (WRITE_DAC 0x40000, WRITE_OWNER 0x80000), and the generic
    // rights that include them (GENERIC_ALL 0x10000000, GENERIC_WRITE 0x40000000). Reading, and
    // writing attributes, are not among them.
    private const int ChangeRights = 0x2 | 0x4 | 0x40 | 0x10000 | 0x40000 | 0x80000 | 0x10000000 | 0x40000000;

    /// <summary>
    /// The first trustee in <paramref name="allowed"/> - access-allowed entries of the folder's access
    /// list, each a security identifier and the mask it grants - other than SYSTEM, Administrators,
    /// TrustedInstaller or CREATOR OWNER that is granted a right to change what is in the folder; null
    /// when there is none, and the folder is the system's and the administrators' alone.
    /// </summary>
    public static string? ChangeableBy(IEnumerable<KeyValuePair<string, int>> allowed) {
        if (allowed is null) {
            throw new ArgumentNullException(nameof(allowed));
        }

        foreach (KeyValuePair<string, int> entry in allowed) {
            if ((entry.Value & ChangeRights) != 0 && !TrustedTrustees.Contains(entry.Key)) {
                return entry.Key;
            }
        }

        return null;
    }

    /// <summary>
    /// Whether <paramref name="owner"/> is SYSTEM, Administrators or TrustedInstaller. An owner may change
    /// the access list whatever it says, so a folder anyone else owns is as good as one they can change.
    /// </summary>
    public static bool IsTrustedOwner(string owner) => owner != CreatorOwner && TrustedTrustees.Contains(owner);
}
