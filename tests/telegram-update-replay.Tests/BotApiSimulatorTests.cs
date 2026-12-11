using System.Text.Json.Nodes;
using TelegramUpdateReplay;

namespace TelegramUpdateReplay.Tests;

public class BotApiSimulatorTests
{
    private static JsonObject Args(string json) => JsonNode.Parse(json)!.AsObject();

    [Fact]
    public void SendMessage_ReturnsMessage_WithIdsContinuingAfterObservedUpdate()
    {
        var sim = new BotApiSimulator();
        sim.ObserveUpdate(TestData.TextUpdate(1, 42, "hi", messageId: 100));

        var call = sim.Handle("sendMessage", Args("""{"chat_id":42,"text":"hello"}"""));

        Assert.True(call.Succeeded);
        Assert.Equal(101, call.Response["result"]!["message_id"]!.GetValue<long>());
        Assert.Equal("private", call.Response["result"]!["chat"]!["type"]!.GetValue<string>());
        Assert.True(call.Response["result"]!["from"]!["is_bot"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData("""{"text":"x"}""", "chat_id is empty")]
    [InlineData("""{"chat_id":1,"text":""}""", "message text is empty")]
    public void SendMessage_InvalidArguments_Returns400(string json, string expected)
    {
        var call = new BotApiSimulator().Handle("sendMessage", Args(json));

        Assert.Equal(400, call.StatusCode);
        Assert.False(call.Response["ok"]!.GetValue<bool>());
        Assert.Contains(expected, call.Response["description"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public void SendMessage_TooLongText_Returns400()
    {
        var call = new BotApiSimulator().Handle("sendMessage", new JsonObject { ["chat_id"] = 1, ["text"] = new string('a', 4097) });

        Assert.Equal("Bad Request: message is too long", call.Response["description"]!.GetValue<string>());
    }

    [Fact]
    public void EditMessageText_SameContent_ReturnsNotModified_ChangedContentSucceeds()
    {
        var sim = new BotApiSimulator();
        var sent = sim.Handle("sendMessage", Args("""{"chat_id":5,"text":"one"}"""));
        var id = sent.Response["result"]!["message_id"]!.GetValue<long>();

        var same = sim.Handle("editMessageText", new JsonObject { ["chat_id"] = 5, ["message_id"] = id, ["text"] = "one" });
        var changed = sim.Handle("editMessageText", new JsonObject { ["chat_id"] = 5, ["message_id"] = id, ["text"] = "two" });

        Assert.Equal(400, same.StatusCode);
        Assert.Contains("message is not modified", same.Response["description"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.True(changed.Succeeded);
        Assert.Equal("two", changed.Response["result"]!["text"]!.GetValue<string>());
        Assert.NotNull(changed.Response["result"]!["edit_date"]);
    }

    [Fact]
    public void EditMessageText_UnknownMessage_Returns400()
    {
        var call = new BotApiSimulator().Handle("editMessageText", Args("""{"chat_id":5,"message_id":99,"text":"x"}"""));

        Assert.Equal("Bad Request: message to edit not found", call.Response["description"]!.GetValue<string>());
    }

    [Fact]
    public void DeleteMessage_Twice_SecondFails()
    {
        var sim = new BotApiSimulator();
        sim.Handle("sendMessage", Args("""{"chat_id":5,"text":"x"}"""));

        Assert.True(sim.Handle("deleteMessage", Args("""{"chat_id":5,"message_id":1}""")).Succeeded);
        Assert.Equal(400, sim.Handle("deleteMessage", Args("""{"chat_id":5,"message_id":1}""")).StatusCode);
    }

    [Fact]
    public void AnswerCallbackQuery_SameIdTwice_SecondIsRejected()
    {
        var sim = new BotApiSimulator();

        Assert.True(sim.Handle("answerCallbackQuery", Args("""{"callback_query_id":"q1","text":"ok"}""")).Succeeded);
        Assert.Equal(400, sim.Handle("answerCallbackQuery", Args("""{"callback_query_id":"q1"}""")).StatusCode);
    }

    [Fact]
    public void GetFile_ReturnsDeterministicPath()
    {
        var sim = new BotApiSimulator();

        var a = sim.Handle("getFile", Args("""{"file_id":"abc"}"""));
        var b = sim.Handle("getFile", Args("""{"file_id":"abc"}"""));

        Assert.True(a.Succeeded);
        Assert.Equal(a.Response["result"]!["file_path"]!.GetValue<string>(), b.Response["result"]!["file_path"]!.GetValue<string>());
    }

    [Fact]
    public void GetFile_UniqueIdAndPath_AreStableAcrossProcesses()
    {
        // FNV-1a 32-bit of "abc" is 0x1a47e90b; this must not depend on per-process string hashing.
        var call = new BotApiSimulator().Handle("getFile", Args("""{"file_id":"abc"}"""));

        Assert.Equal("u1a47e90b", call.Response["result"]!["file_unique_id"]!.GetValue<string>());
        Assert.Equal("files/u1a47e90b", call.Response["result"]!["file_path"]!.GetValue<string>());
    }

    [Fact]
    public void GetFile_SingleCharVector()
    {
        var call = new BotApiSimulator().Handle("getFile", Args("""{"file_id":"a"}"""));

        Assert.Equal("ue40c292c", call.Response["result"]!["file_unique_id"]!.GetValue<string>());
    }

    [Fact]
    public void SendPhoto_FileUniqueId_MatchesGetFile()
    {
        var sim = new BotApiSimulator();
        var sent = sim.Handle("sendPhoto", Args("""{"chat_id":42,"photo":"abc"}"""));

        Assert.Equal("u1a47e90b", sent.Response["result"]!["photo"]![0]!["file_unique_id"]!.GetValue<string>());
    }

    [Fact]
    public void SendDocument_NonAsciiFileId_IsHashedAsUtf8()
    {
        var first = new BotApiSimulator().Handle("sendDocument", Args("""{"chat_id":42,"document":"файл"}"""));
        var second = new BotApiSimulator().Handle("sendDocument", Args("""{"chat_id":42,"document":"файл"}"""));

        var id = first.Response["result"]!["document"]!["file_unique_id"]!.GetValue<string>();
        Assert.Matches("^u[0-9a-f]{8}$", id);
        Assert.Equal(id, second.Response["result"]!["document"]!["file_unique_id"]!.GetValue<string>());
    }

    [Fact]
    public void SendPhoto_RegistersMediaMessage_CaptionEditable()
    {
        var sim = new BotApiSimulator();
        var sent = sim.Handle("sendPhoto", Args("""{"chat_id":-1001,"photo":"AgAC","caption":"pic"}"""));
        var id = sent.Response["result"]!["message_id"]!.GetValue<long>();

        var editText = sim.Handle("editMessageText", new JsonObject { ["chat_id"] = -1001, ["message_id"] = id, ["text"] = "t" });
        var editCaption = sim.Handle("editMessageCaption", new JsonObject { ["chat_id"] = -1001, ["message_id"] = id, ["caption"] = "new" });

        Assert.Equal("AgAC", sent.Response["result"]!["photo"]![0]!["file_id"]!.GetValue<string>());
        Assert.Equal("supergroup", sent.Response["result"]!["chat"]!["type"]!.GetValue<string>());
        Assert.Contains("no text in the message", editText.Response["description"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.True(editCaption.Succeeded);
    }

    [Fact]
    public void EditMessageText_IncomingUserMessage_CannotBeEdited()
    {
        var sim = new BotApiSimulator();
        sim.ObserveUpdate(TestData.TextUpdate(1, 42, "hi", messageId: 100));

        var call = sim.Handle("editMessageText", Args("""{"chat_id":42,"message_id":100,"text":"x"}"""));

        Assert.Equal(400, call.StatusCode);
        Assert.Equal("Bad Request: message can't be edited", call.Response["description"]!.GetValue<string>());
    }

    [Fact]
    public void EditMessageText_TooLong_Returns400()
    {
        var sim = new BotApiSimulator();
        var id = sim.Handle("sendMessage", Args("""{"chat_id":5,"text":"one"}""")).Response["result"]!["message_id"]!.GetValue<long>();

        var tooLong = sim.Handle("editMessageText", new JsonObject { ["chat_id"] = 5, ["message_id"] = id, ["text"] = new string('a', 4097) });
        var maxLength = sim.Handle("editMessageText", new JsonObject { ["chat_id"] = 5, ["message_id"] = id, ["text"] = new string('a', 4096) });

        Assert.Equal("Bad Request: MESSAGE_TOO_LONG", tooLong.Response["description"]!.GetValue<string>());
        Assert.True(maxLength.Succeeded);
    }

    [Fact]
    public void EditMessageCaption_OnTextMessage_Returns400()
    {
        var sim = new BotApiSimulator();
        var id = sim.Handle("sendMessage", Args("""{"chat_id":5,"text":"one"}""")).Response["result"]!["message_id"]!.GetValue<long>();

        var call = sim.Handle("editMessageCaption", new JsonObject { ["chat_id"] = 5, ["message_id"] = id, ["caption"] = "x" });

        Assert.Equal(400, call.StatusCode);
        Assert.Contains("there is no caption in the message to edit", call.Response["description"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public void EditMessageCaption_TooLong_Returns400()
    {
        var sim = new BotApiSimulator();
        var id = sim.Handle("sendPhoto", Args("""{"chat_id":42,"photo":"abc","caption":"pic"}""")).Response["result"]!["message_id"]!.GetValue<long>();

        var tooLong = sim.Handle("editMessageCaption", new JsonObject { ["chat_id"] = 42, ["message_id"] = id, ["caption"] = new string('a', 1025) });
        var maxLength = sim.Handle("editMessageCaption", new JsonObject { ["chat_id"] = 42, ["message_id"] = id, ["caption"] = new string('a', 1024) });

        Assert.Equal("Bad Request: MEDIA_CAPTION_TOO_LONG", tooLong.Response["description"]!.GetValue<string>());
        Assert.True(maxLength.Succeeded);
    }

    [Fact]
    public void EditMessageText_DropsStaleEntities()
    {
        var sim = new BotApiSimulator();
        var id = sim.Handle("sendMessage", Args("""{"chat_id":5,"text":"bold","entities":[{"type":"bold","offset":0,"length":2}]}""")).Response["result"]!["message_id"]!.GetValue<long>();

        var dropped = sim.Handle("editMessageText", new JsonObject { ["chat_id"] = 5, ["message_id"] = id, ["text"] = "plain" });
        var withEntities = sim.Handle("editMessageText", Args($$"""{"chat_id":5,"message_id":{{id}},"text":"plain!","entities":[{"type":"italic","offset":0,"length":5}]}"""));

        Assert.True(dropped.Succeeded);
        Assert.False(dropped.Response["result"]!.AsObject().ContainsKey("entities"));
        Assert.Equal("italic", withEntities.Response["result"]!["entities"]![0]!["type"]!.GetValue<string>());
    }

    [Fact]
    public void EditMessageText_NumericNewValueEqualToStoredText_IsNotModified()
    {
        var sim = new BotApiSimulator();
        sim.Handle("sendMessage", Args("""{"chat_id":5,"text":"123"}"""));

        var call = sim.Handle("editMessageText", Args("""{"chat_id":5,"message_id":1,"text":123}"""));

        Assert.Equal(400, call.StatusCode);
        Assert.Contains("message is not modified", call.Response["description"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public void UnknownMethod_Returns404()
    {
        Assert.Equal(404, new BotApiSimulator().Handle("sendTelepathy", []).StatusCode);
    }

    [Fact]
    public void RateLimitEveryN_RejectsEveryNthCallWithRetryAfter()
    {
        var sim = new BotApiSimulator(new FakeBotApiOptions { RateLimitEveryN = 3, RetryAfterSeconds = 7 });

        var calls = Enumerable.Range(0, 6).Select(_ => sim.Handle("getMe", [])).ToList();

        Assert.Equal([false, false, true, false, false, true], calls.Select(c => c.RateLimited));
        Assert.Equal(7, calls[2].Response["parameters"]!["retry_after"]!.GetValue<int>());
    }

    [Fact]
    public void CustomHandler_OverridesBuiltInResult()
    {
        var sim = new BotApiSimulator();
        sim.SetHandler("getChat", args => new JsonObject { ["id"] = args["chat_id"]!.DeepClone(), ["title"] = "Custom" });

        var call = sim.Handle("getchat", Args("""{"chat_id":-5}"""));

        Assert.Equal("Custom", call.Response["result"]!["title"]!.GetValue<string>());
    }

    [Fact]
    public async Task GetUpdates_OffsetConfirmsAndRemovesEarlierUpdates()
    {
        var sim = new BotApiSimulator();
        sim.EnqueueUpdate(TestData.TextUpdate(1, 42, "a"));
        sim.EnqueueUpdate(TestData.TextUpdate(2, 42, "b"));

        var (_, first) = await sim.HandleAsync("getUpdates", []);
        var (_, again) = await sim.HandleAsync("getUpdates", Args("""{"offset":2}"""));
        var (_, empty) = await sim.HandleAsync("getUpdates", Args("""{"offset":3}"""));

        Assert.Equal(2, first["result"]!.AsArray().Count);
        Assert.Equal(2, Assert.Single(again["result"]!.AsArray())!["update_id"]!.GetValue<long>());
        Assert.Empty(empty["result"]!.AsArray());
        Assert.Equal(0, sim.PendingUpdates);
        Assert.Equal(3, sim.ConfirmedOffset);
        Assert.Empty(sim.Calls);
    }

    [Fact]
    public async Task GetUpdates_LongPoll_WakesWhenUpdateArrives()
    {
        var sim = new BotApiSimulator();
        var poll = sim.HandleAsync("getUpdates", Args("""{"timeout":10}"""));

        await Task.Delay(50);
        Assert.False(poll.IsCompleted);
        sim.EnqueueUpdate(TestData.TextUpdate(9, 42, "late"));
        var (_, response) = await poll.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(9, Assert.Single(response["result"]!.AsArray())!["update_id"]!.GetValue<long>());
    }

    [Fact]
    public async Task GetUpdates_DuplicateEnqueuedAfterItsIdWasConfirmed_IsDeliveredOnce()
    {
        var sim = new BotApiSimulator();
        sim.EnqueueUpdate(TestData.TextUpdate(1, 42, "a"));
        await sim.HandleAsync("getUpdates", []);
        await sim.HandleAsync("getUpdates", Args("""{"offset":2}"""));

        sim.EnqueueUpdate(TestData.TextUpdate(1, 42, "a"));
        var (_, redelivered) = await sim.HandleAsync("getUpdates", Args("""{"offset":2}"""));
        var (_, after) = await sim.HandleAsync("getUpdates", Args("""{"offset":2}"""));

        Assert.Equal(1, Assert.Single(redelivered["result"]!.AsArray())!["update_id"]!.GetValue<long>());
        Assert.Empty(after["result"]!.AsArray());
        Assert.Equal(0, sim.DroppedUpdates);
        Assert.Equal(0, sim.PendingUpdates);
    }

    [Fact]
    public async Task GetUpdates_ReorderedPair_HigherIdConfirmedFirst_LowerIdIsStillDelivered()
    {
        var sim = new BotApiSimulator();
        sim.EnqueueUpdate(TestData.TextUpdate(2, 42, "b"));
        var (_, first) = await sim.HandleAsync("getUpdates", []);
        await sim.HandleAsync("getUpdates", Args("""{"offset":3}"""));

        sim.EnqueueUpdate(TestData.TextUpdate(1, 42, "a"));
        var (_, second) = await sim.HandleAsync("getUpdates", Args("""{"offset":3}"""));

        Assert.Equal(2, Assert.Single(first["result"]!.AsArray())!["update_id"]!.GetValue<long>());
        Assert.Equal(1, Assert.Single(second["result"]!.AsArray())!["update_id"]!.GetValue<long>());
        Assert.Equal(0, sim.DroppedUpdates);
    }

    [Fact]
    public async Task GetUpdates_LimitSmallerThanQueue_ReturnsOnlyLimit_AndKeepsTheRest()
    {
        var sim = new BotApiSimulator();
        for (var id = 1; id <= 5; id++)
        {
            sim.EnqueueUpdate(TestData.TextUpdate(id, 42, "m" + id));
        }

        var (_, page) = await sim.HandleAsync("getUpdates", Args("""{"limit":2}"""));
        var (_, next) = await sim.HandleAsync("getUpdates", Args("""{"offset":3,"limit":2}"""));

        Assert.Equal([1L, 2L], page["result"]!.AsArray().Select(u => u!["update_id"]!.GetValue<long>()));
        Assert.Equal([3L, 4L], next["result"]!.AsArray().Select(u => u!["update_id"]!.GetValue<long>()));
        Assert.Equal(3, sim.PendingUpdates);
    }

    [Fact]
    public async Task GetUpdates_NegativeOffset_ReturnsLastN_AndForgetsEarlierUpdates()
    {
        var sim = new BotApiSimulator();
        for (var id = 1; id <= 5; id++)
        {
            sim.EnqueueUpdate(TestData.TextUpdate(id, 42, "m" + id));
        }

        var (_, response) = await sim.HandleAsync("getUpdates", Args("""{"offset":-2}"""));

        Assert.Equal([4L, 5L], response["result"]!.AsArray().Select(u => u!["update_id"]!.GetValue<long>()));
        Assert.Equal(3, sim.DroppedUpdates);
        Assert.Equal(2, sim.PendingUpdates);
        Assert.Equal(0, sim.ConfirmedOffset);
    }

    [Fact]
    public async Task GetUpdates_OverlappingLongPoll_IsRejectedWith409()
    {
        var sim = new BotApiSimulator();
        using var cts = new CancellationTokenSource();
        var first = sim.HandleAsync("getUpdates", Args("""{"timeout":30}"""), cts.Token);

        var (status, body) = await sim.HandleAsync("getUpdates", Args("""{"timeout":30}"""));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        Assert.Equal(409, status);
        Assert.False(body["ok"]!.GetValue<bool>());
        Assert.Contains("terminated by other getUpdates request", body["description"]!.GetValue<string>(), StringComparison.Ordinal);

        sim.EnqueueUpdate(TestData.TextUpdate(7, 42, "x"));
        var (afterStatus, afterBody) = await sim.HandleAsync("getUpdates", []);
        Assert.Equal(200, afterStatus);
        Assert.Equal(7, Assert.Single(afterBody["result"]!.AsArray())!["update_id"]!.GetValue<long>());
    }

    [Fact]
    public void SendMessage_Exactly4096Chars_Ok_4097_Rejected()
    {
        var sim = new BotApiSimulator();

        var atLimit = sim.Handle("sendMessage", new JsonObject { ["chat_id"] = 1, ["text"] = new string('a', 4096) });
        var overLimit = sim.Handle("sendMessage", new JsonObject { ["chat_id"] = 1, ["text"] = new string('a', 4097) });

        Assert.True(atLimit.Succeeded);
        Assert.Equal(400, overLimit.StatusCode);
        Assert.Equal("Bad Request: message is too long", overLimit.Response["description"]!.GetValue<string>());
    }

    [Fact]
    public void SendMessage_4096AstralChars_IsRejected()
    {
        // Length is counted in UTF-16 code units: each emoji (U+1F600) is a surrogate pair, two units.
        // Telegram counts UTF-16 too, so 2048 emoji (4096 units) fit and 2049 (4098 units) do not.
        var sim = new BotApiSimulator();
        var atLimit = string.Concat(Enumerable.Repeat("\U0001F600", 2048));
        var overLimit = string.Concat(Enumerable.Repeat("\U0001F600", 2049));

        var ok = sim.Handle("sendMessage", new JsonObject { ["chat_id"] = 1, ["text"] = atLimit });
        var tooLong = sim.Handle("sendMessage", new JsonObject { ["chat_id"] = 1, ["text"] = overLimit });

        Assert.Equal(4096, atLimit.Length);
        Assert.True(ok.Succeeded);
        Assert.Equal("Bad Request: message is too long", tooLong.Response["description"]!.GetValue<string>());
    }

    [Fact]
    public void SendMessage_WhitespaceOnly_IsEmpty()
    {
        var call = new BotApiSimulator().Handle("sendMessage", new JsonObject { ["chat_id"] = 1, ["text"] = " \t\r\n " });

        Assert.Equal(400, call.StatusCode);
        Assert.Equal("Bad Request: message text is empty", call.Response["description"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("42", "private")]
    [InlineData("-5", "group")]
    [InlineData("-1001234567890", "supergroup")]
    [InlineData("\"@news\"", "channel")]
    [InlineData("\"42\"", "private")]
    public void ChatType_Inference(string chatIdJson, string expectedType)
    {
        var call = new BotApiSimulator().Handle("getChat", Args($$"""{"chat_id":{{chatIdJson}}}"""));

        Assert.Equal(expectedType, call.Response["result"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public void MessageIds_ContinueAfterIncoming()
    {
        var sim = new BotApiSimulator();
        sim.ObserveUpdate(TestData.TextUpdate(1, 42, "hi", messageId: 10));

        var sameChat = sim.Handle("sendMessage", Args("""{"chat_id":42,"text":"a"}"""));
        var otherChat = sim.Handle("sendMessage", Args("""{"chat_id":43,"text":"b"}"""));

        Assert.Equal(11, sameChat.Response["result"]!["message_id"]!.GetValue<long>());
        Assert.Equal(1, otherChat.Response["result"]!["message_id"]!.GetValue<long>());
    }

    [Fact]
    public void MessageIds_AreIndependentPerChat()
    {
        var sim = new BotApiSimulator();
        sim.Handle("sendMessage", Args("""{"chat_id":1,"text":"a"}"""));
        sim.Handle("sendMessage", Args("""{"chat_id":1,"text":"b"}"""));
        sim.Handle("sendMessage", Args("""{"chat_id":1,"text":"c"}"""));

        var otherChat = sim.Handle("sendMessage", Args("""{"chat_id":2,"text":"d"}"""));
        var firstChatAgain = sim.Handle("sendMessage", Args("""{"chat_id":1,"text":"e"}"""));

        Assert.Equal(1, otherChat.Response["result"]!["message_id"]!.GetValue<long>());
        Assert.Equal(4, firstChatAgain.Response["result"]!["message_id"]!.GetValue<long>());
    }

    [Fact]
    public void ChatIdAsStringAndNumber_ShareSequence()
    {
        var sim = new BotApiSimulator();

        var asNumber = sim.Handle("sendMessage", Args("""{"chat_id":42,"text":"a"}"""));
        var asString = sim.Handle("sendMessage", Args("""{"chat_id":"42","text":"b"}"""));

        Assert.Equal(1, asNumber.Response["result"]!["message_id"]!.GetValue<long>());
        Assert.Equal(2, asString.Response["result"]!["message_id"]!.GetValue<long>());
    }

    [Fact]
    public void Edit_SameTextDifferentMarkup_IsModified()
    {
        var sim = new BotApiSimulator();
        var id = sim.Handle("sendMessage", Args("""{"chat_id":5,"text":"one"}""")).Response["result"]!["message_id"]!.GetValue<long>();

        var call = sim.Handle("editMessageText", new JsonObject
        {
            ["chat_id"] = 5,
            ["message_id"] = id,
            ["text"] = "one",
            ["reply_markup"] = JsonNode.Parse("""{"inline_keyboard":[[{"text":"b","callback_data":"x"}]]}"""),
        });

        Assert.True(call.Succeeded);
        Assert.Equal("x", call.Response["result"]!["reply_markup"]!["inline_keyboard"]![0]![0]!["callback_data"]!.GetValue<string>());
    }

    [Fact]
    public void Edit_SameTextSameMarkup_NotModified()
    {
        var sim = new BotApiSimulator();
        var id = sim.Handle("sendMessage", Args("""{"chat_id":5,"text":"one","reply_markup":{"inline_keyboard":[[{"text":"b","callback_data":"x"}]]}}""")).Response["result"]!["message_id"]!.GetValue<long>();

        var call = sim.Handle("editMessageText", new JsonObject
        {
            ["chat_id"] = 5,
            ["message_id"] = id,
            ["text"] = "one",
            ["reply_markup"] = JsonNode.Parse("""{"inline_keyboard":[[{"text":"b","callback_data":"x"}]]}"""),
        });

        Assert.Equal(400, call.StatusCode);
        Assert.Contains("message is not modified", call.Response["description"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public void Edit_AfterDelete_Returns400()
    {
        var sim = new BotApiSimulator();
        var id = sim.Handle("sendMessage", Args("""{"chat_id":5,"text":"one"}""")).Response["result"]!["message_id"]!.GetValue<long>();
        sim.Handle("deleteMessage", new JsonObject { ["chat_id"] = 5, ["message_id"] = id });

        var call = sim.Handle("editMessageText", new JsonObject { ["chat_id"] = 5, ["message_id"] = id, ["text"] = "two" });

        Assert.Equal(400, call.StatusCode);
        Assert.Equal("Bad Request: message to edit not found", call.Response["description"]!.GetValue<string>());
    }

    [Fact]
    public void Delete_Twice_SecondIs400()
    {
        var sim = new BotApiSimulator();
        var id = sim.Handle("sendMessage", Args("""{"chat_id":5,"text":"one"}""")).Response["result"]!["message_id"]!.GetValue<long>();

        var first = sim.Handle("deleteMessage", new JsonObject { ["chat_id"] = 5, ["message_id"] = id });
        var second = sim.Handle("deleteMessage", new JsonObject { ["chat_id"] = 5, ["message_id"] = id });

        Assert.True(first.Succeeded);
        Assert.Equal(400, second.StatusCode);
        Assert.Equal("Bad Request: message to delete not found", second.Response["description"]!.GetValue<string>());
    }

    [Fact]
    public void AnswerCallback_200CharsOk_201Rejected()
    {
        var sim = new BotApiSimulator();

        var atLimit = sim.Handle("answerCallbackQuery", new JsonObject { ["callback_query_id"] = "q1", ["text"] = new string('a', 200) });
        var overLimit = sim.Handle("answerCallbackQuery", new JsonObject { ["callback_query_id"] = "q2", ["text"] = new string('a', 201) });

        Assert.True(atLimit.Succeeded);
        Assert.Equal(400, overLimit.StatusCode);
        Assert.Equal("Bad Request: MESSAGE_TOO_LONG", overLimit.Response["description"]!.GetValue<string>());
    }

    [Fact]
    public void AnswerCallback_Twice_SecondRejected()
    {
        var sim = new BotApiSimulator();

        var first = sim.Handle("answerCallbackQuery", Args("""{"callback_query_id":"q1"}"""));
        var second = sim.Handle("answerCallbackQuery", Args("""{"callback_query_id":"q1"}"""));

        Assert.True(first.Succeeded);
        Assert.Equal(400, second.StatusCode);
        Assert.Contains("query is too old", second.Response["description"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public void Copy_ReturnsOnlyMessageId_Forward_ReturnsMessageWithOrigin()
    {
        var sim = new BotApiSimulator();
        sim.Handle("sendMessage", Args("""{"chat_id":5,"text":"src"}"""));

        var copy = sim.Handle("copyMessage", Args("""{"chat_id":6,"from_chat_id":5,"message_id":1}"""));
        var forward = sim.Handle("forwardMessage", Args("""{"chat_id":6,"from_chat_id":5,"message_id":1}"""));

        Assert.Equal(["message_id"], copy.Response["result"]!.AsObject().Select(p => p.Key));
        Assert.Equal(1, copy.Response["result"]!["message_id"]!.GetValue<long>());
        Assert.Equal(2, forward.Response["result"]!["message_id"]!.GetValue<long>());
        Assert.Equal("src", forward.Response["result"]!["text"]!.GetValue<string>());
        Assert.Equal("chat", forward.Response["result"]!["forward_origin"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public void Forward_UnknownSource_StillCreatesMessage()
    {
        // Documents current lenient behaviour: real Telegram answers 400 for a missing source message.
        var call = new BotApiSimulator().Handle("forwardMessage", Args("""{"chat_id":6,"from_chat_id":9,"message_id":77}"""));

        Assert.True(call.Succeeded);
        Assert.Equal(1, call.Response["result"]!["message_id"]!.GetValue<long>());
        Assert.False(call.Response["result"]!.AsObject().ContainsKey("text"));
        Assert.NotNull(call.Response["result"]!["forward_origin"]);
    }

    [Fact]
    public void GetFile_IsStableWithinInstance()
    {
        var sim = new BotApiSimulator();

        var first = sim.Handle("getFile", Args("""{"file_id":"AgACAgIAAxkB"}"""));
        var second = sim.Handle("getFile", Args("""{"file_id":"AgACAgIAAxkB"}"""));

        Assert.Equal(first.Response["result"]!["file_unique_id"]!.GetValue<string>(), second.Response["result"]!["file_unique_id"]!.GetValue<string>());
    }

    [Fact]
    public void Require_EmptyString_IsMissing()
    {
        var call = new BotApiSimulator().Handle("sendChatAction", Args("""{"chat_id":1,"action":""}"""));

        Assert.Equal(400, call.StatusCode);
        Assert.Equal("Bad Request: action is empty", call.Response["description"]!.GetValue<string>());
    }

    [Fact]
    public void MethodNames_AreCaseInsensitive()
    {
        var call = new BotApiSimulator().Handle("SENDMESSAGE", Args("""{"chat_id":1,"text":"hi"}"""));

        Assert.True(call.Succeeded);
        Assert.Equal(1, call.Response["result"]!["message_id"]!.GetValue<long>());
    }

    [Fact]
    public void Handler_Override_ReplacesBuiltin()
    {
        var sim = new BotApiSimulator();
        sim.SetHandler("sendMessage", _ => new JsonObject { ["message_id"] = 999 });

        // Without the override this call fails validation (no chat_id); the override answers instead.
        var call = sim.Handle("sendMessage", Args("""{"text":"x"}"""));

        Assert.True(call.Succeeded);
        Assert.Equal(999, call.Response["result"]!["message_id"]!.GetValue<int>());
    }

    [Fact]
    public void ClearCalls_KeepsMessageState()
    {
        var sim = new BotApiSimulator();
        var id = sim.Handle("sendMessage", Args("""{"chat_id":5,"text":"one"}""")).Response["result"]!["message_id"]!.GetValue<long>();
        sim.ClearCalls();

        var call = sim.Handle("editMessageText", new JsonObject { ["chat_id"] = 5, ["message_id"] = id, ["text"] = "two" });

        Assert.True(call.Succeeded);
        Assert.Equal("two", Assert.Single(sim.Calls).Response["result"]!["text"]!.GetValue<string>());
    }
}
