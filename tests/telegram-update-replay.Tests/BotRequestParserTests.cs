using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using TelegramUpdateReplay;

namespace TelegramUpdateReplay.Tests;

public class BotRequestParserTests
{
    private const string ReplyMarkup = """{"inline_keyboard":[[{"text":"A","callback_data":"a"}]]}""";

    private const string SendMessageJson =
        """{"chat_id":42,"text":"hi","disable_notification":true,"reply_markup":{"inline_keyboard":[[{"text":"A","callback_data":"a"}]]}}""";

    private static readonly (string Key, string Value)[] SendMessageFields =
    [
        ("chat_id", "42"),
        ("text", "hi"),
        ("disable_notification", "true"),
        ("reply_markup", ReplyMarkup),
    ];

    private static DefaultHttpContext Context(string body, string contentType) =>
        Context(Encoding.UTF8.GetBytes(body), contentType);

    private static DefaultHttpContext Context(byte[] bytes, string contentType)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/";
        context.Request.ContentType = contentType;
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentLength = bytes.Length;
        return context;
    }

    private static DefaultHttpContext FromContent(HttpContent content)
    {
        byte[] bytes;
        using (content)
        {
            bytes = content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
        }

        return Context(bytes, content.Headers.ContentType!.ToString());
    }

    private static DefaultHttpContext QueryContext(params (string Key, string Value)[] fields)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/";
        context.Request.QueryString = QueryString.Create(fields.Select(f => KeyValuePair.Create<string, string?>(f.Key, f.Value)));
        return context;
    }

    private static FormUrlEncodedContent UrlEncoded(params (string Key, string Value)[] fields) =>
        new FormUrlEncodedContent(fields.Select(f => KeyValuePair.Create<string?, string?>(f.Key, f.Value)));

    private static MultipartFormDataContent Multipart(params (string Key, string Value)[] fields)
    {
        var content = new MultipartFormDataContent();
        foreach (var (key, value) in fields)
        {
            content.Add(new StringContent(value, Encoding.UTF8), key);
        }

        return content;
    }

    /// <summary>The same logical fields in the JSON, urlencoded, multipart and query-string encodings.</summary>
    private static IEnumerable<(string Name, DefaultHttpContext Context)> FourEncodings(string json, params (string Key, string Value)[] fields)
    {
        yield return ("json", Context(json, "application/json"));
        yield return ("urlencoded", FromContent(UrlEncoded(fields)));
        yield return ("multipart", FromContent(Multipart(fields)));
        yield return ("query", QueryContext(fields));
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

    [Fact]
    public async Task SendMessage_IsNormalisedIdentically_AcrossAllFourEncodings()
    {
        var expected = await BotRequestParser.ParseAsync(Context(SendMessageJson, "application/json").Request);

        Assert.Equal(42L, expected["chat_id"]!.GetValue<long>());
        Assert.True(expected["disable_notification"]!.GetValue<bool>());

        foreach (var (name, context) in FourEncodings(SendMessageJson, SendMessageFields))
        {
            var actual = await BotRequestParser.ParseAsync(context.Request);

            Assert.True(JsonNode.DeepEquals(expected, actual), $"{name}: {actual.ToJsonString()}");
        }
    }

    [Fact]
    public async Task UnicodeText_SurvivesAllFourEncodings()
    {
        const string text = "Привет 👋";
        var fields = new[] { ("text", text) };

        foreach (var (name, context) in FourEncodings("""{"text":"Привет 👋"}""", fields))
        {
            var args = await BotRequestParser.ParseAsync(context.Request);

            Assert.Equal(text, args["text"]!.GetValue<string>());
            Assert.True(args.Count == 1, name);
        }
    }

    [Fact]
    public async Task CanonicalNegativeChatId_BecomesLong()
    {
        var args = await BotRequestParser.ParseAsync(QueryContext(("chat_id", "-1001234567890")).Request);

        Assert.Equal(-1001234567890L, args["chat_id"]!.GetValue<long>());
    }

    [Theory]
    [InlineData("007")]
    [InlineData("+5")]
    [InlineData("1.0")]
    [InlineData("12345678901234567890")]
    public async Task NonCanonicalNumbers_StayStrings(string value)
    {
        var args = await BotRequestParser.ParseAsync(QueryContext(("chat_id", value)).Request);

        Assert.Equal(value, args["chat_id"]!.GetValue<string>());
    }

    [Fact]
    public async Task EmptyValue_StaysEmptyString_AndMissingKey_StaysAbsent()
    {
        var args = await BotRequestParser.ParseAsync(QueryContext(("text", "")).Request);

        Assert.Equal("", args["text"]!.GetValue<string>());
        Assert.False(args.ContainsKey("caption"));
    }

    [Fact]
    public async Task EmptyFormValue_StaysEmptyString()
    {
        var args = await BotRequestParser.ParseAsync(FromContent(UrlEncoded(("text", ""))).Request);

        Assert.Equal("", args["text"]!.GetValue<string>());
        Assert.False(args.ContainsKey("caption"));
    }

    [Fact]
    public async Task RepeatedKey_InFormBody_UsesLastValue()
    {
        var args = await BotRequestParser.ParseAsync(Context("chat_id=1&chat_id=2", "application/x-www-form-urlencoded").Request);

        Assert.Equal(2L, args["chat_id"]!.GetValue<long>());
    }

    [Fact]
    public async Task MultipartFile_ProducesUploadNameAndExactSize()
    {
        var content = new MultipartFormDataContent();
        content.Add(new ByteArrayContent(new byte[] { 1, 2, 3, 4, 5 }), "photo", "a.png");
        var context = FromContent(content);

        var args = await BotRequestParser.ParseAsync(context.Request);

        var photo = args["photo"]!.AsObject();
        Assert.Equal("a.png", photo["upload"]!.GetValue<string>());
        Assert.Equal(5L, photo["size"]!.GetValue<long>());
    }

    [Fact]
    public async Task EmptyMultipartFile_HasSizeZero()
    {
        var content = new MultipartFormDataContent();
        content.Add(new ByteArrayContent(Array.Empty<byte>()), "photo", "empty.png");
        var context = FromContent(content);

        var args = await BotRequestParser.ParseAsync(context.Request);

        var photo = args["photo"]!.AsObject();
        Assert.Equal("empty.png", photo["upload"]!.GetValue<string>());
        Assert.Equal(0L, photo["size"]!.GetValue<long>());
    }

    [Fact]
    public async Task InvalidJsonBody_ThrowsJsonException()
    {
        var context = Context("{not json", "application/json");

        await Assert.ThrowsAnyAsync<JsonException>(() => BotRequestParser.ParseAsync(context.Request));
    }

    [Theory]
    [InlineData("[1,2]")]
    [InlineData("[{\"chat_id\":42}]")]
    [InlineData("42")]
    [InlineData("\"text\"")]
    [InlineData("true")]
    [InlineData("null")]
    public async Task NonObjectJsonBody_IsIgnored(string body)
    {
        var args = await BotRequestParser.ParseAsync(Context(body, "application/json").Request);

        Assert.Empty(args);
    }

    [Fact]
    public async Task ZeroContentLengthJsonBody_ReturnsEmptyObject()
    {
        var context = Context("", "application/json");

        var args = await BotRequestParser.ParseAsync(context.Request);

        Assert.Equal(0L, context.Request.ContentLength);
        Assert.Empty(args);
    }

    [Fact]
    public async Task JsonContentTypeWithCharset_IsParsed()
    {
        var args = await BotRequestParser.ParseAsync(Context("""{"chat_id":42}""", "application/json; charset=utf-8").Request);

        Assert.Equal(42L, args["chat_id"]!.GetValue<long>());
    }

    [Fact]
    public async Task TextPlainBody_IsNotParsed()
    {
        var args = await BotRequestParser.ParseAsync(Context("""{"chat_id":42}""", "text/plain").Request);

        Assert.Empty(args);
    }

    [Theory]
    [InlineData("application/json")]
    [InlineData("application/json; charset=utf-8")]
    public async Task QueryValues_AreMergedWithBody_AndBodyWinsOnConflict(string contentType)
    {
        var context = Context("""{"chat_id":2}""", contentType);
        context.Request.QueryString = QueryString.Create(new[]
        {
            KeyValuePair.Create<string, string?>("chat_id", "1"),
            KeyValuePair.Create<string, string?>("text", "from-query"),
        });

        var args = await BotRequestParser.ParseAsync(context.Request);

        Assert.Equal(2L, args["chat_id"]!.GetValue<long>());
        Assert.Equal("from-query", args["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task QueryValues_AreMergedWithUrlencodedBody_AndBodyWinsOnConflict()
    {
        var context = FromContent(UrlEncoded(("chat_id", "2")));
        context.Request.QueryString = QueryString.Create(new[]
        {
            KeyValuePair.Create<string, string?>("chat_id", "1"),
            KeyValuePair.Create<string, string?>("text", "from-query"),
        });

        var args = await BotRequestParser.ParseAsync(context.Request);

        Assert.Equal(2L, args["chat_id"]!.GetValue<long>());
        Assert.Equal("from-query", args["text"]!.GetValue<string>());
    }
}
