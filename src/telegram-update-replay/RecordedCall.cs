using System.Text.Json.Nodes;

namespace TelegramUpdateReplay;

/// <summary>
/// A Bot API call observed by <see cref="FakeBotApi"/>.
/// </summary>
/// <param name="Sequence">Monotonic call number starting at 1.</param>
/// <param name="Method">Bot API method name as sent (case preserved).</param>
/// <param name="Body">Normalised arguments.</param>
/// <param name="Timestamp">When the call arrived.</param>
/// <param name="StatusCode">HTTP status returned to the bot.</param>
/// <param name="Response">JSON response returned to the bot.</param>
/// <param name="Inline">True when the call was returned in a webhook response body rather than sent over HTTP.</param>
public sealed record RecordedCall(
    long Sequence,
    string Method,
    JsonObject Body,
    DateTimeOffset Timestamp,
    int StatusCode,
    JsonNode Response,
    bool Inline = false)
{
    /// <summary>Gets whether the call was rejected with 429 Too Many Requests.</summary>
    public bool RateLimited => StatusCode == 429;

    /// <summary>Gets whether Telegram would have accepted the call (<c>ok: true</c>).</summary>
    public bool Succeeded => StatusCode == 200;

    /// <summary>Converts the call to a corpus entry suitable for golden files.</summary>
    public CorpusEntry ToCorpusEntry() => CorpusEntry.ForCall(Method, (JsonObject)Body.DeepClone(), Timestamp, Response.DeepClone());
}
