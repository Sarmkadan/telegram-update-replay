using System.Globalization;

namespace TgReplay;

/// <summary>
/// Minimal parser for <c>command positional... --flag value --switch</c> command lines.
/// </summary>
internal sealed class CliArguments
{
    private readonly Dictionary<string, List<string>> _options = new(StringComparer.Ordinal);
    private readonly HashSet<string> _switches;

    /// <summary>
    /// Option names each command reads, without leading dashes; includes switches and <c>help</c>.
    /// Commands missing from this table are not checked for unknown options.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, string[]> KnownOptions = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["record"] = ["listen", "forward", "out", "api-upstream", "help"],
        ["sanitize"] = ["salt", "salt-file", "keep-id", "no-text-scrub", "help"],
        ["run"] =
        [
            "webhook", "expect", "save", "api-port", "token", "speed", "max-gap", "settle", "secret-token", "ignore",
            "unordered", "overwrite-expected", "chaos-duplicate", "chaos-reorder", "chaos-429", "retry-after", "seed", "help",
        ],
    };

    private CliArguments(HashSet<string> switches)
    {
        _switches = switches;
    }

    public string? Command { get; private set; }

    public List<string> Positionals { get; } = [];

    public static CliArguments Parse(IReadOnlyList<string> args, params string[] switches)
    {
        var result = new CliArguments(new HashSet<string>(switches, StringComparer.Ordinal));
        if (args.Any(arg => arg is "-h" or "--help"))
        {
            result.Command = "help";
            return result;
        }

        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                var name = arg[2..];
                string value;
                var eq = name.IndexOf('=', StringComparison.Ordinal);
                if (eq >= 0)
                {
                    value = name[(eq + 1)..];
                    name = name[..eq];
                }
                else if (result._switches.Contains(name))
                {
                    value = "true";
                }
                else if (i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    value = args[++i];
                }
                else
                {
                    throw new UsageException($"Option --{name} needs a value.");
                }

                if (!result._options.TryGetValue(name, out var list))
                {
                    list = [];
                    result._options[name] = list;
                }

                list.Add(value);
            }
            else if (arg.Length > 1 && arg[0] == '-' && char.IsLetter(arg[1]))
            {
                throw new UsageException($"Unknown option {arg}.");
            }
            else if (result.Command is null)
            {
                result.Command = arg;
            }
            else
            {
                result.Positionals.Add(arg);
            }
        }

        if (result.Command is { } command && KnownOptions.TryGetValue(command, out var known))
        {
            foreach (var name in result._options.Keys)
            {
                if (!known.Contains(name, StringComparer.Ordinal))
                {
                    throw new UsageException($"Unknown option --{name} for '{command}'.{SuggestionFor(name, known)}");
                }
            }
        }

        return result;
    }

    private static string SuggestionFor(string name, string[] known)
    {
        var best = known
            .Select(candidate => (Name: candidate, Distance: EditDistance(name, candidate)))
            .Where(candidate => candidate.Distance <= 2)
            .OrderBy(candidate => candidate.Distance)
            .FirstOrDefault();
        return best.Name is null ? string.Empty : $" Did you mean --{best.Name}?";
    }

    private static int EditDistance(string a, string b)
    {
        var previous = Enumerable.Range(0, b.Length + 1).ToArray();
        var current = new int[b.Length + 1];
        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return previous[b.Length];
    }

    public bool Has(string name) => _options.ContainsKey(name);

    public string? Get(string name) => _options.TryGetValue(name, out var list) ? list[^1] : null;

    public IReadOnlyList<string> GetAll(string name) => _options.TryGetValue(name, out var list) ? list : [];

    public string Require(string name) => Get(name) ?? throw new UsageException($"Missing required option --{name}.");

    public double GetDouble(string name, double fallback)
    {
        var text = Get(name);
        if (text is null)
        {
            return fallback;
        }

        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
        {
            throw new UsageException($"Option --{name} expects a number, got '{text}'.");
        }

        return double.IsFinite(value)
            ? value
            : throw new UsageException($"Option --{name} expects a finite number, got '{text}'.");
    }

    public int GetInt(string name, int fallback)
    {
        var text = Get(name);
        if (text is null)
        {
            return fallback;
        }

        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new UsageException($"Option --{name} expects an integer, got '{text}'.");
    }

    public bool GetSwitch(string name) => Get(name) is "true" or "1" or "yes";

    /// <summary>Parses <c>:8443</c>, <c>8443</c> or <c>0.0.0.0:8443</c> into a Kestrel URL.</summary>
    public static string ParseListen(string value)
    {
        var host = "localhost";
        var portText = value;
        var colon = value.LastIndexOf(':');
        if (colon >= 0)
        {
            host = colon == 0 ? "localhost" : value[..colon];
            portText = value[(colon + 1)..];
        }

        if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
        {
            throw new UsageException($"Invalid listen address '{value}'.");
        }

        return "http://" + (host == "0.0.0.0" ? "*" : host) + ":" + port.ToString(CultureInfo.InvariantCulture);
    }
}

/// <summary>Raised for invalid command lines; mapped to exit code 2.</summary>
internal sealed class UsageException(string message) : Exception(message);
