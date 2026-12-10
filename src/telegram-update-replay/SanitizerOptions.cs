namespace TelegramUpdateReplay;

/// <summary>
/// Configures which fields <see cref="Sanitizer"/> rewrites and how.
/// </summary>
public sealed class SanitizerOptions
{
    /// <summary>
    /// Gets or sets the secret salt. The same salt produces the same pseudonyms, so a corpus and its golden
    /// file stay consistent; change it to unlink sanitised corpora from each other.
    /// </summary>
    public string Salt { get; set; } = "tg-replay";

    /// <summary>Gets or sets whether phone numbers and @mentions inside text and captions are replaced.</summary>
    public bool ScrubText { get; set; } = true;

    /// <summary>Gets ids that are kept verbatim, typically the bot's own user id.</summary>
    public ISet<long> PreservedIds { get; } = new HashSet<long>();

    /// <summary>Gets property names whose numeric or string value is a user or chat id anywhere in the tree.</summary>
    public ISet<string> IdFields { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "chat_id", "user_id", "from_chat_id", "sender_chat_id", "migrate_to_chat_id", "migrate_from_chat_id",
    };

    /// <summary>Gets parent property names whose child <c>id</c> is a user or chat id.</summary>
    public ISet<string> IdContainers { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "from", "chat", "user", "sender_chat", "forward_from", "forward_from_chat", "new_chat_member",
        "new_chat_members", "left_chat_member", "old_chat_member", "users", "via_bot", "sender_user", "actor_chat",
    };

    /// <summary>Gets property names that hold personal names.</summary>
    public ISet<string> NameFields { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "first_name", "last_name",
    };

    /// <summary>Gets property names that hold Telegram file identifiers.</summary>
    public ISet<string> FileIdFields { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "file_id", "file_unique_id", "file_path",
    };

    /// <summary>Gets property names that hold free text scanned when <see cref="ScrubText"/> is on.</summary>
    public ISet<string> TextFields { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "text", "caption", "query", "bio", "description",
    };
}
