namespace ArcadeSkills.PrDocsCheck;

public static class CliArgs
{
    public static (Dictionary<string, string> Options, HashSet<string> Flags) Parse(
        string[] args,
        IReadOnlySet<string>? flagNames = null)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        var flags = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (!token.StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"Unexpected positional argument: {token}");

            var eq = token.IndexOf('=', StringComparison.Ordinal);
            if (eq != -1)
            {
                var name = token[..eq];
                var value = token[(eq + 1)..];
                options[name] = value;
                continue;
            }

            if (flagNames is not null && flagNames.Contains(token))
            {
                flags.Add(token);
                continue;
            }

            if (i + 1 >= args.Length)
                throw new ArgumentException($"Missing value for option {token}.");
            options[token] = args[++i];
        }

        return (options, flags);
    }

    public static string Require(Dictionary<string, string> options, string name)
        => options.TryGetValue(name, out var value)
            ? value
            : throw new ArgumentException($"Missing required option {name}.");

    public static string? Optional(Dictionary<string, string> options, string name, string? defaultValue = null)
        => options.TryGetValue(name, out var value) ? value : defaultValue;
}
