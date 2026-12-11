using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace TelegramUpdateReplay;

/// <summary>
/// In-memory model of the Bot API: tracks sent messages, answered callback queries and files, validates
/// arguments the way Telegram does for common mistakes, records every call and serves <c>getUpdates</c>.
/// Usable without HTTP; <see cref="FakeBotApi"/> exposes it over Kestrel.
/// </summary>
public sealed class BotApiSimulator
{
    private const int MaxTextLength = 4096;
    private const int MaxCaptionLength = 1024;
    private static readonly string[] MediaFields =
    [
        "photo", "document", "video", "audio", "voice", "animation", "sticker", "video_note",
    ];

    private readonly FakeBotApiOptions _options;
    private readonly Lock _gate = new();
    private readonly List<RecordedCall> _calls = [];
    private readonly Dictionary<string, JsonObject> _messages = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _lastMessageId = new(StringComparer.Ordinal);
    private readonly HashSet<string> _answeredQueries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Func<JsonObject, JsonNode>> _handlers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<int> _forcedRateLimits = new();
    private readonly List<QueuedUpdate> _updates = [];
    private readonly HashSet<long> _handedOutIds = [];
    private TaskCompletionSource _updateSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private JsonNode _commands = new JsonArray();
    private string _webhookUrl = string.Empty;
    private long _sequence;
    private long _confirmedOffset;
    private int _delivered;
    private int _dropped;
    private bool _pollInFlight;
    private int _activePolls;

    /// <summary>Creates a simulator.</summary>
    public BotApiSimulator(FakeBotApiOptions? options = null)
    {
        _options = options ?? new FakeBotApiOptions();
    }

    /// <summary>Gets a snapshot of all recorded calls (getUpdates polling is not recorded).</summary>
    public IReadOnlyList<RecordedCall> Calls
    {
        get
        {
            lock (_gate)
            {
                return _calls.ToArray();
            }
        }
    }

    /// <summary>Gets the number of <c>getUpdates</c> long polls currently waiting; 0 when none is open.</summary>
    internal int ActivePolls
    {
        get
        {
            lock (_gate)
            {
                return _activePolls;
            }
        }
    }

    /// <summary>Gets recorded calls that Telegram would have accepted.</summary>
    public IReadOnlyList<RecordedCall> SucceededCalls => Calls.Where(c => c.Succeeded).ToArray();

    /// <summary>Gets the number of queued updates not yet confirmed through a <c>getUpdates</c> offset.</summary>
    public int PendingUpdates
    {
        get
        {
            lock (_gate)
            {
                return _updates.Count;
            }
        }
    }

    /// <summary>Gets the highest offset confirmed by the bot via <c>getUpdates</c>.</summary>
    public long ConfirmedOffset => Interlocked.Read(ref _confirmedOffset);

    /// <summary>Gets how many updates were handed out by <c>getUpdates</c>, counting redeliveries.</summary>
    public int DeliveredUpdates => Volatile.Read(ref _delivered);

    /// <summary>
    /// Gets how many queued updates were confirmed (by a positive <c>getUpdates</c> offset) or forgotten (by a negative
    /// one) before any <c>getUpdates</c> handed them out, and whose id the bot never received.
    /// </summary>
    public int DroppedUpdates => Volatile.Read(ref _dropped);

    /// <summary>Overrides the response of a method. The function receives arguments and returns the <c>result</c> value.</summary>
    public void SetHandler(string method, Func<JsonObject, JsonNode> handler)
    {
        lock (_gate)
        {
            _handlers[method] = handler;
        }
    }

    /// <summary>Forces the next call (of any method) to fail with 429 and the given <c>retry_after</c>.</summary>
    public void FailNextWithRateLimit(int retryAfterSeconds)
    {
        lock (_gate)
        {
            _forcedRateLimits.Enqueue(retryAfterSeconds);
        }
    }

