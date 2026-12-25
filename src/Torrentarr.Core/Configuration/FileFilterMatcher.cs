using System.Text.RegularExpressions;

namespace Torrentarr.Core.Configuration;

/// <summary>Compiled local file-filter policy. A failed pattern evaluation is not evidence that a file is allowed or excluded.</summary>
public sealed class FileFilterMatcher
{
    public sealed class PatternException(string message) : IOException(message);

    private sealed record Pattern(string Value, Regex? Expression, string Field, int Position)
    {
        public bool Matches(string input)
        {
            try { return Expression?.IsMatch(input) == true; }
            catch (RegexMatchTimeoutException)
            { throw new PatternException($"{Field} pattern #{Position} exceeded its evaluation time limit."); }
        }
    }

    private readonly Pattern[] _folders;
    private readonly Pattern[] _filenames;
    private readonly Pattern[] _extensions;

    public FileFilterMatcher(TorrentConfig cfg) : this(cfg, cfg.CaseSensitiveMatches ? RegexOptions.None : RegexOptions.IgnoreCase) { }

    public FileFilterMatcher(TorrentConfig cfg, RegexOptions regexOptions)
    {
        _folders = Compile(cfg.FolderExclusionRegex, nameof(TorrentConfig.FolderExclusionRegex), regexOptions);
        _filenames = Compile(cfg.FileNameExclusionRegex, nameof(TorrentConfig.FileNameExclusionRegex), regexOptions);
        _extensions = Compile(cfg.FileExtensionAllowlist, nameof(TorrentConfig.FileExtensionAllowlist), RegexOptions.IgnoreCase, extension: true);
    }

    private static Pattern[] Compile(IReadOnlyCollection<string>? values, string field, RegexOptions options, bool extension = false)
    {
        if (values == null) throw new PatternException($"{field} must be a list of patterns.");
        if (extension && values.Count > 0 && values.All(string.IsNullOrWhiteSpace))
            throw new PatternException($"{field} cannot contain only blank entries; use an empty list to allow all extensions.");
        var rules = new List<Pattern>();
        var index = 0;
        foreach (var value in values)
        {
            index++;
            if (extension && string.IsNullOrWhiteSpace(value)) continue;
            if (value == null) throw new PatternException($"{field} pattern #{index} is invalid.");
            Regex? expression;
            try
            {
                expression = new Regex(extension ? "^(?:" + value + ")$" : value,
                    options, TimeSpan.FromMilliseconds(extension ? 100 : 25));
            }
            catch (ArgumentException) when (extension && IsLiteralExtension(value))
            {
                // A plain extension such as c++ is a literal even when it cannot be compiled as a regex.
                expression = null;
            }
            catch (ArgumentException)
            { throw new PatternException($"{field} pattern #{index} is invalid."); }
            rules.Add(new(value, expression, field, index));
        }
        return rules.ToArray();
    }

    private static bool IsLiteralExtension(string value)
    {
        var name = value.StartsWith('.') ? value[1..] : value;
        return name.Any(char.IsLetterOrDigit) && name.All(c => char.IsLetterOrDigit(c) || c is '!' or '_' or '-' or '+');
    }

    private static bool MatchesExtension(string filePath, Pattern[] rules)
    {
        if (rules.Length == 0) return true;
        var extension = Path.GetExtension(filePath);
        var matched = false;
        foreach (var rule in rules)
        {
            // Evaluate every configured rule, even if a different literal or regex already matched.
            var regexMatch = rule.Matches(extension);
            matched |= regexMatch || string.Equals(rule.Value, extension, StringComparison.OrdinalIgnoreCase)
                || string.Equals(rule.Value.StartsWith('.') ? rule.Value : "." + rule.Value, extension, StringComparison.OrdinalIgnoreCase);
        }
        return matched;
    }

    public static Func<string, bool> ExtensionAllowlistMatcher(IReadOnlyCollection<string> allowlist)
    {
        var rules = Compile(allowlist, nameof(TorrentConfig.FileExtensionAllowlist), RegexOptions.IgnoreCase, extension: true);
        return path => MatchesExtension(path, rules);
    }

    public static string? LocalReason(string filePath, TorrentConfig cfg, RegexOptions regexOptions)
        => new FileFilterMatcher(cfg, regexOptions).LocalReason(filePath);

    public string? LocalReason(string filePath)
    {
        var parts = filePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return "Path has no filename.";
        var fileName = parts[^1];
        // The first component is the torrent title, not an internal exclusion folder.
        var folders = parts.Skip(1).Take(Math.Max(0, parts.Length - 2));
        string? reason = null;
        foreach (var folder in folders)
            foreach (var pattern in _folders)
                if (pattern.Matches(folder)) reason ??= $"Folder '{folder}' matched exclusion regex '{pattern.Value}'.";
        foreach (var pattern in _filenames)
            if (pattern.Matches(fileName)) reason ??= $"Filename matched exclusion regex '{pattern.Value}'.";
        if (!MatchesExtension(fileName, _extensions)) reason ??= $"Extension '{Path.GetExtension(fileName)}' is not allowed.";
        return reason;
    }
}
