using System.Text.Json.Nodes;
using TelegramUpdateReplay;

namespace TelegramUpdateReplay.Tests;

public class SanitizerTests
{
    [Fact]
    public void Sanitize_ReplacesIdsAndNames_ConsistentlyAcrossUpdateAndCall()
    {
        var sanitizer = new Sanitizer();
        var update = sanitizer.Sanitize(TestData.TextUpdate(1, 555_000_111, "hello"));
        var call = sanitizer.Sanitize(new JsonObject { ["chat_id"] = 555_000_111, ["text"] = "hi" });

        var fromId = update["message"]!["from"]!["id"]!.GetValue<long>();
        Assert.NotEqual(555_000_111, fromId);
        Assert.Equal(fromId, update["message"]!["chat"]!["id"]!.GetValue<long>());
        Assert.Equal(fromId, call["chat_id"]!.GetValue<long>());
        Assert.StartsWith("Name_", update["message"]!["from"]!["first_name"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.StartsWith("user_", update["message"]!["from"]!["username"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(1, update["update_id"]!.GetValue<long>());
        Assert.Equal(10, update["message"]!["message_id"]!.GetValue<long>());
    }

    [Fact]
    public void Sanitize_DoesNotMutateInput()
    {
        var original = TestData.TextUpdate(1, 42, "hello");
        var before = original.ToJsonString();

        _ = new Sanitizer().Sanitize(original);

        Assert.Equal(before, original.ToJsonString());
    }

    [Fact]
    public void MapId_PreservesChatKind()
    {
        var sanitizer = new Sanitizer();

        Assert.True(sanitizer.MapId(12345) > 0);
        var group = sanitizer.MapId(-4567890);
        Assert.True(group < 0 && group > -1_000_000_000_000);
        Assert.True(sanitizer.MapId(-1001234567890) <= -1_000_000_000_000);
        Assert.Equal(0, sanitizer.MapId(0));
    }

    [Fact]
    public void MapId_DifferentSalts_ProduceDifferentPseudonyms_SameSaltIsStable()
    {
        var a = new Sanitizer(new SanitizerOptions { Salt = "a" });
        var a2 = new Sanitizer(new SanitizerOptions { Salt = "a" });
        var b = new Sanitizer(new SanitizerOptions { Salt = "b" });

        Assert.Equal(a.MapId(777), a2.MapId(777));
        Assert.NotEqual(a.MapId(777), b.MapId(777));
    }

    [Fact]
    public void Sanitize_PreservedIds_AreKept()
    {
        var options = new SanitizerOptions();
        options.PreservedIds.Add(42);

        var result = new Sanitizer(options).Sanitize(TestData.TextUpdate(1, 42, "x"));

        Assert.Equal(42, result["message"]!["from"]!["id"]!.GetValue<long>());
    }

    [Fact]
    public void Sanitize_PhoneAndFileIds_AreReplacedWithSameShape()
    {
        var body = JsonNode.Parse("""
            {"message":{"contact":{"phone_number":"+49 178 5729777","user_id":99},
             "photo":[{"file_id":"AgACAgIAAxk","file_unique_id":"AQADq"}]}}
            """)!.AsObject();

        var result = new Sanitizer().Sanitize(body);

        var phone = result["message"]!["contact"]!["phone_number"]!.GetValue<string>();
        Assert.StartsWith("+", phone, StringComparison.Ordinal);
        Assert.Equal(12, phone.Count(char.IsAsciiDigit));
        Assert.DoesNotContain("5729777", phone, StringComparison.Ordinal);
        Assert.NotEqual(99, result["message"]!["contact"]!["user_id"]!.GetValue<long>());
        Assert.StartsWith("file_", result["message"]!["photo"]![0]!["file_id"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public void ScrubText_ReplacesPhonesAndMentions_ButKeepsOtherText()
    {
        var sanitizer = new Sanitizer();

        var result = sanitizer.ScrubText("Call +49 178 57 29 777 or ping @anna_s about order 42");

        Assert.DoesNotContain("57 29 777", result, StringComparison.Ordinal);
        Assert.DoesNotContain("@anna_s", result, StringComparison.Ordinal);
        Assert.Contains(sanitizer.MapUsername("@anna_s"), result, StringComparison.Ordinal);
        Assert.EndsWith("about order 42", result, StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitize_StringChatIdAndUsernameChatId_AreMapped()
    {
        var sanitizer = new Sanitizer();

        var result = sanitizer.Sanitize(new JsonObject { ["chat_id"] = "-100987654321", ["from_chat_id"] = "@mychannel" });

        Assert.Equal(sanitizer.MapId(-100987654321).ToString(System.Globalization.CultureInfo.InvariantCulture), result["chat_id"]!.GetValue<string>());
        Assert.Equal(sanitizer.MapUsername("@mychannel"), result["from_chat_id"]!.GetValue<string>());
    }

    [Fact]
    public void Sanitize_CallEntry_AlsoSanitizesResponse()
    {
        var entry = CorpusEntry.ForCall("sendMessage", new JsonObject { ["chat_id"] = 42 }, DateTimeOffset.UnixEpoch,
            JsonNode.Parse("""{"ok":true,"result":{"chat":{"id":42,"first_name":"Anna"}}}"""));
        var sanitizer = new Sanitizer();

        var result = sanitizer.Sanitize(entry);

        Assert.Equal(sanitizer.MapId(42), result.Response!["result"]!["chat"]!["id"]!.GetValue<long>());
        Assert.Equal(sanitizer.MapId(42), result.Body["chat_id"]!.GetValue<long>());
    }

    [Fact]
    public void MapUsername_KeepsBotSuffixAndIsCaseInsensitive()
    {
        var sanitizer = new Sanitizer();

        Assert.EndsWith("_bot", sanitizer.MapUsername("ShopBot"), StringComparison.Ordinal);
        Assert.Equal(sanitizer.MapUsername("Anna_S"), sanitizer.MapUsername("anna_s"));
    }
}
