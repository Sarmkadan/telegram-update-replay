using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using TelegramUpdateReplay;

namespace TelegramUpdateReplay.Tests;

public class FakeBotApiTests
{
    [Fact]
    public async Task Json_Form_And_Query_Requests_AreNormalisedToTheSameArguments()
    {
        await using var api = await FakeBotApi.StartAsync();
        using var client = new HttpClient();

        using var json = new StringContent("""{"chat_id":42,"text":"a","reply_markup":{"inline_keyboard":[]}}""", Encoding.UTF8, "application/json");
        (await client.PostAsync(api.MethodUri("sendMessage"), json)).EnsureSuccessStatusCode();
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["chat_id"] = "42", ["text"] = "a", ["reply_markup"] = """{"inline_keyboard":[]}""" });
        (await client.PostAsync(api.MethodUri("sendMessage"), form)).EnsureSuccessStatusCode();
        (await client.GetAsync(new Uri(api.MethodUri("sendMessage") + "?chat_id=42&text=a&reply_markup=%7B%22inline_keyboard%22%3A%5B%5D%7D"))).EnsureSuccessStatusCode();

        var calls = api.Calls;
        Assert.Equal(3, calls.Count);
        Assert.True(JsonNode.DeepEquals(calls[0].Body, calls[1].Body));
        Assert.True(JsonNode.DeepEquals(calls[0].Body, calls[2].Body));
        Assert.Equal(3, calls[2].Response["result"]!["message_id"]!.GetValue<long>());
    }

    [Fact]
    public async Task WrongToken_Returns401_AndIsNotRecorded()
    {
        await using var api = await FakeBotApi.StartAsync();
        using var client = new HttpClient();

        var response = await client.GetAsync(new Uri(api.BaseAddress, "./bot999:WRONG/getMe"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(api.Calls);
    }

    [Fact]
    public async Task RateLimitedCall_SetsRetryAfterHeader()
    {
        await using var api = await FakeBotApi.StartAsync();
        api.Simulator.FailNextWithRateLimit(3);
        using var client = new HttpClient();

        var limited = await client.GetAsync(api.MethodUri("getMe"));
        var ok = await client.GetAsync(api.MethodUri("getMe"));

        Assert.Equal((HttpStatusCode)429, limited.StatusCode);
        Assert.Equal("3", limited.Headers.GetValues("Retry-After").Single());
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
    }

    [Fact]
    public async Task MultipartUpload_IsRecordedWithoutBytes()
    {
        await using var api = await FakeBotApi.StartAsync();
        using var client = new HttpClient();
        using var content = new MultipartFormDataContent
        {
            { new StringContent("42"), "chat_id" },
            { new ByteArrayContent([1, 2, 3, 4]), "document", "report.pdf" },
        };

        var response = await client.PostAsync(api.MethodUri("sendDocument"), content);

        response.EnsureSuccessStatusCode();
        var body = Assert.Single(api.Calls).Body;
        Assert.Equal("report.pdf", body["document"]!["upload"]!.GetValue<string>());
        Assert.Equal(4, body["document"]!["size"]!.GetValue<long>());
    }

    [Fact]
    public async Task MalformedJson_Returns400()
    {
        await using var api = await FakeBotApi.StartAsync();
        using var client = new HttpClient();
        using var content = new StringContent("{oops", Encoding.UTF8, "application/json");

        var response = await client.PostAsync(api.MethodUri("sendMessage"), content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
