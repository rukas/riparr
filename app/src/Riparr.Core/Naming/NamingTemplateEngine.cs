using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Riparr.Core.Naming;

/// <summary>
/// A small Sonarr/Radarr-style template engine. Substitutes <c>{Token}</c> (case-insensitive) from a
/// supplied dictionary, supports <c>{Token:00}</c> numeric zero-padding, and Radarr-style optional
/// groups — any brace group that itself contains a nested token (e.g. <c>{ - {Episode Title}}</c>)
/// renders empty when all of its inner tokens resolve empty, so a missing value never leaves a
/// dangling separator. Unknown tokens render empty. Final passes drop parentheses left empty by a
/// missing token (e.g. an unknown year in <c>Title ({Release Year})</c> → <c>Title</c>, not
/// <c>Title ()</c>) and collapse repeated whitespace.
/// </summary>
public static partial class NamingTemplateEngine
{
    public static string Render(string format, IReadOnlyDictionary<string, string?> tokens)
    {
        // Own the case-insensitivity contract rather than depending on the caller's dictionary comparer.
        var lookup = new Dictionary<string, string?>(tokens, StringComparer.OrdinalIgnoreCase);
        var (text, _) = RenderInternal(format ?? "", lookup);
        // The stock formats wrap the year in literal parens (`{Movie Title} ({Release Year})`); when the
        // year is unknown (e.g. an Amazon lookup that only found the title) the token renders empty and
        // leaves a bare "()". Drop it — same "no dangling separator" intent as the optional groups above.
        text = EmptyParens().Replace(text, "");
        return CollapseWhitespace().Replace(text, " ").Trim();
    }

    // Returns the rendered text plus whether any token inside resolved to a non-empty value
    // (used by the caller to drop an optional group whose tokens were all empty).
    private static (string Text, bool AnyNonEmpty) RenderInternal(
        string s, IReadOnlyDictionary<string, string?> tokens)
    {
        var sb = new StringBuilder();
        var anyNonEmpty = false;

        var i = 0;
        while (i < s.Length)
        {
            var c = s[i];
            if (c != '{')
            {
                sb.Append(c);
                i++;
                continue;
            }

            var end = FindMatchingBrace(s, i);
            if (end < 0)
            {
                // Unbalanced brace — treat literally.
                sb.Append(c);
                i++;
                continue;
            }

            var content = s.Substring(i + 1, end - i - 1);
            if (content.Contains('{'))
            {
                // Optional group: render recursively, emit only if something inside resolved.
                var (inner, innerNonEmpty) = RenderInternal(content, tokens);
                if (innerNonEmpty)
                {
                    sb.Append(inner);
                    anyNonEmpty = true;
                }
            }
            else
            {
                var value = ResolveToken(content, tokens);
                if (!string.IsNullOrEmpty(value))
                {
                    sb.Append(value);
                    anyNonEmpty = true;
                }
            }

            i = end + 1;
        }

        return (sb.ToString(), anyNonEmpty);
    }

    private static string ResolveToken(string content, IReadOnlyDictionary<string, string?> tokens)
    {
        var colon = content.IndexOf(':');
        var name = (colon < 0 ? content : content[..colon]).Trim();
        var format = colon < 0 ? null : content[(colon + 1)..].Trim();

        if (!tokens.TryGetValue(name, out var value) || string.IsNullOrEmpty(value))
            return "";

        if (!string.IsNullOrEmpty(format) && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
            return n.ToString(format, CultureInfo.InvariantCulture);

        return value;
    }

    // Index of the '}' matching the '{' at <paramref name="open"/>, honouring nesting; -1 if none.
    private static int FindMatchingBrace(string s, int open)
    {
        var depth = 0;
        for (var i = open; i < s.Length; i++)
        {
            if (s[i] == '{') depth++;
            else if (s[i] == '}' && --depth == 0) return i;
        }
        return -1;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex CollapseWhitespace();

    // A parenthesised group left empty (optionally with whitespace) once its token resolved to nothing.
    [GeneratedRegex(@"\(\s*\)")]
    private static partial Regex EmptyParens();
}
