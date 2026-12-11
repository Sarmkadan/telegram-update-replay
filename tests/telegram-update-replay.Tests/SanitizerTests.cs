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

    [Fact]
    public void ScrubText_KeepsUtf16LengthAndEntityOffsets()
    {
        var text = "Hi @anna_s, call +49 178 57 29 777 or Ärger 🙂 @shopbot now";
        var sanitizer = new Sanitizer();

        var result = sanitizer.ScrubText(text);

        Assert.Equal(text.Length, result.Length);
        Assert.Equal(sanitizer.MapUsername("@anna_s"), result.Substring(text.IndexOf("@anna_s", StringComparison.Ordinal), 7));
        Assert.StartsWith("@", result.Substring(text.IndexOf("@shopbot", StringComparison.Ordinal), 8), StringComparison.Ordinal);
        Assert.EndsWith("_bot", result.Substring(text.IndexOf("@shopbot", StringComparison.Ordinal), 8), StringComparison.Ordinal);
        Assert.Contains("Ärger 🙂", result, StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitize_TextMentionEntity_OffsetsStillPointAtTheSameSpan()
    {
        var update = JsonNode.Parse("""
            {"message":{"text":"Ping Anna and @anna_s about +49 178 57 29 777",
             "entities":[
               {"type":"text_mention","offset":5,"length":4,"user":{"id":555000111,"first_name":"Anna"}},
               {"type":"mention","offset":14,"length":7}],
             "from":{"id":555000111,"first_name":"Anna"}}}
            """)!.AsObject();
        var text = update["message"]!["text"]!.GetValue<string>();

        var result = new Sanitizer().Sanitize(update);

        var sanitized = result["message"]!["text"]!.GetValue<string>();
        Assert.Equal(text.Length, sanitized.Length);
        Assert.Equal("Anna", sanitized.Substring(5, 4));
        Assert.StartsWith("@", sanitized.Substring(14, 7), StringComparison.Ordinal);
        Assert.DoesNotContain("anna_s", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("57 29 777", sanitized, StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitize_CallbackData_ReplacesEmbeddedKnownIdOnly()
    {
        var sanitizer = new Sanitizer();
        var update = JsonNode.Parse("""
            {"callback_query":{"from":{"id":555000111,"first_name":"Anna"},"data":"ban:555000111"},
             "message":{"message_id":1,"text":"x"}}
            """)!.AsObject();

        var result = sanitizer.Sanitize(update);

        var data = result["callback_query"]!["data"]!.GetValue<string>();
        Assert.Equal("ban:" + sanitizer.MapId(555_000_111).ToString(System.Globalization.CultureInfo.InvariantCulture)[..9], data);
    }

    [Fact]
    public void Sanitize_CallbackData_IgnoresIdsThatAreNotWholeTokensOrNotKnown()
    {
        var sanitizer = new Sanitizer();
        var update = JsonNode.Parse("""
            {"callback_query":{"from":{"id":555000111},"data":"x555000111y ban:5550001112 vote:777"}}
            """)!.AsObject();

        var result = sanitizer.Sanitize(update);

        Assert.Equal("x555000111y ban:5550001112 vote:777", result["callback_query"]!["data"]!.GetValue<string>());
    }

    [Fact]
    public void Sanitize_CallbackData_KeepsLengthForIdsWithMoreDigitsThanPseudonyms()
    {
        var sanitizer = new Sanitizer();
        var update = JsonNode.Parse("""
            {"callback_query":{"from":{"id":5550001112},"data":"ban:5550001112"}}
            """)!.AsObject();

        var result = sanitizer.Sanitize(update);

        var data = result["callback_query"]!["data"]!.GetValue<string>();
        Assert.Equal("ban:5550001112".Length, data.Length);
        Assert.StartsWith("ban:", data, StringComparison.Ordinal);
        Assert.DoesNotContain("5550001112", data, StringComparison.Ordinal);
        Assert.Equal(sanitizer.MapId(5_550_001_112).ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(10, '0')[..10], data[4..]);
    }

    [Fact]
    public void Sanitize_StartParameter_ReplacesEmbeddedKnownIdAndKeepsLength()
    {
        var sanitizer = new Sanitizer();
        var update = JsonNode.Parse("""
            {"message":{"text":"/start ref_555000111","from":{"id":555000111}}}
            """)!.AsObject();

        var result = sanitizer.Sanitize(update);

        var text = result["message"]!["text"]!.GetValue<string>();
        Assert.Equal("/start ref_" + sanitizer.MapId(555_000_111).ToString(System.Globalization.CultureInfo.InvariantCulture)[..9], text);
        Assert.Equal("/start ref_555000111".Length, text.Length);
    }

    [Fact]
    public void Sanitize_Locations_AreCoarsenedOnlyWhenOptionIsOn()
    {
        var body = JsonNode.Parse("""
            {"message":{"location":{"latitude":50.450123,"longitude":-30.523456},
             "venue":{"title":"Shop","address":"Main St 5","location":{"latitude":50.4501,"longitude":30.5235}}}}
            """)!.AsObject();

        var kept = new Sanitizer().Sanitize(body);
        var coarse = new Sanitizer(new SanitizerOptions { CoarsenLocations = true }).Sanitize(body);

        Assert.Equal(50.450123, kept["message"]!["location"]!["latitude"]!.GetValue<double>());
        Assert.Equal(50.45, coarse["message"]!["location"]!["latitude"]!.GetValue<double>());
        Assert.Equal(-30.52, coarse["message"]!["location"]!["longitude"]!.GetValue<double>());
        Assert.Equal(50.45, coarse["message"]!["venue"]!["location"]!["latitude"]!.GetValue<double>());
        Assert.Equal(30.52, coarse["message"]!["venue"]!["location"]!["longitude"]!.GetValue<double>());
    }

    [Fact]
    public void Sanitize_VenueAddress_IsReplacedWithSameShapeAndLength()
    {
        var body = JsonNode.Parse("""
            {"message":{"venue":{"title":"Shop","address":"Main St 5, Kyiv"}}}
            """)!.AsObject();

        var result = new Sanitizer().Sanitize(body);

        var address = result["message"]!["venue"]!["address"]!.GetValue<string>();
        Assert.Equal("Main St 5, Kyiv".Length, address.Length);
        Assert.Equal(' ', address[4]);
        Assert.True(char.IsAsciiDigit(address[8]));
        Assert.Equal(", ", address.Substring(9, 2));
        Assert.NotEqual("Main St 5, Kyiv", address);
    }

    [Fact]
    public void MapId_TwoHundredThousandSequentialUsers_NoCollisions()
    {
        var sanitizer = new Sanitizer();

        var pseudonyms = Enumerable.Range(0, 200_000).Select(i => sanitizer.MapId(5_000_000_000L + i)).ToHashSet();

        Assert.Equal(200_000, pseudonyms.Count);
    }

    [Fact]
    public void MapId_HundredThousandSupergroups_NoCollisions()
    {
        var sanitizer = new Sanitizer();

        var pseudonyms = Enumerable.Range(0, 100_000).Select(i => sanitizer.MapId(-1_001_000_000_000L - i)).ToHashSet();

        Assert.Equal(100_000, pseudonyms.Count);
    }

    [Theory]
    [InlineData(12345, 10_000_000_000L, 9_007_199_254_740_991L)]
    [InlineData(-4567890, -900_000_000_000L, -200_000_000_000L)]
    [InlineData(-1001234567890, -9_007_199_254_740_991L, -1_010_000_000_000L)]
    public void MapId_Ranges(long id, long minInclusive, long maxInclusive)
    {
        var mapped = new Sanitizer().MapId(id);

        Assert.InRange(mapped, minInclusive, maxInclusive);
    }

    [Fact]
    public void MapId_BasicGroupPseudonym_NeverLooksLikeSupergroup()
    {
        var sanitizer = new Sanitizer();

        for (long id = -1; id >= -10_000; id--)
        {
            var text = sanitizer.MapId(id).ToString(System.Globalization.CultureInfo.InvariantCulture);
            Assert.False(text.StartsWith("-100", StringComparison.Ordinal), $"basic group {id} mapped to {text}");
        }
    }

    [Fact]
    public void MapId_NeverReturnsAPreservedId()
    {
        const long userId = 12345;
        var unpreserved = new Sanitizer(new SanitizerOptions { Salt = "s" });
        var pseudonym = unpreserved.MapId(userId);

        var options = new SanitizerOptions { Salt = "s" };
        options.PreservedIds.Add(pseudonym);
        var preserving = new Sanitizer(options);

        Assert.NotEqual(pseudonym, preserving.MapId(userId));
        Assert.Equal(pseudonym, preserving.MapId(pseudonym));
    }

    [Fact]
    public void MapId_IsDeterministicAcrossInstances()
    {
        var first = new Sanitizer(new SanitizerOptions { Salt = "s" });
        var second = new Sanitizer(new SanitizerOptions { Salt = "s" });

        foreach (var id in new long[] { 1, 777, 5_000_000_000, -4567890, -1001234567890 })
        {
            Assert.Equal(first.MapId(id), second.MapId(id));
        }
    }

    [Fact]
    public void Sanitize_UserAndUsersShared_IdsAreMapped()
    {
        var body = JsonNode.Parse("""
            {"message":{"user_shared":{"request_id":1,"user_id":555000111},
             "users_shared":{"request_id":2,"users":[{"user_id":555000222,"first_name":"Ben"}]}}}
            """)!.AsObject();
        var sanitizer = new Sanitizer();

        var result = sanitizer.Sanitize(body);

        Assert.Equal(sanitizer.MapId(555_000_111), result["message"]!["user_shared"]!["user_id"]!.GetValue<long>());
        var shared = result["message"]!["users_shared"]!["users"]![0]!;
        Assert.Equal(sanitizer.MapId(555_000_222), shared["user_id"]!.GetValue<long>());
        Assert.StartsWith("Name_", shared["first_name"]!.GetValue<string>(), StringComparison.Ordinal);
    }
}
