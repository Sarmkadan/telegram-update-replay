using System.Text.Json.Nodes;
using TelegramUpdateReplay;

namespace TelegramUpdateReplay.Tests;

public class SecretRedactorTests
{
    private const string SetWebhookBody = """{"url":"https://ex.org/hook/123456:AAHk3jf8sdfJKHsdf87sdfhjk234sdfsdf9","secret_token":"s3cr3t"}""";

    [Fact]
    public void Redact_SetWebhook_HidesSecretTokenAndTokenInUrl()
    {
        var entry = CorpusEntry.ForCall("setWebhook", JsonNode.Parse(SetWebhookBody)!.AsObject(), DateTimeOffset.UnixEpoch);
        var before = entry.Body.ToJsonString();

        var redacted = SecretRedactor.Redact(entry);

        Assert.Equal("https://ex.org/hook/<redacted-token>", redacted.Body["url"]!.GetValue<string>());
        Assert.Equal("<redacted>", redacted.Body["secret_token"]!.GetValue<string>());
        Assert.Equal(before, entry.Body.ToJsonString());
        Assert.NotSame(entry, redacted);
    }

    [Fact]
    public void Redact_ResponseAndNestedArrays_AreCovered()
    {
        var response = JsonNode.Parse("""{"ok":true,"result":{"url":"https://ex.org/hook/123456:AAHk3jf8sdfJKHsdf87sdfhjk234sdfsdf9","pending":[{"secret_token":"s3cr3t","note":"see 123456:AAHk3jf8sdfJKHsdf87sdfhjk234sdfsdf9"}]}}""");
        var entry = CorpusEntry.ForCall("getWebhookInfo", new JsonObject(), DateTimeOffset.UnixEpoch, response);

        var redacted = SecretRedactor.Redact(entry);

        Assert.Equal("https://ex.org/hook/<redacted-token>", redacted.Response!["result"]!["url"]!.GetValue<string>());
        var pending = redacted.Response!["result"]!["pending"]!.AsArray()[0]!;
        Assert.Equal("<redacted>", pending["secret_token"]!.GetValue<string>());
        Assert.Equal("see <redacted-token>", pending["note"]!.GetValue<string>());
        Assert.Contains("AAHk3jf8", response!.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Redact_NothingToHide_ReturnsSameInstance()
    {
        var entry = CorpusEntry.ForCall("sendMessage", JsonNode.Parse("""{"chat_id":42,"text":"hi"}""")!.AsObject(), DateTimeOffset.UnixEpoch, JsonNode.Parse("""{"ok":true}"""));

        Assert.Same(entry, SecretRedactor.Redact(entry));
    }

    [Fact]
    public void Redact_ShortNumericColonStrings_AreKept()
    {
        var entry = CorpusEntry.ForCall("sendMessage", JsonNode.Parse("""{"text":"12:30 meeting","note":"123456:TEST-TOKEN"}""")!.AsObject(), DateTimeOffset.UnixEpoch);

        var redacted = SecretRedactor.Redact(entry);

        Assert.Same(entry, redacted);
        Assert.Equal("12:30 meeting", redacted.Body["text"]!.GetValue<string>());
        Assert.Equal("123456:TEST-TOKEN", redacted.Body["note"]!.GetValue<string>());
    }
}
