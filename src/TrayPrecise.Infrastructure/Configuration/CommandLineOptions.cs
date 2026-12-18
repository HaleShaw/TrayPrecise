using System.Reflection;

namespace TrayPrecise.Infrastructure.Configuration;

/// <summary>Parses single-hyphen options and accepts legacy double-hyphen spellings.</summary>
public sealed class CommandLineOptions
{
    private readonly Dictionary<string, string?> _options = new(StringComparer.OrdinalIgnoreCase);

    public CommandLineOptions(IEnumerable<string> args)
    {
        foreach (var arg in args)
        {
            if (arg == "/?")
            {
                _options.TryAdd("help", null);
                continue;
            }

            if (!arg.StartsWith('-')) continue;
            var option = arg[(arg.StartsWith("--", StringComparison.Ordinal) ? 2 : 1)..];
            if (option.Length == 0 || option.StartsWith('-')) continue;
            var separator = option.IndexOf('=');
            if (separator < 0) _options.TryAdd(option, null);
            else _options.TryAdd(option[..separator], option[(separator + 1)..]);
        }
    }

    public bool Has(string name) => _options.TryGetValue(name, out var value) && value is null;
    public string? Value(string name) => _options.GetValueOrDefault(name);
    public bool HelpRequested => Has("help") || Has("h");
    public bool VersionRequested => Has("version") || Has("v");

    public static string VersionOf(Assembly assembly)
        => assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString(3) ?? "";
}
