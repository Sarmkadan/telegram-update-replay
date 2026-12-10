using System.Text.Json.Nodes;
using TelegramUpdateReplay;

namespace TelegramUpdateReplay.Tests;

public class CorpusFileTests
{
    [Fact]
    public void RoundTrip_PreservesKindMethodBodyAndResponse()
    {
        var entries = new[]
        {
            TestData.Update(1, "hi"),
            CorpusEntry.ForCall("sendMessage", new JsonObject { ["chat_id"] = 42, ["text"] = "yo" }, DateTimeOffset.Parse("2026-01-02T03:04:05Z", System.Globalization.CultureInfo.InvariantCulture), new JsonObject { ["ok"] = true }),
        };
        var writer = new StringWriter();
        CorpusFile.Write(writer, entries);

        var read = CorpusFile.Read(new StringReader(writer.ToString()));

        Assert.Equal(2, read.Count);
        Assert.Equal(EntryKind.Update, read[0].Kind);
        Assert.Equal(1, read[0].UpdateId);
        Assert.Equal("sendMessage", read[1].Method);
        Assert.Equal(entries[1].Timestamp, read[1].Timestamp);
        Assert.True(JsonNode.DeepEquals(entries[1].Body, read[1].Body));
        Assert.True(read[1].Response!["ok"]!.GetValue<bool>());
    }

    [Fact]
    public void Read_SkipsBlankAndCommentLines_AndAcceptsBareUpdates()
    {
        var text = "# recorded corpus\n\n{\"update_id\":7,\"message\":{\"text\":\"x\"}}\n";

        var read = CorpusFile.Read(new StringReader(text));

        var entry = Assert.Single(read);
        Assert.Equal(EntryKind.Update, entry.Kind);
        Assert.Equal(7, entry.UpdateId);
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("[1,2]")]
    [InlineData("{\"kind\":\"call\",\"body\":{}}")]
    [InlineData("{\"kind\":\"weird\",\"body\":{}}")]
    [InlineData("{\"kind\":\"update\"}")]
    public void Read_MalformedLine_ThrowsWithLineNumber(string line)
    {
        var ex = Assert.Throws<FormatException>(() => CorpusFile.Read(new StringReader("\n" + line)));
        Assert.StartsWith("Line 2", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CorpusWriter_ConcurrentAppends_ProduceWholeLines()
    {
        var sw = new StringWriter();
        using var writer = new CorpusWriter(sw);

        await Task.WhenAll(Enumerable.Range(0, 200).Select(i => Task.Run(() => writer.Append(TestData.Update(i, "m" + i)))));

        Assert.Equal(200, writer.Count);
        var read = CorpusFile.Read(new StringReader(sw.ToString()));
        Assert.Equal(200, read.Select(e => e.UpdateId).Distinct().Count());
    }
}
