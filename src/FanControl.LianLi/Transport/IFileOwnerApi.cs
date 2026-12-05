namespace FanControl.LianLi.Transport;

/// <summary>
/// The two questions the plugin asks Windows about a file or directory before it trusts what L-Connect
/// saved in it: who owns it, and whether it is a reparse point. An interface so the decision taken on
/// the answers (<c>LConnectDocumentGuard</c>) is tested through a fake.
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
}
