using System.Text.Json.Nodes;
using TelegramUpdateReplay;

namespace TelegramUpdateReplay.Tests;

internal static class TestData
{
    public static JsonObject TextUpdate(long updateId, long userId, string text, long messageId = 10) => new()
    {
        ["update_id"] = updateId,
        ["message"] = new JsonObject
        {
            ["message_id"] = messageId,
            ["from"] = new JsonObject { ["id"] = userId, ["is_bot"] = false, ["first_name"] = "Anna", ["last_name"] = "Schmidt", ["username"] = "anna_s" },
            ["chat"] = new JsonObject { ["id"] = userId, ["type"] = "private", ["first_name"] = "Anna" },
            ["date"] = 1_700_000_000,
            ["text"] = text,
        },
    };

    public static CorpusEntry Update(long updateId, string text, int secondsOffset = 0, long userId = 42) =>
        CorpusEntry.ForUpdate(TextUpdate(updateId, userId, text), DateTimeOffset.UnixEpoch.AddSeconds(1_700_000_000 + secondsOffset));

    public static CorpusEntry Call(string method, JsonObject body) => CorpusEntry.ForCall(method, body, DateTimeOffset.UnixEpoch);
}

/// <summary>An in-process echo bot: answers each webhook update by calling sendMessage on the fake API.</summary>
internal sealed class EchoBotHandler(FakeBotApi api, bool replyInline = false) : HttpMessageHandler
{
    private readonly HttpClient _client = new();

    public int Received;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Received);
        var update = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject();
        var message = update["message"]!;
        var reply = new JsonObject { ["chat_id"] = message["chat"]!["id"]!.DeepClone(), ["text"] = "echo: " + message["text"] };
        if (replyInline)
        {
            reply["method"] = "sendMessage";
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(reply.ToJsonString(), System.Text.Encoding.UTF8, "application/json") };
        }

        using var content = new StringContent(reply.ToJsonString(), System.Text.Encoding.UTF8, "application/json");
        using var response = await _client.PostAsync(api.MethodUri("sendMessage"), content, cancellationToken);
        return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _client.Dispose();
        }

        base.Dispose(disposing);
    }
}
