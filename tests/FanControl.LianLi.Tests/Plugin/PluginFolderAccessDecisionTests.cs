using System;
using System.Collections.Generic;
using FanControl.LianLi.Plugin;
using Xunit;

namespace FanControl.LianLi.Tests.Plugin;

/// <summary>
/// A Plugins folder is left to the copy guard only when no one but SYSTEM, Administrators and
/// TrustedInstaller (and CREATOR OWNER, for what they create) may put, remove or rename what is in it,
/// or change who may.
/// </summary>
public class PluginFolderAccessDecisionTests {
    private const string SystemSid = "S-1-5-18";
    private const string AdministratorsSid = "S-1-5-32-544";
    private const string TrustedInstallerSid = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    private const string CreatorOwnerSid = "S-1-3-0";
    private const string UsersSid = "S-1-5-32-545";
    private const string UserSid = "S-1-5-21-1004336348-1177238915-682003330-1001";

    private static KeyValuePair<string, int> Allow(string trustee, int mask) => new KeyValuePair<string, int>(trustee, mask);

    // C:\Program Files (x86)\FanControl as Windows sets it up: full control or modify for the system and
    // administrators, read and execute (and the generic read and execute children inherit) for Users
    // and the application packages, and the inherit-only GENERIC_ALL of CREATOR OWNER.
    [Fact]
    public void AProgramFilesFolder_IsTheSystemsAndTheAdministratorsAlone() {
        var programFiles = new[] {
            Allow(TrustedInstallerSid, 0x1F01FF),
            Allow(SystemSid, 0x1301BF),
            Allow(SystemSid, 0x10000000),
            Allow(AdministratorsSid, 0x1301BF),
            Allow(AdministratorsSid, 0x10000000),
            Allow(UsersSid, 0x1200A9),
            Allow(UsersSid, unchecked((int)0xA0000000)),
            Allow(CreatorOwnerSid, 0x10000000),
            Allow("S-1-15-2-1", 0x1200A9),
            Allow("S-1-15-2-2", unchecked((int)0xA0000000)),
        };

        Assert.Null(PluginFolderAccessDecision.ChangeableBy(programFiles));
    }

    [Fact]
    public void AnEmptyList_IsNoOnesToChange()
        => Assert.Null(PluginFolderAccessDecision.ChangeableBy(Array.Empty<KeyValuePair<string, int>>()));

    // Each right that lets its holder put, remove or rename what is in the folder, or change who may.
    [Theory]
    [InlineData(0x2)]        // FILE_ADD_FILE
    [InlineData(0x4)]        // FILE_ADD_SUBDIRECTORY
    [InlineData(0x40)]       // FILE_DELETE_CHILD
    [InlineData(0x10000)]    // DELETE
    [InlineData(0x40000)]    // WRITE_DAC
    [InlineData(0x80000)]    // WRITE_OWNER
    [InlineData(0x10000000)] // GENERIC_ALL
    [InlineData(0x40000000)] // GENERIC_WRITE
    public void AnyRightToChangeTheFolder_ForAnyoneElse_IsNamed(int mask)
        => Assert.Equal(UsersSid, PluginFolderAccessDecision.ChangeableBy(new[] { Allow(SystemSid, 0x1F01FF), Allow(UsersSid, mask | 0x1200A9) }));

    // ProgramData\Lian-Li as measured: Users may create files and folders, and write attributes.
    [Fact]
    public void AFolderUsersMayCreateFilesIn_IsNamedForUsers()
        => Assert.Equal(UsersSid, PluginFolderAccessDecision.ChangeableBy(new[] { Allow(AdministratorsSid, 0x1F01FF), Allow(UsersSid, 0x116) }));

    // A portable FanControl unpacked into a user's own folder: the user has full control.
    [Fact]
    public void AUsersOwnFolder_IsNamedForTheFirstSuchTrustee()
        => Assert.Equal(UserSid, PluginFolderAccessDecision.ChangeableBy(new[] { Allow(SystemSid, 0x1F01FF), Allow(UserSid, 0x1F01FF), Allow("S-1-1-0", 0x1F01FF) }));

    // Reading, writing attributes and extended attributes, and synchronising change nothing in the folder.
    [Fact]
    public void RightsThatChangeNothingInTheFolder_AreNotCounted()
        => Assert.Null(PluginFolderAccessDecision.ChangeableBy(new[] { Allow(UsersSid, 0x1 | 0x8 | 0x10 | 0x20 | 0x80 | 0x100 | 0x20000 | 0x100000 | unchecked((int)0x80000000) | 0x20000000) }));

    [Fact]
    public void ChangeableBy_RejectsANullList()
        => Assert.Throws<ArgumentNullException>(() => PluginFolderAccessDecision.ChangeableBy(null!));

    [Theory]
    [InlineData("S-1-5-18", true)]
    [InlineData("S-1-5-32-544", true)]
    [InlineData("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464", true)]
    [InlineData("S-1-3-0", false)] // CREATOR OWNER owns nothing itself
    [InlineData("S-1-5-21-1-2-3-1001", false)]
    public void OnlyTheSystemsOwners_AreTrusted(string owner, bool trusted)
        => Assert.Equal(trusted, PluginFolderAccessDecision.IsTrustedOwner(owner));
}
