using System.Text.Json.Nodes;
using TelegramUpdateReplay;

namespace TelegramUpdateReplay.Tests;

public class GoldenDiffTests
{
    private static CorpusEntry Send(long chat, string text) =>
        TestData.Call("sendMessage", new JsonObject { ["chat_id"] = chat, ["text"] = text });

    [Fact]
    public void Compare_IdenticalCalls_Match_IgnoringPlumbingMethods()
    {
        var expected = new[] { Send(1, "a"), Send(1, "b") };
        var actual = new[] { TestData.Call("getMe", []), Send(1, "a"), Send(1, "b") };

        var result = GoldenDiff.Compare(expected, actual);

        Assert.True(result.IsMatch);
        Assert.StartsWith("OK", GoldenDiff.Format(result), StringComparison.Ordinal);
    }

    [Fact]
    public void Compare_ChangedField_ReportsPath()
    {
        var result = GoldenDiff.Compare([Send(1, "hello")], [Send(1, "hullo")]);

        var line = Assert.Single(result.Differences);
        Assert.Equal("changed", line.Kind);
        Assert.Contains("$.text: expected \"hello\", got \"hullo\"", line.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Compare_MissingAndUnexpected_AreReported()
    {
        var missing = GoldenDiff.Compare([Send(1, "a"), Send(1, "b")], [Send(1, "a")]);
        var unexpected = GoldenDiff.Compare([Send(1, "a")], [Send(1, "a"), Send(1, "b")]);

        Assert.Equal("missing", Assert.Single(missing.Differences).Kind);
        Assert.Equal("unexpected", Assert.Single(unexpected.Differences).Kind);
        Assert.Contains("FAIL", GoldenDiff.Format(missing), StringComparison.Ordinal);
    }

    [Fact]
    public void Compare_IgnoredFields_AreRemovedAtAnyDepth()
    {
        var expected = TestData.Call("sendMessage", JsonNode.Parse("""{"chat_id":1,"text":"a","reply_markup":{"inline_keyboard":[[{"text":"x","callback_data":"t1"}]]}}""")!.AsObject());
        var actual = TestData.Call("sendMessage", JsonNode.Parse("""{"chat_id":1,"text":"a","reply_markup":{"inline_keyboard":[[{"text":"x","callback_data":"t2"}]]}}""")!.AsObject());
        var options = new DiffOptions();
        options.IgnoredFields.Add("callback_data");

        Assert.False(GoldenDiff.Compare([expected], [actual]).IsMatch);
        Assert.True(GoldenDiff.Compare([expected], [actual], options).IsMatch);
    }

    [Fact]
    public void Compare_Unordered_MatchesPermutationButNotMultisetDifference()
    {
        var options = new DiffOptions { OrderSensitive = false };

        Assert.True(GoldenDiff.Compare([Send(1, "a"), Send(2, "b")], [Send(2, "b"), Send(1, "a")], options).IsMatch);
        Assert.False(GoldenDiff.Compare([Send(1, "a"), Send(1, "a")], [Send(1, "a")], options).IsMatch);
        Assert.False(GoldenDiff.Compare([Send(1, "a"), Send(2, "b")], [Send(2, "b"), Send(1, "a")]).IsMatch);
    }

    [Fact]
    public void Compare_RecordedCalls_SkipsRateLimitedAttempts()
    {
        var sim = new BotApiSimulator();
        sim.FailNextWithRateLimit(1);
        sim.Handle("sendMessage", new JsonObject { ["chat_id"] = 1, ["text"] = "a" });
        sim.Handle("sendMessage", new JsonObject { ["chat_id"] = 1, ["text"] = "a" });

        Assert.True(GoldenDiff.Compare([Send(1, "a")], sim.Calls).IsMatch);
        Assert.False(GoldenDiff.Compare([Send(1, "a")], sim.Calls, new DiffOptions { IncludeRateLimited = true }).IsMatch);
    }
}
