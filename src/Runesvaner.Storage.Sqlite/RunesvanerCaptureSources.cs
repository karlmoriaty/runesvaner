using Runesvaner.Storage.Jsonl;

namespace Runesvaner.Storage.Sqlite;

/// <summary>
/// Resolves which capture a data directory actually holds. The library writes SQLite by default while the AOT
/// CLI writes JSONL, so a tool that assumed one format reported nothing about captures stored the other way.
/// The directory is inspected rather than guessed (docs/05-technical-design.md §9.3).
/// </summary>
public static class RunesvanerCaptureSources
{
    /// <summary>The SQLite database file name inside a data directory.</summary>
    public const string DatabaseFileName = "runesvaner.db";

    /// <summary>Returns whether the directory contains a SQLite capture.</summary>
    /// <param name="dataPath">The capture directory.</param>
    public static bool HasSqliteDatabase(string dataPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataPath);

        return File.Exists(Path.Combine(dataPath, DatabaseFileName));
    }

    /// <summary>Names the backend a directory resolves to, for diagnostics and status output.</summary>
    /// <param name="dataPath">The capture directory.</param>
    public static string Describe(string dataPath)
        => HasSqliteDatabase(dataPath) ? "sqlite" : "jsonl";

    /// <summary>
    /// Opens the capture as a query store. The caller owns disposal.
    /// </summary>
    /// <param name="dataPath">The capture directory.</param>
    public static IRunesvanerQueryStore Open(string dataPath)
        => HasSqliteDatabase(dataPath)
            ? new SqliteRunesvanerStore(Path.Combine(dataPath, DatabaseFileName))
            : new JsonlRunesvanerQueryStore(dataPath);

    /// <summary>
    /// Reads every record from whichever backend is present, so CLI commands and Studio do not each reimplement
    /// the decision and disagree about what a directory contains.
    /// </summary>
    /// <param name="dataPath">The capture directory.</param>
    public static IReadOnlyList<RunesvanerRequestRecord> ReadAll(string dataPath)
    {
        if (!HasSqliteDatabase(dataPath))
        {
            return [.. JsonlRunesvanerStore.ReadAll(dataPath)];
        }

        using var store = new SqliteRunesvanerStore(Path.Combine(dataPath, DatabaseFileName));

        return store
            .ReadRequestsAsync(null, RunesvanerQueryFilter.Unbounded, CancellationToken.None)
            .AsTask()
            .GetAwaiter()
            .GetResult();
    }
}
