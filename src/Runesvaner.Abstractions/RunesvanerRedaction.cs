namespace Runesvaner;

/// <summary>Redaction helpers for sensitive HTTP headers and content.</summary>
public static class RunesvanerRedaction
{
    /// <summary>Replacement value used for sensitive headers.</summary>
    public const string RedactedValue = "[redacted]";

    /// <summary>Returns whether a header is on the sensitive denylist.</summary>
    public static bool IsSensitiveHeader(string name)
        => SensitiveHeaders.Contains(name);

    /// <summary>
    /// Returns whether a string can be an HTTP header name at all: RFC 7230 token characters, at most 128 of
    /// them. A configured name outside that grammar cannot match anything on the wire, so accepting it would
    /// advertise a diagnostic that silently never fills in.
    /// </summary>
    /// <param name="name">The candidate header name.</param>
    /// <returns>True when the name is well formed.</returns>
    public static bool IsUsableName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 128)
        {
            return false;
        }

        foreach (var c in name)
        {
            // RFC 7230 token characters. Anything else cannot be a header name on the wire, so a configured
            // name outside this grammar can never match a real header and would advertise a diagnostic that
            // silently never fills in.
            var token = c is '!' or '#' or '$' or '%' or '&' or '\u0027' or '*' or '+' or '-' or '.' or '^'
                or '_' or '`' or '|' or '~'
                || c >= '0' && c <= '9'
                || c >= 'a' && c <= 'z'
                || c >= 'A' && c <= 'Z';

            if (!token)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Returns a copy of the headers with sensitive values redacted.</summary>
    public static IReadOnlyDictionary<string, string> RedactHeaders(
        IEnumerable<KeyValuePair<string, string>> headers)
    {
        ArgumentNullException.ThrowIfNull(headers);

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var header in headers)
        {
            result[header.Key] = IsSensitiveHeader(header.Key)
                ? RedactedValue
                : header.Value;
        }

        return result;
    }

    private static readonly HashSet<string> SensitiveHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "authorization",
        "proxy-authorization",
        "api-key",
        "x-api-key",
        "cookie",
        "set-cookie",
        "x-goog-api-key",
        "x-amz-security-token"
    };
}

/// <summary>
/// File permission helpers for local Runesvaner data. Captures can contain prompt text, so the storage files
/// are restricted to the account that created them (docs/09-security-privacy.md §5).
/// </summary>
public static class RunesvanerFileSecurity
{
    /// <summary>Owner-only file mode (0600).</summary>
    public const UnixFileMode OwnerFileMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>Owner-only directory mode (0700).</summary>
    public const UnixFileMode OwnerDirectoryMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>
    /// Gets the reason the most recent restriction failed, or null when the last one succeeded. File
    /// permissions are a privacy control, so a failure must be observable rather than silently forgiven:
    /// some filesystems (FAT, exFAT media, network shares without ACL support) cannot express owner-only
    /// access at all, and an operator choosing one of those needs to know the promise is not being kept.
    /// </summary>
    public static string? LastRestrictionError { get; private set; }

    /// <summary>Restricts a file to owner read/write (Unix 0600, or an owner-only DACL on Windows).</summary>
    /// <param name="path">The file to restrict.</param>
    public static void RestrictFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        if (OperatingSystem.IsWindows())
        {
            TryRestrict(path, directory: false);
            return;
        }

        TrySetMode(path, OwnerFileMode);
    }

    /// <summary>
    /// Restricts a directory to the owner (Unix 0700, or an owner-only inheritable DACL on Windows). The
    /// directory restriction is what covers files created later, including the SQLite <c>-wal</c> and
    /// <c>-shm</c> sidecars, which docs/09 §5 requires to carry the same protection as the database.
    /// </summary>
    /// <param name="path">The directory to restrict.</param>
    public static void RestrictDirectory(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        if (OperatingSystem.IsWindows())
        {
            TryRestrict(path, directory: true);
            return;
        }

        TrySetMode(path, OwnerDirectoryMode);
    }

    private static void TrySetMode(string path, UnixFileMode mode)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(path, mode);
            LastRestrictionError = null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LastRestrictionError = $"{path}: {exception.Message}";
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void TryRestrict(string path, bool directory)
    {
        try
        {
            var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var user = identity.User
                ?? throw new InvalidOperationException("The current process has no user security identifier.");

            var rule = new System.Security.AccessControl.FileSystemAccessRule(
                user,
                System.Security.AccessControl.FileSystemRights.FullControl,
                directory
                    ? System.Security.AccessControl.InheritanceFlags.ContainerInherit
                        | System.Security.AccessControl.InheritanceFlags.ObjectInherit
                    : System.Security.AccessControl.InheritanceFlags.None,
                System.Security.AccessControl.PropagationFlags.None,
                System.Security.AccessControl.AccessControlType.Allow);

            if (directory)
            {
                var security = new System.Security.AccessControl.DirectorySecurity();
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                security.AddAccessRule(rule);
                new System.IO.DirectoryInfo(path).SetAccessControl(security);
            }
            else
            {
                var security = new System.Security.AccessControl.FileSecurity();
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                security.AddAccessRule(rule);
                new System.IO.FileInfo(path).SetAccessControl(security);
            }

            LastRestrictionError = null;
        }
        catch (Exception exception) when (
            exception is UnauthorizedAccessException
                or IOException
                or System.Security.AccessControl.PrivilegeNotHeldException
                or InvalidOperationException
                or PlatformNotSupportedException)
        {
            LastRestrictionError = $"{path}: {exception.Message}";
        }
    }
}