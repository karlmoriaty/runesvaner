using System.Globalization;
using System.Text;
using System.Text.Json;
using Runesvaner;
using Runesvaner.Storage.Jsonl;

namespace Runesvaner.IntegrationTests;

/// <summary>
/// Covers reading a capture directory that holds a record designed to hurt the reader
/// (docs/09-security-privacy.md §5). The property worth testing is not that bad lines are skipped - the store
/// always did that - but that the broken bound is named, that the good records around it survive, and that a
/// line too long to hold is never assembled in the first place.
/// </summary>
public sealed class JsonlReadLimitTests
{
    private const string RecordPrefix = "{\"schema\":\"runesvaner.request.v1\",";

    [Fact]
    public void OverLongLine_IsSkippedByNameAndTheRestOfTheCaptureStillReads()
    {
        using var fixture = new Fixture();
        fixture.Write("before");
        fixture.Write("after");

        // Longer than any record this tool writes, and otherwise well formed, so the only bound it breaks is
        // the length one.
        fixture.Append("{\"Tags\":{\"pad\":\"" + new string('x', RunesvanerJsonLimits.MaxLineLength) + "\"}}");

        var audit = new RunesvanerReadAudit();
        var records = JsonlRunesvanerStore.ReadAll(fixture.CaptureDirectory, audit).ToArray();

        Assert.Equal(["before", "after"], records.Select(record => record.RequestId).ToArray());
        Assert.Equal(1, audit.Rejected);
        Assert.Equal(1, audit.OverLineLength);
        Assert.Equal(0, audit.OverDepth);
        Assert.Equal("1 skipped: 1 over the line-length bound", audit.ToString());

        // Named well enough that a human can open the file at the right row.
        Assert.Contains(Path.GetFileName(fixture.SessionFile), audit.Examples()[0], StringComparison.Ordinal);
        Assert.Contains(":3 ", audit.Examples()[0], StringComparison.Ordinal);
    }

    [Fact]
    public void DeeplyNestedLine_IsSkippedBeforeTheParserCanRecurse()
    {
        using var fixture = new Fixture();
        fixture.Write("ok-1");

        var depth = RunesvanerJsonLimits.MaxDepth * 4;
        var nesting = new StringBuilder();

        for (var i = 0; i < depth; i++)
        {
            nesting.Append("{\"x\":");
        }

        nesting.Append('1');

        for (var i = 0; i < depth; i++)
        {
            nesting.Append('}');
        }

        fixture.Append(nesting.ToString());

        var audit = new RunesvanerReadAudit();
        var records = JsonlRunesvanerStore.ReadAll(fixture.CaptureDirectory, audit).ToArray();

        Assert.Equal("ok-1", Assert.Single(records).RequestId);
        Assert.Equal(1, audit.OverDepth);
        Assert.Equal("1 skipped: 1 nested too deeply", audit.ToString());
    }

    [Fact]
    public void PropertyOverflowLine_IsSkippedByName()
    {
        using var fixture = new Fixture();
        fixture.Write("ok-1");

        var builder = new StringBuilder("{\"Tags\":{");
        for (var i = 0; i < RunesvanerJsonLimits.MaxPropertiesPerObject * 2; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
            }

            builder
                .Append("\"k")
                .Append(i.ToString(CultureInfo.InvariantCulture))
                .Append("\":1");
        }

        fixture.Append(builder.Append("}}").ToString());

        var audit = new RunesvanerReadAudit();
        var records = JsonlRunesvanerStore.ReadAll(fixture.CaptureDirectory, audit).ToArray();

