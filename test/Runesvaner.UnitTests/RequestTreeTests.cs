using Runesvaner;

namespace Runesvaner.UnitTests;

public sealed class RequestTreeTests
{
    [Fact]
    public void BuildNestsChildrenUnderTheirParentInStartOrder()
    {
        var start = new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero);
        var parent = Record("parent", null, start.AddSeconds(1));
        var late = Record("child-late", "parent", start.AddSeconds(3));
        var early = Record("child-early", "parent", start.AddSeconds(2));
        var other = Record("other", null, start);

        var tree = RunesvanerRequestTrees.Build([late, early, parent, other]);

        Assert.Equal(["other", "parent"], tree.Select(node => node.Record.RequestId));
        Assert.Equal(["child-early", "child-late"], tree[1].Children.Select(node => node.Record.RequestId));
    }

    [Fact]
    public void BuildKeepsOrphansAndCyclesVisible()
    {
        var start = new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero);
        var orphan = Record("orphan", "missing-parent", start);
        var a = Record("a", "b", start.AddSeconds(1));
        var b = Record("b", "a", start.AddSeconds(2));

        var tree = RunesvanerRequestTrees.Build([orphan, a, b]);

        var flattened = Flatten(tree).ToArray();
        Assert.Equal(3, flattened.Length);
        Assert.Equal(["a", "b", "orphan"], flattened.Select(node => node.Record.RequestId).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void BuildReturnsEmptyWhenThereAreNoRecords()
    {
        Assert.Empty(RunesvanerRequestTrees.Build([]));
    }

    private static IEnumerable<RunesvanerRequestTreeNode> Flatten(IEnumerable<RunesvanerRequestTreeNode> nodes)
    {
        foreach (var node in nodes)
        {
            yield return node;

            foreach (var child in Flatten(node.Children))
            {
                yield return child;
            }
        }
    }

    private static RunesvanerRequestRecord Record(string id, string? parentId, DateTimeOffset startedAt) => new(
        "runesvaner.request.v1",
        id,
        "Chat",
        "test",
        "model-1",
        "model-1",
        startedAt,
        1_000,
        null,
        "Ok",
        null,
        [],
        null,
        SessionId: "tree-test",
        ParentRequestId: parentId);
}
