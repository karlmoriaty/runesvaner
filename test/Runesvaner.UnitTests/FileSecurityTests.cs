using System.Security.AccessControl;
using System.Security.Principal;
using Runesvaner;

namespace Runesvaner.UnitTests;

public sealed class FileSecurityTests
{
    [Fact]
    public void RestrictionReportsSuccessOnAnyPlatform()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "runesvaner-filesec-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        try
        {
            var file = Path.Combine(directory, "capture.jsonl");
            File.WriteAllText(file, "payload");

            RunesvanerFileSecurity.RestrictFile(file);

            Assert.Null(RunesvanerFileSecurity.LastRestrictionError);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void WindowsGrantsAccessToTheCurrentAccountOnly()
    {
        if (!OperatingSystem.IsWindows())
        {
            // The Unix half of this contract is asserted by RetentionTests, which checks the 0600/0700 modes.
            Assert.Skip("NTFS access control lists only exist on Windows.");
        }

        var directory = Path.Combine(
            Path.GetTempPath(),
            "runesvaner-acl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        try
        {
            var file = Path.Combine(directory, "capture.db");
            File.WriteAllText(file, "payload");

            RunesvanerFileSecurity.RestrictFile(file);
            Assert.Null(RunesvanerFileSecurity.LastRestrictionError);

            var identity = WindowsIdentity.GetCurrent();
            Assert.NotNull(identity.User);

            var access = new FileInfo(file).GetAccessControl(AccessControlSections.Access);

            // Replacing the descriptor rather than appending to it is the point: while inherited rules remain,
            // Authenticated Users inherit read access from the parent folder and the capture is readable by
            // anyone on the machine, which is exactly what docs/09-security-privacy.md promises against.
            Assert.True(
                access.AreAccessRulesProtected,
                "inherited access rules are still present, so the file is not owner-only");

            var allowed = AllowedSids(access);

            Assert.NotEmpty(allowed);
            Assert.All(allowed, sid => Assert.Equal(identity.User!.Value, sid));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// SIDs holding explicit or inherited access. Enumerating inherited rules together with explicit ones is
    /// deliberate: NTFS reports the applied descriptor rather than which flag each entry carries, and the
    /// promise in docs/09-security-privacy.md §5 is about who can read the file, not about a flag.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string[] AllowedSids(FileSystemSecurity access)
        => access
            .GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<System.Security.AccessControl.FileSystemAccessRule>()
            .Where(rule => rule.AccessControlType == System.Security.AccessControl.AccessControlType.Allow)
            .Select(rule => ((SecurityIdentifier)rule.IdentityReference).Value)
            .ToArray();

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void WindowsDirectoryRestrictionPropagatesToCapturesCreatedLater()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("NTFS access control lists only exist on Windows.");
        }

        var directory = Path.Combine(
            Path.GetTempPath(),
            "runesvaner-acl-dir-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        try
        {
            RunesvanerFileSecurity.RestrictDirectory(directory);
            Assert.Null(RunesvanerFileSecurity.LastRestrictionError);

            // The SQLite -wal and -shm sidecars are created long after the store opens, so docs/09 §5 can only
            // be honoured for them through inheritance from the restricted directory.
            var later = Path.Combine(directory, "capture.db-wal");
            File.WriteAllText(later, "sidecar");

            var identity = WindowsIdentity.GetCurrent();
            var access = new FileInfo(later).GetAccessControl(AccessControlSections.Access);

            var allowed = AllowedSids(access);

            Assert.NotEmpty(allowed);
            Assert.All(allowed, sid => Assert.Equal(identity.User!.Value, sid));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