    /// <summary>Forgets recorded calls but keeps message state.</summary>
    public void ClearCalls()
    {
        lock (_gate)
        {
            _calls.Clear();
        }
    }

    /// <summary>
    /// Registers messages contained in an update, so new message ids continue after them and the
    /// bot can reply to them.
    /// </summary>
    public void ObserveUpdate(JsonObject update)
    {
        ArgumentNullException.ThrowIfNull(update);
        foreach (var field in new[] { "message", "edited_message", "channel_post", "edited_channel_post" })
        {
            if (update[field] is JsonObject message)
            {
                TrackIncoming(message);
            }
        }

        if (update["callback_query"]?["message"] is JsonObject cbMessage)
        {
            TrackIncoming(cbMessage);
        }
    }

    /// <summary>Queues an update for <c>getUpdates</c>.</summary>
    public void EnqueueUpdate(JsonObject update)
    {
        ArgumentNullException.ThrowIfNull(update);
        ObserveUpdate(update);
        TaskCompletionSource signal;
        lock (_gate)
        {
            _updates.Add(new QueuedUpdate(UpdateId(update) ?? long.MaxValue, (JsonObject)update.DeepClone()));
            signal = _updateSignal;
            _updateSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        signal.TrySetResult();
    }

    /// <summary>Handles a call, including long-polling <c>getUpdates</c>.</summary>
    public async Task<(int StatusCode, JsonNode Response)> HandleAsync(string method, JsonObject args, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(method);
        if (string.Equals(method, "getUpdates", StringComparison.OrdinalIgnoreCase))
        {
            // Telegram allows one getUpdates at a time per bot token; an overlapping poll is refused, not queued.
            lock (_gate)
            {
                if (_pollInFlight)
                {
                    return Error(409, "Conflict: terminated by other getUpdates request; make sure that only one bot instance is running");
                }

                _pollInFlight = true;
                _activePolls++;
            }

            try
            {
                var result = await GetUpdatesAsync(args, cancellationToken).ConfigureAwait(false);
                return (200, Ok(result));
            }
            finally
            {
                lock (_gate)
                {
                    _pollInFlight = false;
                    _activePolls--;
                }
            }
        }

        var call = Handle(method, args);
        return (call.StatusCode, call.Response);
    }

    /// <summary>Handles a non-polling call synchronously and records it.</summary>
    public RecordedCall Handle(string method, JsonObject args, bool inline = false)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(args);
        var now = _options.TimeProvider.GetUtcNow();
        lock (_gate)
        {
            var sequence = ++_sequence;
            var (status, response) = RateLimitResponse(sequence, inline) ?? Dispatch(method, args, now);
            var call = new RecordedCall(sequence, method, (JsonObject)args.DeepClone(), now, status, response, inline);
            _calls.Add(call);
            return call;
        }
    }

