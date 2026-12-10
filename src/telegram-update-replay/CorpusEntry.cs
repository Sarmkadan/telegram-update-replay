using System.Text.Json.Nodes;

namespace TelegramUpdateReplay;

/// <summary>
/// Kind of a corpus line.
/// </summary>
public enum EntryKind
{
    /// <summary>An incoming update delivered by Telegram to the bot.</summary>
    Update,

    /// <summary>An outgoing Bot API call made by the bot.</summary>
    Call,
}

/// <summary>
/// One line of a JSONL corpus: either an incoming update or an outgoing Bot API call.
/// </summary>
public sealed class CorpusEntry
{
    /// <summary>Gets whether this entry is an update or a call.</summary>
    public required EntryKind Kind { get; init; }

    /// <summary>Gets the moment the entry was observed.</summary>
    public DateTimeOffset Timestamp { get; init; }

    /// <summary>Gets the Bot API method name for calls; null for updates.</summary>
    public string? Method { get; init; }

    /// <summary>Gets the update payload or the call arguments.</summary>
    public required JsonObject Body { get; init; }

    /// <summary>Gets the Bot API response for calls, when known.</summary>
    public JsonNode? Response { get; init; }

    /// <summary>Gets the <c>update_id</c> of an update entry, if present.</summary>
    public long? UpdateId => TryGetInt64(Body["update_id"], out var id) ? id : null;

    /// <summary>Creates an update entry.</summary>
    public static CorpusEntry ForUpdate(JsonObject body, DateTimeOffset timestamp) =>
        new() { Kind = EntryKind.Update, Body = body, Timestamp = timestamp };

    /// <summary>Creates a call entry.</summary>
    public static CorpusEntry ForCall(string method, JsonObject body, DateTimeOffset timestamp, JsonNode? response = null) =>
        new() { Kind = EntryKind.Call, Method = method, Body = body, Timestamp = timestamp, Response = response };

    /// <summary>Returns a copy of this entry with a different body and response.</summary>
    public CorpusEntry With(JsonObject body, JsonNode? response) =>
        new() { Kind = Kind, Method = Method, Timestamp = Timestamp, Body = body, Response = response };

    /// <summary>Reads an integral JSON number regardless of the CLR type backing the node.</summary>
    internal static bool TryGetInt64(JsonNode? node, out long value)
    {
        value = 0;
        return node is JsonValue v
               && v.GetValueKind() == System.Text.Json.JsonValueKind.Number
               && long.TryParse(v.ToJsonString(), System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out value);
    }
}
