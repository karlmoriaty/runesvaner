using System.Globalization;
using Runesvaner;
using Runesvaner.Storage.Jsonl;
using Runesvaner.Storage.Sqlite;

namespace Runesvaner.UnitTests;

/// <summary>
/// Covers validating a configured capture root before a store creates anything in it or tightens its permissions
/// (docs/09-security-privacy.md §5). The permission change is the reason this belongs in the store constructor and
/// not only in the CLI: on Windows the restriction replaces the directory's DACL, so a path that arrived from an
/// inherited environment variable or a cloned appsettings.json can strip access from a tree the tool was never
/// meant to own.
/// </summary>
public sealed class DataPathValidationTests
{
    [Fact]
    public void ATraversalPathIsRefusedByThatName()
    {
        var directory = CreateDirectory();
        var escape = Path.Combine(directory, "..", "somewhere-else");

        var failure = Assert.Throws<InvalidOperationException>(
            () => RunesvanerDataPath.Validate(escape, "Studio:DataPath"));

        Assert.Contains("parent-directory", failure.Message, StringComparison.Ordinal);
        Assert.Contains("Studio:DataPath", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAbsolutePathThatEscapesItsPrefixIsStillRefused()
    {
        // Path.GetFullPath would quietly collapse this, so the check has to run on the configured text.
        var directory = CreateDirectory();

        Assert.Throws<InvalidOperationException>(
            () => RunesvanerDataPath.Validate(directory + "/../x", "StoragePath"));
    }

    [Fact]
    public void EmptyAndBlankRootsAreRefused()
    {
        Assert.Throws<InvalidOperationException>(() => RunesvanerDataPath.Validate(null!, "StoragePath"));
        Assert.Throws<InvalidOperationException>(() => RunesvanerDataPath.Validate("   ", "StoragePath"));
    }

    [Fact]
    public void TheFilesystemRootIsRefused()
    {
        var root = Path.GetPathRoot(AppContext.BaseDirectory) ?? "/";

        Assert.Throws<InvalidOperationException>(
            () => RunesvanerDataPath.Validate(root, "Studio:DataPath"));
    }

    [Fact]
    public void TheUserProfileIsRefused()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        if (string.IsNullOrWhiteSpace(home))
        {
            return;
        }

        var failure = Assert.Throws<InvalidOperationException>(
            () => RunesvanerDataPath.Validate(home, "RUNESVANER_DATA_PATH"));

        Assert.Contains("home directory", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnExistingNonEmptyUnrelatedDirectoryIsRefused()
    {
        var directory = CreateDirectory();
        File.WriteAllText(Path.Combine(directory, "notes.txt"), "someone's data");

        var failure = Assert.Throws<InvalidOperationException>(
            () => RunesvanerDataPath.Validate(directory, "Studio:DataPath"));

        Assert.Contains("not a Runesvaner capture", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADirectoryContainingAnExistingCaptureIsKept()
    {
        // The whole point of accepting an existing capture: re-opening one must not be blocked because it is full.
        var directory = CreateDirectory();
        var store = new JsonlRunesvanerStore(directory);
        await store.WriteAsync(Record("keep-1"), TestContext.Current.CancellationToken);

        var reopened = new JsonlRunesvanerStore(directory);

        Assert.NotNull(reopened);
        Assert.Equal(directory, RunesvanerDataPath.Validate(directory, "StoragePath"));
    }

    [Fact]
    public async Task ASqliteDatabaseDirectoryMakesTheRootUsable()
    {
        var directory = CreateDirectory();
        using (var store = new SqliteRunesvanerStore(Path.Combine(directory, "runesvaner.db")))
        {
            await store.WriteAsync(Record("keep-1"), TestContext.Current.CancellationToken);
        }

        // Unrelated files next to the database must not make it look foreign either.
        File.WriteAllText(Path.Combine(directory, "README.md"), "handy notes");

        Assert.Equal(directory, RunesvanerDataPath.Validate(directory, "Studio:DataPath"));
    }

    [Fact]
    public void ANewDirectoryIsAcceptedBecauseNothingLivesThereYet()
    {
        var parent = CreateDirectory();
        var planned = Path.Combine(parent, "captures", "2026-11");

        Assert.Equal(planned, RunesvanerDataPath.Validate(planned, "StoragePath"));

        Directory.Delete(parent, recursive: true);
    }

    [Theory]
    [InlineData(".runesvaner")]
    [InlineData("runesvaner-captures")]
    [InlineData("MyCapture")]
    public void ADirectoryNamedForThePurposeIsAcceptedEvenWithDataInIt(string name)
    {
        var parent = CreateDirectory();
        var directory = Path.Combine(parent, name);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "previous-20261127.jsonl"), "not a capture");

        Assert.Equal(directory, RunesvanerDataPath.Validate(directory, "StoragePath"));
    }

    [Fact]
    public void ASymlinkedRootIsRefused()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Creating a directory symlink on Windows needs elevated privileges or developer mode.");
        }

        var parent = CreateDirectory();
        var target = Path.Combine(parent, "real-data");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "keep.txt"), "x");

        var link = Path.Combine(parent, "pointing-elsewhere");
        Directory.CreateSymbolicLink(link, target);

        var failure = Assert.Throws<InvalidOperationException>(
            () => RunesvanerDataPath.Validate(link, "RUNESVANER_DATA_PATH"));

        Assert.Contains("symbolic link", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    [System.Runtime.Versioning.SupportedOSPlatform("macos")]
    public void AStoreRefusesThePathAndLeavesTheDirectoryUntouched()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            Assert.Skip("The assertion reads Unix permission bits, which Windows ACLs do not have.");
        }

        var directory = CreateDirectory();
        var victim = Path.Combine(directory, "payload");
        Directory.CreateDirectory(victim);
        File.SetUnixFileMode(victim, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        File.WriteAllText(Path.Combine(victim, "data.txt"), "important");

        Assert.Throws<InvalidOperationException>(
            () => new JsonlRunesvanerStore(victim));

        // The refusal has to happen before the permission change, or the guard would cause the damage it prevents.
        var mode = File.GetUnixFileMode(victim);
        Assert.True(
            mode.HasFlag(UnixFileMode.GroupRead) && mode.HasFlag(UnixFileMode.OtherRead),
            $"the rejected path had its permissions changed anyway: {mode}");

        Assert.False(Directory.Exists(Path.Combine(victim, "sessions")));

        Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public void TheSqliteStoreRefusesBeforeCreatingTheDatabase()
    {
        var directory = CreateDirectory();
        File.WriteAllText(Path.Combine(directory, "ledger.csv"), "a,b");

        var database = Path.Combine(directory, "runesvaner.db");

        Assert.Throws<InvalidOperationException>(() => new SqliteRunesvanerStore(database));
        Assert.False(File.Exists(database));
    }

    private static RunesvanerRequestRecord Record(string id) => new(
        "runesvaner.request.v1",
        id,
        "Chat",
        "openai",
        "echo-1",
        null,
        DateTimeOffset.UtcNow,
        1_000,
        null,
        "Ok",
        null,
        [],
        null,
        null,
        null,
        "session-datapath");

    private static string CreateDirectory()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "datapath-fixture-" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(path);
        return path;
    }
}
