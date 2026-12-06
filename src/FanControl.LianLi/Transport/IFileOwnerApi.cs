using System.Collections.Generic;

namespace FanControl.LianLi.Transport;

/// <summary>
/// The questions the plugin asks Windows about a file or directory before it trusts it: who owns it and
/// whether it is a reparse point, before it reads what L-Connect saved in it; and who may change it,
/// before the copy guard renames or deletes anything in FanControl's Plugins folder. An interface so the
/// decisions taken on the answers (<c>LConnectDocumentGuard</c>, <c>PluginFolderAccessDecision</c>) are
/// tested through a fake.
/// </summary>
internal interface IFileOwnerApi {
    /// <summary>
    /// Whether the file or directory at <paramref name="path"/> is itself a reparse point - a junction,
    /// a symbolic link, a mount point - rather than following one. Throws an <see cref="System.IO.IOException"/>
    /// (<see cref="System.IO.FileNotFoundException"/> when nothing is there) or an
    /// <see cref="System.UnauthorizedAccessException"/> when it cannot be read.
    /// </summary>
    bool IsReparsePoint(string path);

    /// <summary>
    /// The security identifier, in its <c>S-1-...</c> text form, of the owner of the file or directory
    /// at <paramref name="path"/>. Throws an <see cref="System.IO.IOException"/> when it cannot be read.
    /// </summary>
    string OwnerOf(string path);

    /// <summary>
    /// The access-allowed entries of the discretionary access list of the file or directory at
    /// <paramref name="path"/>, in order: each one's trustee as a security identifier in its
    /// <c>S-1-...</c> text form, and the access mask it grants. Entries that only children inherit are
    /// included; deny entries and the rare object and callback entries are not. A file or directory with
    /// no access list at all, which grants everyone everything, gives one entry: Everyone
    /// (<c>S-1-1-0</c>) with <c>GENERIC_ALL</c>. Throws an <see cref="System.IO.IOException"/> when the
    /// list cannot be read.
    /// </summary>
    IReadOnlyList<KeyValuePair<string, int>> AllowedAccessOf(string path);
}
