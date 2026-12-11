using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using TelegramUpdateReplay;

namespace TelegramUpdateReplay.Tests;

public class BotRequestParserTests
{
    private static DefaultHttpContext Context(string body, string contentType)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/";
        context.Request.ContentType = contentType;
        var bytes = Encoding.UTF8.GetBytes(body);
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentLength = bytes.Length;
        return context;
    }

    [Theory]
    [InlineData("text", "123")]
    [InlineData("text", "true")]
    [InlineData("text", "[1,2]")]
    [InlineData("caption", "{\"a\":1}")]
    [InlineData("callback_query_id", "777")]
    public void ConvertScalar_StringFields_StayStrings(string key, string value)
    {
        var result = BotRequestParser.ConvertScalar(key, value);

        var node = Assert.IsAssignableFrom<JsonValue>(result);
        Assert.Equal(value, node.GetValue<string>());
    }

    [Theory]
    [InlineData("chat_id", "42", "42")]
    [InlineData("chat_id", "-1001", "-1001")]
    [InlineData("chat_id", "@chan", "\"@chan\"")]
    [InlineData("chat_id", "007", "\"007\"")]
    [InlineData("disable_notification", "true", "true")]
    [InlineData("reply_markup", "{\"inline_keyboard\":[]}", "{\"inline_keyboard\":[]}")]
    public void ConvertScalar_OtherFields_AreTyped(string key, string value, string expectedJson)
    {
        var result = BotRequestParser.ConvertScalar(key, value);

        Assert.Equal(expectedJson, result?.ToJsonString());
    }

    [Fact]
    public async Task ParseAsync_FormAndJson_ProduceDeepEqualBodies()
    {
        var form = Context("chat_id=42&text=123", "application/x-www-form-urlencoded");
        var json = Context("""{"chat_id":"42","text":"123"}""", "application/json");

        var formArgs = await BotRequestParser.ParseAsync(form.Request);
        var jsonArgs = await BotRequestParser.ParseAsync(json.Request);

        Assert.True(JsonNode.DeepEquals(formArgs, jsonArgs));
        Assert.Equal("123", formArgs["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task ParseAsync_RepeatedQueryKey_UsesLastValue()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/";
        context.Request.QueryString = new QueryString("?chat_id=1&chat_id=2");

        var args = await BotRequestParser.ParseAsync(context.Request);

        Assert.Equal(2L, args["chat_id"]!.GetValue<long>());
    }
}
