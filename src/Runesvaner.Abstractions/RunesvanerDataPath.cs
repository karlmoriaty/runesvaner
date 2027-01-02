namespace Runesvaner;

/// <summary>
/// Validates a configured capture root before anything is created in it or has its permissions tightened.
/// </summary>
/// <remarks>
/// Both stores do more than read from the directory they are handed: <see cref="IRunesvanerStore"/>
/// implementations create their layout and call <c>RunesvanerFileSecurity.RestrictDirectory</c> on it, which on
/// Windows replaces the directory's DACL with an owner-only one. A path that arrives from configuration an
/// operator did not type - <c>Studio:DataPath</c> in an <c>appsettings.json</c> from a cloned repository, or
/// <c>RUNESVANER_DATA_PATH</c> inherited from a CI environment - therefore has to be judged before that happens
/// (docs/09-security-privacy.md §5: paths are a configured root plus fixed subdirectories, and <c>..</c> is
/// rejected).
/// <para>
/// The interesting rule is not traversal, it is <em>not somebody else's directory</em>. Filesystem roots, the
/// user's home, and any non-empty directory that does not already look like a capture are refused: those are
/// exactly the places a mis-set variable points, and tightening permissions on one is the failure the operator
/// cannot undo from the tool that caused it.
/// </para>
/// </remarks>
public static class RunesvanerDataPath
{
    /// <summary>Gets the conventional directory name for a capture.</summary>
    public const string DefaultDirectoryName = ".runesvaner";

    /// <summary>
    /// Resolves and validates a configured capture root.
    /// </summary>
    /// <param name="configured">The path as configured.</param>
    /// <param name="setting">Where the value came from, for the error message.</param>
    /// <returns>The absolute path, with no traversal segments.</returns>
    /// <exception cref="InvalidOperationException">The path is unusable as a capture root.</exception>
    public static string Validate(string? configured, string setting)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(setting);

        if (string.IsNullOrWhiteSpace(configured))
        {
            throw new InvalidOperationException(
                $"{setting} is empty. A capture root must be a directory path.");
        }

        // Checked on the raw value: Path.GetFullPath collapses ".." quietly, so by the time the resolved form
        // exists the escape has already happened and nothing says it did.
        if (HasTraversal(configured))
        {
            throw new InvalidOperationException(
                $"{setting} = \"{configured}\" contains a parent-directory segment. Capture roots must be given "
                + "as a concrete directory (docs/09-security-privacy.md §5 rejects \"..\").");
        }

        var full = Path.GetFullPath(configured);

        if (IsRoot(full))
        {
            throw new InvalidOperationException(
                $"{setting} = \"{full}\" is a filesystem root. Runesvaner tightens permissions on the capture "
                + "root, so it cannot be pointed at one.");
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        if (!string.IsNullOrWhiteSpace(home)
            && PathEquals(full, Path.GetFullPath(home)))
        {
            throw new InvalidOperationException(
                $"{setting} = \"{full}\" is the user's home directory. Point it at a subdirectory instead, "
                + "for example ~/.runesvaner.");
        }

        if (IsDeviceOrUncPath(full))
        {
            throw new InvalidOperationException(
                $"{setting} = \"{full}\" uses a device or UNC namespace, which cannot be a capture root.");
        }

        var info = new DirectoryInfo(full);

        if (info.LinkTarget is not null)
        {
            // docs/09 §5 refuses to write through a link target: the capture would land wherever the link points,
            // and the permission change would too.
            throw new InvalidOperationException(
                $"{setting} = \"{full}\" is a symbolic link to \"{info.LinkTarget}\". Use the target directory "
                + "itself, or a different path.");
        }

        if (!info.Exists)
        {
            // Nothing to damage: the store will create this directory and own it from the start.
            return full;
        }

        if (LooksLikeCapture(info))
        {
            return full;
        }

        if (DirectoryExistsWithName(info, DefaultDirectoryName) || IsNamedLikeCapture(full))
        {
            return full;
        }

        if (HasAnyEntry(info))
        {
            throw new InvalidOperationException(
                $"{setting} = \"{full}\" is an existing, non-empty directory that is not a Runesvaner capture. "
                + "Runesvaner creates files in the capture root and restricts its permissions to the owner, which "
                + "would change access to the data already there. Choose an empty directory or a path ending in "
                + "\"" + DefaultDirectoryName + "\".");
        }

        return full;
    }

