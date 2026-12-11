using System.Globalization;
using System.Text.Json.Nodes;
using TelegramUpdateReplay;

namespace TelegramUpdateReplay.Tests;

/// <summary>
/// Seeded property checks for <see cref="Sanitizer"/>. Every theory case uses <c>new Random(seed)</c> for seeds
/// 0..199, so a failure message names the seed and input needed to reproduce it.
/// </summary>
public class SanitizerPropertyTests
{
    private const long SupergroupLimit = -1_000_000_000_000;
    private const string Letters = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ";
    private const string LowerLetters = "abcdefghijklmnopqrstuvwxyz";
    private const string LettersAndDigits = Letters + "0123456789";

    public static IEnumerable<object[]> Seeds() => Enumerable.Range(0, 200).Select(seed => new object[] { seed });

    [Theory]
    [MemberData(nameof(Seeds))]
    public void MapId_PreservesSignAndRange(int seed)
    {
        var rng = new Random(seed);
        var sanitizer = new Sanitizer();

        for (var i = 0; i < 2000; i++)
        {
            var id = RandomId(rng);
            var input = id.ToString(CultureInfo.InvariantCulture);
            var mapped = sanitizer.MapId(id);
            var output = mapped.ToString(CultureInfo.InvariantCulture);

            if (Math.Sign(mapped) != Math.Sign(id))
            {
                Fail(seed, input, $"sign changed, mapped to {output}");
            }

            if (id <= SupergroupLimit && mapped > SupergroupLimit)
            {
                Fail(seed, input, $"supergroup left the supergroup range, mapped to {output}");
            }

            if (id > SupergroupLimit && mapped <= SupergroupLimit)
            {
                Fail(seed, input, $"non-supergroup mapped into the supergroup range, mapped to {output}");
            }

            if (mapped == id)
            {
                Fail(seed, input, "mapped to itself");
            }
        }

        if (sanitizer.MapId(0) != 0)
        {
            Fail(seed, "0", "MapId(0) is not 0");
        }

        var preserved = RandomId(rng);
        var options = new SanitizerOptions();
        options.PreservedIds.Add(preserved);
        if (new Sanitizer(options).MapId(preserved) != preserved)
        {
            Fail(seed, preserved.ToString(CultureInfo.InvariantCulture), "preserved id was not returned unchanged");
        }
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void MapId_IsDeterministicAcrossInstances_AndSaltSensitive(int seed)
    {
        var rng = new Random(seed);
        var first = new Sanitizer(new SanitizerOptions { Salt = "property-salt" });
        var second = new Sanitizer(new SanitizerOptions { Salt = "property-salt" });
        var other = new Sanitizer(new SanitizerOptions { Salt = "other-salt" });
        var changed = 0;

        for (var i = 0; i < 1000; i++)
        {
            var id = RandomId(rng);
            var mapped = first.MapId(id);
            if (second.MapId(id) != mapped)
            {
                Fail(seed, id.ToString(CultureInfo.InvariantCulture), "two instances with the same salt disagree");
            }

            if (other.MapId(id) != mapped)
            {
                changed++;
            }
        }

        if (changed < 990)
        {
            Fail(seed, "1000 random ids", $"only {changed} pseudonyms changed with another salt (need at least 990)");
        }
    }

    /// <summary>
    /// Counts pseudonym collisions over 20 000 distinct private ids. Runs once with seed 0 because the work is
    /// large. For a space of 900 000 000 slots the birthday bound n²/2N gives about 0.2 expected collisions here,
    /// but the real user range is 2^44 (about 1.76·10^13) and the expected count is about 1·10^-5. The threshold
    /// of 20 is a regression guard that catches a drop back to a small space.
    /// </summary>
    [Fact]
    public void MapId_CollisionRate_OverPrivateIds_IsBelowThreshold()
    {
        var rng = new Random(0);
        var ids = new HashSet<long>();
        while (ids.Count < 20_000)
        {
            ids.Add(rng.NextInt64(1, 10_000_000_000));
        }

        var sanitizer = new Sanitizer();
        var pseudonyms = ids.Select(id => sanitizer.MapId(id)).ToList();
        var collisions = pseudonyms.Count - pseudonyms.ToHashSet().Count;

        Assert.True(collisions < 20, $"seed 0: {collisions} collisions among 20000 distinct private ids (threshold 20)");
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void MapPhone_KeepsDigitCountAndPlus(int seed)
    {
        var rng = new Random(seed);
        var sanitizer = new Sanitizer();

        for (var i = 0; i < 200; i++)
        {
            var phone = RandomPhone(rng);
            var mapped = sanitizer.MapPhone(phone);

            if (CountDigits(mapped) != CountDigits(phone))
            {
                Fail(seed, phone, $"digit count {CountDigits(phone)} became {CountDigits(mapped)} in {mapped}");
            }

            if (phone.StartsWith('+') != mapped.StartsWith('+'))
            {
                Fail(seed, phone, $"leading '+' not preserved, mapped to {mapped}");
            }

            // MapPhone keeps every non-digit character in place, so separators are not dropped and the length is unchanged.
            if (mapped.Length != phone.Length)
            {
                Fail(seed, phone, $"length changed, mapped to {mapped}");
            }
        }

        if (sanitizer.MapPhone("abc") != "abc")
        {
            Fail(seed, "abc", "input without digits was changed");
        }
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void MapUsername_CaseInsensitive_KeepsBotSuffix(int seed)
    {
        var rng = new Random(seed);
        var sanitizer = new Sanitizer();

        if (sanitizer.MapUsername("@Anna_S") != sanitizer.MapUsername("@anna_s"))
        {
            Fail(seed, "@Anna_S", "differs from @anna_s");
        }

        if (!sanitizer.MapUsername("MyHelperBot").EndsWith("_bot", StringComparison.Ordinal))
        {
            Fail(seed, "MyHelperBot", "bot suffix not kept");
        }

        for (var i = 0; i < 200; i++)
        {
            var name = RandomWord(rng, 5, 12, LettersAndDigits);
            var mapped = sanitizer.MapUsername("@" + name);
            var variant = ChangeCase(name, rng);

            if (sanitizer.MapUsername("@" + variant) != mapped)
            {
                Fail(seed, "@" + name, $"case variant @{variant} mapped differently");
            }

            if (!mapped.StartsWith('@') || sanitizer.MapUsername(name).StartsWith('@'))
            {
                Fail(seed, name, "'@' not kept exactly where it was in the input");
            }

            var bot = "@" + name + ChangeCase("bot", rng);
            var mappedBot = sanitizer.MapUsername(bot);
            if (!mappedBot.EndsWith("_bot", StringComparison.Ordinal))
            {
                Fail(seed, bot, $"bot suffix not kept, mapped to {mappedBot}");
            }

            if (mappedBot.Length != bot.Length)
            {
                Fail(seed, bot, $"length changed, mapped to {mappedBot}");
            }
        }
    }

    /// <summary>
    /// Strict idempotence (<c>ScrubText(ScrubText(t)) == ScrubText(t)</c>) does not hold for text with phones or
    /// mentions: <see cref="Sanitizer.MapPhone"/> and <see cref="Sanitizer.MapUsername"/> hash their input, so a
    /// pseudonym scrubbed again becomes a different pseudonym. The property is therefore checked for text without
    /// personal data (a fixed point), and for mixed text only that a second pass keeps the length.
    /// </summary>
    [Theory]
    [MemberData(nameof(Seeds))]
    public void ScrubText_Idempotent_OnItsOwnOutput(int seed)
    {
        var rng = new Random(seed);
        var sanitizer = new Sanitizer();

        for (var i = 0; i < 200; i++)
        {
            var plain = RandomText(rng, includePersonalData: false);
            var plainOnce = sanitizer.ScrubText(plain);
            Assert.False(plainOnce is null, $"seed {seed}, input {plain}: ScrubText returned null");
            if (plainOnce != plain || sanitizer.ScrubText(plainOnce) != plain)
            {
                Fail(seed, plain, "text without phones or mentions changed under ScrubText");
            }

            var text = RandomText(rng, includePersonalData: true);
            var once = sanitizer.ScrubText(text);
            Assert.False(once is null, $"seed {seed}, input {text}: ScrubText returned null");
            var twice = sanitizer.ScrubText(once);
            if (twice.Length != once.Length)
            {
                Fail(seed, text, $"second pass changed length from {once.Length} to {twice.Length}");
            }
        }
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void Sanitize_DoesNotMutateInput(int seed)
    {
        var rng = new Random(seed);
        var sanitizer = new Sanitizer();

        for (var i = 0; i < 20; i++)
        {
            var update = RandomUpdate(rng);
            var snapshot = (JsonObject)update.DeepClone();

            _ = sanitizer.Sanitize(update);

            if (!JsonNode.DeepEquals(snapshot, update))
            {
                Fail(seed, snapshot.ToJsonString(), "input changed during Sanitize");
            }
        }
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void Sanitize_NoOriginalIdentifiersRemain(int seed)
    {
        var rng = new Random(seed);
        var sanitizer = new Sanitizer();

        for (var i = 0; i < 20; i++)
        {
            var originals = new List<string>();
            var update = RandomUpdate(rng, originals);
            var json = sanitizer.Sanitize(update).ToJsonString();

            foreach (var original in originals)
            {
                if (json.Contains(original, StringComparison.Ordinal))
                {
                    Fail(seed, original, "original identifier appears in sanitised JSON");
                }
            }
        }
    }

    private static void Fail(int seed, string input, string rule) =>
        Assert.Fail($"seed {seed}, input {input}: {rule}");

    private static long RandomId(Random rng) => rng.Next(3) switch
    {
        0 => rng.NextInt64(1, 10_000_000_000),
        1 => rng.NextInt64(-999_999_999_999, 0),
        _ => SupergroupLimit - rng.NextInt64(0, 1_000_000_000_000),
    };

    private static string RandomPhone(Random rng) => rng.Next(3) switch
    {
        0 => $"+{Digits(rng, 2)} {Digits(rng, 3)} {Digits(rng, 7)}",
        1 => $"0{Digits(rng, 3)}-{Digits(rng, 7)}",
        _ => $"({Digits(rng, 3)}) {Digits(rng, 3)} {Digits(rng, 3)} {Digits(rng, 2)}",
    };

    private static string RandomText(Random rng, bool includePersonalData = true)
    {
        var parts = new string[rng.Next(1, 8)];
        for (var i = 0; i < parts.Length; i++)
        {
            parts[i] = (includePersonalData ? rng.Next(4) : 3) switch
            {
                0 => RandomPhone(rng),
                1 => "@" + RandomWord(rng, 4, 10, LowerLetters),
                _ => RandomWord(rng, 1, 7, Letters),
            };
        }

        return string.Join(' ', parts);
    }

    private static JsonObject RandomUpdate(Random rng, List<string>? originals = null)
    {
        var userId = rng.NextInt64(100_000_000, 10_000_000_000);
        var otherId = rng.NextInt64(100_000_000, 10_000_000_000);
        var isGroup = rng.Next(2) == 0;
        var chatId = isGroup ? SupergroupLimit - rng.NextInt64(0, 1_000_000_000_000) : userId;
        var firstName = RandomWord(rng, 8, 12, Letters);
        var otherName = RandomWord(rng, 8, 12, Letters);
        var username = RandomWord(rng, 8, 12, LowerLetters);

        if (originals is not null)
        {
            originals.AddRange(new[]
            {
                firstName,
                otherName,
                username,
                userId.ToString(CultureInfo.InvariantCulture),
                otherId.ToString(CultureInfo.InvariantCulture),
                Math.Abs(chatId).ToString(CultureInfo.InvariantCulture),
            });
        }

        return new JsonObject
        {
            ["update_id"] = rng.Next(1, 1_000_000),
            ["message"] = new JsonObject
            {
                ["message_id"] = rng.Next(1, 1_000_000),
                ["from"] = new JsonObject
                {
                    ["id"] = userId, ["is_bot"] = false, ["first_name"] = firstName, ["username"] = username,
                },
                ["chat"] = new JsonObject
                {
                    ["id"] = chatId,
                    ["type"] = isGroup ? "supergroup" : "private",
                    ["title"] = RandomWord(rng, 1, 7, Letters),
                },
                ["date"] = 1_700_000_000,
                ["text"] = RandomText(rng),
                ["entities"] = new JsonArray(new JsonObject { ["type"] = "mention", ["offset"] = 0, ["length"] = 5 }),
                ["contact"] = new JsonObject
                {
                    ["phone_number"] = RandomPhone(rng), ["first_name"] = otherName, ["user_id"] = otherId,
                },
                ["reply_to_message"] = new JsonObject
                {
                    ["message_id"] = 3,
                    ["from"] = new JsonObject { ["id"] = otherId, ["first_name"] = otherName },
                },
                ["photo"] = new JsonArray(new JsonObject
                {
                    ["file_id"] = RandomWord(rng, 16, 24, LettersAndDigits),
                    ["file_unique_id"] = RandomWord(rng, 12, 16, LettersAndDigits),
                    ["width"] = 320,
                }),
            },
        };
    }

    private static string RandomWord(Random rng, int minLength, int maxLength, string alphabet)
    {
        var length = rng.Next(minLength, maxLength + 1);
        return new string(Enumerable.Range(0, length).Select(_ => alphabet[rng.Next(alphabet.Length)]).ToArray());
    }

    private static string Digits(Random rng, int count) =>
        new(Enumerable.Range(0, count).Select(_ => (char)('0' + rng.Next(10))).ToArray());

    private static string ChangeCase(string text, Random rng) =>
        new(text.Select(c => rng.Next(2) == 0 ? char.ToUpperInvariant(c) : char.ToLowerInvariant(c)).ToArray());

    private static int CountDigits(string text) => text.Count(char.IsAsciiDigit);
}
