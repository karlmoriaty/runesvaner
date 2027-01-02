namespace Runesvaner;

/// <summary>One request in a parent/child tree, with its linked child requests in start order.</summary>
/// <param name="Record">The request itself.</param>
/// <param name="Children">Requests whose <see cref="RunesvanerRequestRecord.ParentRequestId"/> is this request.</param>
public sealed record RunesvanerRequestTreeNode(
    RunesvanerRequestRecord Record,
    IReadOnlyList<RunesvanerRequestTreeNode> Children);

/// <summary>
/// Builds the agent-step tree from flat request records. A child without its parent in the capture (or a
/// parent cycle) still appears as a root so no record is silently dropped from the view.
/// </summary>
public static class RunesvanerRequestTrees
{
    /// <summary>
    /// Groups records by <see cref="RunesvanerRequestRecord.ParentRequestId"/>. Roots are ordered by start
    /// time then request id; children are ordered the same way.
    /// </summary>
    /// <param name="records">The flat records to arrange.</param>
    /// <returns>Root nodes covering every supplied record exactly once.</returns>
    public static IReadOnlyList<RunesvanerRequestTreeNode> Build(IEnumerable<RunesvanerRequestRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);

        var list = records.ToArray();
        var knownIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var record in list)
        {
            knownIds.Add(record.RequestId);
        }

        var childrenByParent = new Dictionary<string, List<RunesvanerRequestRecord>>(StringComparer.Ordinal);

        foreach (var record in list)
        {
            if (record.ParentRequestId is not { Length: > 0 } parentId ||
                string.Equals(parentId, record.RequestId, StringComparison.Ordinal) ||
                !knownIds.Contains(parentId))
            {
                continue;
            }

            if (!childrenByParent.TryGetValue(parentId, out var children))
            {
                children = [];
                childrenByParent[parentId] = children;
            }

            children.Add(record);
        }

        var visited = new HashSet<string>(StringComparer.Ordinal);
        var roots = new List<RunesvanerRequestTreeNode>();

        foreach (var record in Ordered(list))
        {
            // A record with no parent, or whose parent is absent from the capture, starts a tree.
            var isRoot = record.ParentRequestId is not { Length: > 0 } parentId
                || string.Equals(parentId, record.RequestId, StringComparison.Ordinal)
                || !knownIds.Contains(parentId);

            if (isRoot && visited.Add(record.RequestId))
            {
                roots.Add(Visit(record));
            }
        }

        // A parent cycle has no root; surface its members in start order instead of dropping them.
        foreach (var record in Ordered(list))
        {
            if (visited.Add(record.RequestId))
            {
                roots.Add(Visit(record));
            }
        }

        return roots;

        RunesvanerRequestTreeNode Visit(RunesvanerRequestRecord record)
        {
            var children = new List<RunesvanerRequestTreeNode>();

            if (childrenByParent.TryGetValue(record.RequestId, out var candidates))
            {
                foreach (var child in Ordered(candidates))
                {
                    if (visited.Add(child.RequestId))
                    {
                        children.Add(Visit(child));
                    }
                }
            }

            return new RunesvanerRequestTreeNode(record, children);
        }
    }

    private static IEnumerable<RunesvanerRequestRecord> Ordered(IEnumerable<RunesvanerRequestRecord> records)
        => records
            .OrderBy(record => record.StartedAtUtc)
            .ThenBy(record => record.RequestId, StringComparer.Ordinal);
}