    /// <summary>Waits until a call matching the predicate is recorded or the timeout elapses.</summary>
    public async Task<RecordedCall?> WaitForCallAsync(Func<RecordedCall, bool> predicate, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            var found = Calls.FirstOrDefault(predicate);
            if (found is not null || DateTime.UtcNow >= deadline)
            {
                return found;
            }

            await Task.Delay(10, cancellationToken).ConfigureAwait(false);
        }
    }

    private (int, JsonNode)? RateLimitResponse(long sequence, bool inline)
    {
        if (inline)
        {
            return null;
        }

        int? retryAfter = null;
        if (_forcedRateLimits.Count > 0)
        {
            retryAfter = _forcedRateLimits.Dequeue();
        }
        else if (_options.RateLimitEveryN > 0 && sequence % _options.RateLimitEveryN == 0)
        {
            retryAfter = _options.RetryAfterSeconds;
        }

        if (retryAfter is not { } seconds)
        {
            return null;
        }

        var error = Error(429, $"Too Many Requests: retry after {seconds}");
        error.Item2["parameters"] = new JsonObject { ["retry_after"] = seconds };
        return (error.Item1, error.Item2);
    }

    private async Task<JsonArray> GetUpdatesAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var offset = ReadLong(args, "offset") ?? 0;
        var limit = (int)Math.Clamp(ReadLong(args, "limit") ?? 100, 1, 100);
        var timeout = TimeSpan.FromSeconds(Math.Max(0, ReadLong(args, "timeout") ?? 0));
        if (timeout > _options.MaxLongPollWait)
        {
            timeout = _options.MaxLongPollWait;
        }

        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            Task signal;
            lock (_gate)
            {
                Confirm(offset);
                if (_updates.Count > 0)
                {
                    return Hand(limit);
                }

                signal = _updateSignal.Task;
            }

            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                return [];
            }

            try
            {
                await signal.WaitAsync(remaining, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return [];
            }
        }
    }

    // Caller holds _gate. Applies the offset the bot sent with its getUpdates call.
    private void Confirm(long offset)
    {
        if (offset < 0)
        {
            // Telegram: a negative offset returns the last -offset updates and forgets everything before them.
            var keep = offset < -_updates.Count ? _updates.Count : (int)-offset;
            for (var i = 0; i < _updates.Count - keep; i++)
            {
                if (!_updates[i].Handed && !_handedOutIds.Contains(_updates[i].Id))
                {
                    _dropped++;
                }
            }

            _updates.RemoveRange(0, _updates.Count - keep);
            return;
        }

        if (offset <= _confirmedOffset)
        {
            return;
        }

        _confirmedOffset = offset;
        for (var i = _updates.Count - 1; i >= 0; i--)
        {
            var update = _updates[i];
            if (update.Id >= offset || (!update.Handed && _handedOutIds.Contains(update.Id)))
            {
                // Still ahead of the bot, or a duplicate of an id the bot already received: keep it so it is delivered once.
                continue;
            }

            if (!update.Handed)
            {
                _dropped++;
            }

            _updates.RemoveAt(i);
        }
    }

    // Caller holds _gate. Hands out up to limit queued updates; updates the bot's offset already passed are removed after this.
    private JsonArray Hand(int limit)
    {
        var batch = new JsonArray();
        var taken = _updates.Take(limit).ToList();
        foreach (var update in taken)
        {
            batch.Add(update.Body.DeepClone());
            update.Handed = true;
            _handedOutIds.Add(update.Id);
        }

        _delivered += batch.Count;
        foreach (var update in taken.Where(u => u.Id < _confirmedOffset))
        {
            _updates.Remove(update);
        }

        return batch;
    }

    private (int, JsonNode) Dispatch(string method, JsonObject args, DateTimeOffset now)
    {
        if (_handlers.TryGetValue(method, out var custom))
        {
            return (200, Ok(custom(args)));
        }

        var lower = method.ToLowerInvariant();
        switch (lower)
        {
            case "getme":
                return (200, Ok(Me()));
            case "sendmessage":
                return SendMessage(args, now);
            case "sendchataction":
                return Require(args, "chat_id", "action") ?? (200, Ok(true));
            case "editmessagetext":
                return EditMessage(args, now, "text");
            case "editmessagecaption":
                return EditMessage(args, now, "caption");
            case "editmessagereplymarkup":
                return EditMessage(args, now, "reply_markup");
            case "deletemessage":
                return DeleteMessage(args);
            case "answercallbackquery":
                return AnswerCallbackQuery(args);
            case "answerinlinequery":
                return Require(args, "inline_query_id", "results") ?? (200, Ok(true));
            case "getfile":
                return GetFile(args);
            case "forwardmessage":
            case "copymessage":
                return ForwardOrCopy(args, now, lower == "copymessage");
            case "setwebhook":
                _webhookUrl = args["url"]?.ToString() ?? string.Empty;
                return (200, Ok(true));
            case "deletewebhook":
                _webhookUrl = string.Empty;
                return (200, Ok(true));
            case "getwebhookinfo":
                return (200, Ok(new JsonObject { ["url"] = _webhookUrl, ["pending_update_count"] = _updates.Count }));
            case "getchat":
                return Require(args, "chat_id") ?? (200, Ok(Chat(args["chat_id"]!)));
            case "setmycommands":
                _commands = args["commands"]?.DeepClone() ?? new JsonArray();
                return (200, Ok(true));
            case "getmycommands":
                return (200, Ok(_commands.DeepClone()));
            case "deletemycommands":
                _commands = new JsonArray();
                return (200, Ok(true));
            case "pinchatmessage":
            case "unpinchatmessage":
                return Require(args, "chat_id") ?? (200, Ok(true));
        }

        foreach (var field in MediaFields)
        {
            if (lower == "send" + field.Replace("_", string.Empty, StringComparison.Ordinal))
            {
                return SendMedia(args, now, field);
            }
        }

        return Error(404, "Not Found: method not found");
    }

    private (int, JsonNode) SendMessage(JsonObject args, DateTimeOffset now)
    {
        if (Require(args, "chat_id") is { } missing)
        {
            return missing;
        }

        var text = args["text"]?.ToString();
        if (string.IsNullOrWhiteSpace(text))
        {
            return Error(400, "Bad Request: message text is empty");
        }

        if (text.Length > MaxTextLength)
        {
            return Error(400, "Bad Request: message is too long");
        }

        var message = NewMessage(args, now);
        message["text"] = text;
        CopyIfPresent(args, message, "entities");
        Store(message);
        return (200, Ok(message.DeepClone()));
    }

    private (int, JsonNode) SendMedia(JsonObject args, DateTimeOffset now, string field)
    {
        if (Require(args, "chat_id", field) is { } missing)
        {
            return missing;
        }

        var source = args[field]!;
        var fileId = source is JsonValue v && v.TryGetValue<string>(out var id) && !id.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? id
            : "fake_" + field + "_" + _sequence.ToString(CultureInfo.InvariantCulture);
        var file = new JsonObject
        {
            ["file_id"] = fileId,
            ["file_unique_id"] = StableUniqueId(fileId),
            ["file_size"] = source is JsonObject upload ? upload["size"]?.DeepClone() : 0,
        };
        var message = NewMessage(args, now);
        message[field] = field == "photo" ? new JsonArray(file) : file;
        CopyIfPresent(args, message, "caption");
        CopyIfPresent(args, message, "caption_entities");
        Store(message);
        return (200, Ok(message.DeepClone()));
    }

    private (int, JsonNode) EditMessage(JsonObject args, DateTimeOffset now, string field)
    {
        if (args.ContainsKey("inline_message_id"))
        {
            return (200, Ok(true));
        }

        if (Require(args, "chat_id", "message_id") is { } missing)
        {
            return missing;
        }

        if (!_messages.TryGetValue(Key(args["chat_id"]!, args["message_id"]!), out var message))
        {
            return Error(400, "Bad Request: message to edit not found");
        }

        if (message["from"]?["id"]?.ToString() != _options.BotId.ToString(CultureInfo.InvariantCulture))
        {
            return Error(400, "Bad Request: message can't be edited");
        }

        var newValue = args[field];
        if (field != "reply_markup")
        {
            if (newValue is null || string.IsNullOrWhiteSpace(newValue.ToString()))
            {
                return Error(400, field == "text" ? "Bad Request: message text is empty" : "Bad Request: caption is empty");
            }

            if (field == "text" && !message.ContainsKey("text"))
            {
                return Error(400, "Bad Request: there is no text in the message to edit");
            }

            if (field == "caption" && !MediaFields.Any(f => message.ContainsKey(f)))
            {
                return Error(400, "Bad Request: there is no caption in the message to edit");
            }

            if (field == "text" && newValue.ToString().Length > MaxTextLength)
            {
                return Error(400, "Bad Request: MESSAGE_TOO_LONG");
            }

            if (field == "caption" && newValue.ToString().Length > MaxCaptionLength)
            {
                return Error(400, "Bad Request: MEDIA_CAPTION_TOO_LONG");
            }
        }

        var sameValue = field == "reply_markup"
            ? JsonNode.DeepEquals(message[field], newValue)
            : string.Equals(message[field]?.ToString(), newValue?.ToString(), StringComparison.Ordinal);
        var sameMarkup = field == "reply_markup" || JsonNode.DeepEquals(message["reply_markup"], args["reply_markup"]);
        if (sameValue && sameMarkup)
        {
            return Error(400, "Bad Request: message is not modified: specified new message content and reply markup are exactly the same as a current content and reply markup of the message");
        }

        if (field == "reply_markup")
        {
            message[field] = newValue?.DeepClone();
        }
        else
        {
            message[field] = newValue!.ToString();
            var entitiesField = field == "text" ? "entities" : "caption_entities";
            message.Remove(entitiesField);
            CopyIfPresent(args, message, entitiesField);
        }

        if (field != "reply_markup")
        {
            message["reply_markup"] = args["reply_markup"]?.DeepClone();
        }

        message["edit_date"] = now.ToUnixTimeSeconds();
        return (200, Ok(message.DeepClone()));
    }

    private (int, JsonNode) DeleteMessage(JsonObject args)
    {
        if (Require(args, "chat_id", "message_id") is { } missing)
        {
            return missing;
        }

        return _messages.Remove(Key(args["chat_id"]!, args["message_id"]!))
            ? (200, Ok(true))
            : Error(400, "Bad Request: message to delete not found");
    }

    private (int, JsonNode) AnswerCallbackQuery(JsonObject args)
    {
        if (Require(args, "callback_query_id") is { } missing)
        {
            return missing;
        }

        var text = args["text"]?.ToString();
        if (text is { Length: > 200 })
        {
            return Error(400, "Bad Request: MESSAGE_TOO_LONG");
        }

        return _answeredQueries.Add(args["callback_query_id"]!.ToString())
            ? (200, Ok(true))
            : Error(400, "Bad Request: query is too old and response timeout expired or query ID is invalid");
    }

    private static (int, JsonNode) GetFile(JsonObject args)
    {
        if (Require(args, "file_id") is { } missing)
        {
            return missing;
        }

        var fileId = args["file_id"]!.ToString();
        var unique = StableUniqueId(fileId);
        return (200, Ok(new JsonObject
        {
            ["file_id"] = fileId,
            ["file_unique_id"] = unique,
            ["file_size"] = 0,
            ["file_path"] = "files/" + unique,
        }));
    }

    private (int, JsonNode) ForwardOrCopy(JsonObject args, DateTimeOffset now, bool copy)
    {
        if (Require(args, "chat_id", "from_chat_id", "message_id") is { } missing)
        {
            return missing;
        }

        var hasSource = _messages.TryGetValue(Key(args["from_chat_id"]!, args["message_id"]!), out var source);
        var message = NewMessage(args, now);
        if (hasSource)
        {
            foreach (var field in new[] { "text", "caption", "photo", "document", "video", "audio", "voice", "sticker" })
            {
                CopyIfPresent(source!, message, field);
            }
        }

        if (!copy)
        {
            message["forward_origin"] = new JsonObject
            {
                ["type"] = "chat",
                ["date"] = now.ToUnixTimeSeconds(),
                ["sender_chat"] = Chat(args["from_chat_id"]!),
            };
        }

        Store(message);
        return copy
            ? (200, Ok(new JsonObject { ["message_id"] = message["message_id"]!.DeepClone() }))
            : (200, Ok(message.DeepClone()));
    }

    private JsonObject NewMessage(JsonObject args, DateTimeOffset now)
    {
        var chatId = args["chat_id"]!;
        var chatKey = chatId.ToString();
        var next = (_lastMessageId.TryGetValue(chatKey, out var last) ? last : 0) + 1;
        _lastMessageId[chatKey] = next;
        var message = new JsonObject
        {
            ["message_id"] = next,
            ["from"] = Me(),
            ["chat"] = Chat(chatId),
            ["date"] = now.ToUnixTimeSeconds(),
        };
        if (ReadLong(args, "reply_to_message_id") is { } replyTo)
        {
            message["reply_to_message"] = _messages.TryGetValue(chatKey + ":" + replyTo.ToString(CultureInfo.InvariantCulture), out var original)
                ? original.DeepClone()
                : new JsonObject { ["message_id"] = replyTo };
        }

        CopyIfPresent(args, message, "reply_markup");
        CopyIfPresent(args, message, "message_thread_id");
        return message;
    }

    private void TrackIncoming(JsonObject message)
    {
        var chatId = message["chat"]?["id"];
        var messageId = message["message_id"];
        if (chatId is null || messageId is null || !long.TryParse(messageId.ToString(), CultureInfo.InvariantCulture, out var id))
        {
            return;
        }

        lock (_gate)
        {
            var chatKey = chatId.ToString();
            if (!_lastMessageId.TryGetValue(chatKey, out var last) || id > last)
            {
                _lastMessageId[chatKey] = id;
            }

            _messages[Key(chatId, messageId)] = (JsonObject)message.DeepClone();
        }
    }

    private void Store(JsonObject message) => _messages[Key(message["chat"]!["id"]!, message["message_id"]!)] = message;

    private JsonObject Me() => new()
    {
        ["id"] = _options.BotId,
        ["is_bot"] = true,
        ["first_name"] = _options.BotFirstName,
        ["username"] = _options.BotUsername,
    };

    private static JsonObject Chat(JsonNode chatId)
    {
        var text = chatId.ToString();
        var type = text.StartsWith('@') ? "channel"
            : text.StartsWith("-100", StringComparison.Ordinal) ? "supergroup"
            : text.StartsWith('-') ? "group"
            : "private";
        return new JsonObject { ["id"] = chatId.DeepClone(), ["type"] = type };
    }

    private static string Key(JsonNode chatId, JsonNode messageId) => chatId.ToString() + ":" + messageId.ToString();

    // string.GetHashCode is randomised per process, so it cannot be used for values that appear in golden files.
    private static string StableUniqueId(string fileId)
    {
        var hash = 2166136261u;
        foreach (var b in Encoding.UTF8.GetBytes(fileId))
        {
            hash = unchecked((hash ^ b) * 16777619u);
        }

        return "u" + hash.ToString("x8", CultureInfo.InvariantCulture);
    }

    private static void CopyIfPresent(JsonObject from, JsonObject to, string field)
    {
        if (from[field] is { } value)
        {
            to[field] = value.DeepClone();
        }
    }

    private static (int, JsonNode)? Require(JsonObject args, params string[] fields)
    {
        foreach (var field in fields)
        {
            if (args[field] is null || string.IsNullOrEmpty(args[field]!.ToString()))
            {
                return Error(400, $"Bad Request: {field} is empty");
            }
        }

        return null;
    }

    private static long? ReadLong(JsonObject args, string field) =>
        args[field] is { } node && long.TryParse(node.ToString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;

    private static long? UpdateId(JsonObject update) => ReadLong(update, "update_id");

    private sealed class QueuedUpdate(long id, JsonObject body)
    {
        public long Id { get; } = id;

        public JsonObject Body { get; } = body;

        public bool Handed { get; set; }
    }

    private static JsonObject Ok(JsonNode? result) => new() { ["ok"] = true, ["result"] = result };

    private static (int, JsonObject) Error(int code, string description) =>
        (code, new JsonObject { ["ok"] = false, ["error_code"] = code, ["description"] = description });
}