    /// <summary>
    /// Checks only the shapes that make a path unsafe to name at all, without judging whether the directory may
    /// have its permissions changed. Use it for a capture being opened to read: an attachment sitting in a
    /// downloaded folder is a perfectly good thing to report on, and refusing that would make the read-only path
    /// no more usable than the writable one.
    /// </summary>
    /// <param name="configured">The path as configured.</param>
    /// <param name="setting">Where the value came from, for the error message.</param>
    /// <returns>The absolute path.</returns>
    /// <exception cref="InvalidOperationException">The path traverses upward or names a device namespace.</exception>
    public static string ValidateRootShapeOnly(string? configured, string setting)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(setting);

        if (string.IsNullOrWhiteSpace(configured))
        {
            throw new InvalidOperationException(
                $"{setting} is empty. A capture path must name a directory.");
        }

        if (HasTraversal(configured))
        {
            throw new InvalidOperationException(
                $"{setting} = \"{configured}\" contains a parent-directory segment. Capture paths must be given "
                + "as a concrete directory (docs/09-security-privacy.md §5 rejects \"..\").");
        }

        var full = Path.GetFullPath(configured);

        if (IsRoot(full) || IsDeviceOrUncPath(full))
        {
            throw new InvalidOperationException(
                $"{setting} = \"{full}\" is a filesystem root, device namespace, or UNC path, and cannot hold a "
                + "capture.");
        }

        return full;
    }

    /// <summary>
    /// Returns whether a directory already holds a capture, by either backend.
    /// </summary>
    /// <param name="directory">The directory to inspect.</param>
    /// <returns>True when the layout is recognizably Runesvaner's.</returns>
    public static bool LooksLikeCapture(DirectoryInfo directory)
    {
        ArgumentNullException.ThrowIfNull(directory);

        if (File.Exists(Path.Combine(directory.FullName, "runesvaner.db"))
            || Directory.Exists(Path.Combine(directory.FullName, "sessions")))
        {
            return true;
        }

        // A JSONL capture written by another machine may arrive without the sessions directory name, and a
        // directory holding only Runesvaner's own files is unmistakably a capture.
        try
        {
            return Array.Exists(
                directory.GetFiles("*.jsonl"),
                file => file.Length > 0 && StartsLikeCaptureFile(file));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool StartsLikeCaptureFile(FileInfo file)
    {
        using var stream = file.OpenRead();
        using var reader = new StreamReader(stream);

        // The first non-empty line has to be a Runesvaner event envelope.
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            return line.Contains("\"runesvaner.event.", StringComparison.Ordinal)
                || line.Contains("\"schema\":\"runesvaner.", StringComparison.Ordinal);
        }

        return false;
    }

    private static bool HasTraversal(string path)
    {
        var segments = path.Split('/', '\\');
        return Array.Exists(segments, segment => segment == "..");
    }

    private static bool IsRoot(string full)
    {
        var root = Path.GetPathRoot(full);

        if (string.IsNullOrEmpty(root))
        {
            return false;
        }

        return PathEquals(full, root)
            || PathEquals(full, root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
    }

    private static bool IsDeviceOrUncPath(string full)
        => full.StartsWith(@"\?", StringComparison.Ordinal)
            || full.StartsWith(@"\.", StringComparison.Ordinal)
            || full.StartsWith(@"\", StringComparison.Ordinal);

    private static bool PathEquals(string left, string right)
        => string.Equals(
            left.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            right.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static bool DirectoryExistsWithName(DirectoryInfo directory, string name)
        => string.Equals(directory.Name, name, StringComparison.OrdinalIgnoreCase);

    private static bool IsNamedLikeCapture(string full)
    {
        var name = new DirectoryInfo(full).Name;

        return name.Contains("runesvaner", StringComparison.OrdinalIgnoreCase)
            || name.Contains("capture", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasAnyEntry(DirectoryInfo directory)
    {
        try
        {
            return directory.EnumerateFiles().Any() || directory.EnumerateDirectories().Any();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Unreadable is treated as containing something: the conservative answer is to refuse.
            return true;
        }
    }
}