        Assert.Equal("ok-1", Assert.Single(records).RequestId);
        Assert.Equal(1, audit.OverPropertyCount);
        Assert.Equal("1 skipped: 1 with too many properties", audit.ToString());
    }

    [Fact]
    public void HalfWrittenLine_IsReportedAsMalformed()
    {
        using var fixture = new Fixture();
        fixture.Write("ok-1");

        // What a process that died mid-append leaves behind.
        fixture.AppendNoNewLine(RecordPrefix + "\"RequestId\":\"cut\",\"Oper");

        var audit = new RunesvanerReadAudit();
        var records = JsonlRunesvanerStore.ReadAll(fixture.CaptureDirectory, audit).ToArray();

        Assert.Equal("ok-1", Assert.Single(records).RequestId);
        Assert.Equal(1, audit.Malformed);
        Assert.Equal("1 skipped: 1 not parseable", audit.ToString());
    }

    [Fact]
    public void ReadAllWithoutAnObserver_KeepsSkippingQuietly()
    {
        using var fixture = new Fixture();
        fixture.Write("ok-1");
        fixture.Append("not json at all");

        var records = JsonlRunesvanerStore.ReadAll(fixture.CaptureDirectory).ToArray();

        Assert.Equal("ok-1", Assert.Single(records).RequestId);
    }

    [Fact]
    public void ALargeLegitimateRecord_StaysInsideEveryBound()
    {
        using var fixture = new Fixture();

        // A record this library would actually write: both text fields at the content policy's character budget
        // plus an unusually generous tag set. If a bound rejects this, the bound is wrong, not the record.
        var tags = new Dictionary<string, string>();
        for (var i = 0; i < 400; i++)
        {
            tags["tag-" + i.ToString(CultureInfo.InvariantCulture)] = new string('v', 24);
        }

        var budget = new RunesvanerContentPolicy().MaxCharacters;

        fixture.Write(Record("fat") with
        {
            Tags = tags,
            Content = new RunesvanerContentCapture(
                budget,
                "hash-p",
                new string('p', budget),
                budget,
                "hash-r",
                new string('r', budget)),
        });

        var audit = new RunesvanerReadAudit();
        var read = Assert.Single(JsonlRunesvanerStore.ReadAll(fixture.CaptureDirectory, audit));

        Assert.Equal("fat", read.RequestId);
        Assert.Equal(budget, read.Content?.Prompt?.Length);
        Assert.Equal(0, audit.Rejected);
        Assert.Equal("clean", audit.ToString());
    }

    [Fact]
    public void CrlfSeparatedCapture_IsReadWhole()
    {
        using var fixture = new Fixture();

        File.WriteAllText(
            fixture.SessionFile,
            Line("crlf-1") + "\r\n" + Line("crlf-2") + "\r\n",
            new UTF8Encoding(false));

        var audit = new RunesvanerReadAudit();
        var records = JsonlRunesvanerStore.ReadAll(fixture.CaptureDirectory, audit).ToArray();

        Assert.Equal(["crlf-1", "crlf-2"], records.Select(record => record.RequestId).ToArray());
        Assert.Equal(0, audit.Rejected);
    }

    [Fact]
    public void ByteOrderMarkedCapture_IsReadWithoutSpoilingTheFirstRecord()
    {
        using var fixture = new Fixture();

        File.WriteAllText(
            fixture.SessionFile,
            Line("bom") + Environment.NewLine,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var records = JsonlRunesvanerStore.ReadAll(fixture.CaptureDirectory).ToArray();

        Assert.Equal("bom", Assert.Single(records).RequestId);
    }

    [Fact]
    public void OverLongLine_IsRefusedWhileReadingRatherThanAfterAssemblingIt()
    {
        using var fixture = new Fixture();
        fixture.Write("ok-1");

        var size = 40 * 1024 * 1024;
        fixture.Append("{\"pad\":\"" + new string('q', size) + "\"}");

        var before = GC.GetTotalAllocatedBytes(true);
        var records = JsonlRunesvanerStore.ReadAll(fixture.CaptureDirectory).ToArray();
        var allocated = GC.GetTotalAllocatedBytes(true) - before;

        Assert.Equal("ok-1", Assert.Single(records).RequestId);

        // The reader stops buffering at the bound and discards the remainder of the line, so the cost of
        // refusing a forty megabyte line is measured in megabytes. Assembling it first - what File.ReadLines
        // does - would cost at least the UTF-16 form of the whole line.
        Assert.True(
            allocated < size / 3,
            $"reading a {size / (1024 * 1024)} MB line allocated {allocated / 1024} KB");
    }

    private static string Line(string requestId)
        => JsonSerializer.Serialize(
            Record(requestId),
            RunesvanerJsonContext.Default.RunesvanerRequestRecord);

    private static RunesvanerRequestRecord Record(string requestId) => new(
        "runesvaner.request.v1",
        requestId,
        "Chat",
        "test",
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
        "session-limits");

    private sealed class Fixture : IDisposable
    {
        private readonly JsonlRunesvanerStore _store;

        public Fixture()
        {
            CaptureDirectory = Path.Combine(
                Path.GetTempPath(),
                "runesvaner-jsonl-limits",
                Guid.NewGuid().ToString("N"));

            _store = new JsonlRunesvanerStore(CaptureDirectory);
        }

        public string CaptureDirectory { get; }

        public string SessionFile => Path.Combine(
            CaptureDirectory,
            "sessions",
            $"{DateOnly.FromDateTime(DateTime.UtcNow):yyyyMMdd}.jsonl");

        public void Write(string requestId)
            => _store.WriteAsync(Record(requestId)).AsTask().GetAwaiter().GetResult();

        public void Write(RunesvanerRequestRecord record)
            => _store.WriteAsync(record).AsTask().GetAwaiter().GetResult();

        public void Append(string line) => File.AppendAllText(SessionFile, line + Environment.NewLine);

        public void AppendNoNewLine(string line) => File.AppendAllText(SessionFile, line);

        public void Dispose()
        {
            if (System.IO.Directory.Exists(CaptureDirectory))
            {
                System.IO.Directory.Delete(CaptureDirectory, recursive: true);
            }
        }
    }
}
