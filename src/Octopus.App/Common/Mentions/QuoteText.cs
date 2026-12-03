namespace Octopus.App.Common.Mentions;

/// <summary>
/// Turns text selected in a conversation into a Markdown quote block (<c>&gt; line</c>) that goes out ahead of the prompt.
/// </summary>
public static class QuoteText
{
    /// <summary>Longest selection quoted whole; more is cut and ends with <see cref="Ellipsis"/>.</summary>
    public const int MaxChars = 4000;

    public const string Ellipsis = "…";

    /// <summary>
    /// The quote block for <paramref name="selection"/>: every line behind <c>&gt; </c> (empty lines behind a bare
    /// <c>&gt;</c>, so the block stays one quote and code fences and lists inside it keep their shape). Empty for a
    /// blank selection.
    /// </summary>
    public static string Format(string? selection, int maxChars = MaxChars)
    {
        if (string.IsNullOrWhiteSpace(selection)) return "";
        var text = selection.Replace("\r\n", "\n").Replace('\r', '\n').Trim('\n');
        if (text.Length == 0) return "";

        var truncated = text.Length > maxChars;
        if (truncated) text = text[..maxChars].TrimEnd();

        var lines = text.Split('\n');
        var quoted = lines.Select(static line => line.Length == 0 ? ">" : "> " + line.TrimEnd());
        var block = string.Join('\n', quoted);
        return truncated ? block + "\n> " + Ellipsis : block;
    }

    /// <summary>
    /// The prompt that goes out for a draft with staged quotes: each quote as a Markdown quote block, an empty line
    /// between them, then <paramref name="text"/> underneath. Without quotes, <paramref name="text"/> unchanged.
    /// </summary>
    public static string Compose(IEnumerable<string> quotes, string text)
    {
        var blocks = quotes.Select(static q => Format(q)).Where(static b => b.Length > 0).ToList();
        if (blocks.Count == 0) return text;
        var head = string.Join("\n\n", blocks);
        return text.Length == 0 ? head : head + "\n\n" + text;
    }

    /// <summary>One-line preview of a quote for a chip: whitespace collapsed, cut to <paramref name="maxChars"/>.</summary>
    public static string Preview(string quote, int maxChars = 200)
    {
        var sb = new System.Text.StringBuilder(Math.Min(quote.Length, maxChars + 1));
        var space = false;
        foreach (var c in quote)
        {
            if (char.IsWhiteSpace(c)) { space = sb.Length > 0; continue; }
            if (space) { sb.Append(' '); space = false; }
            sb.Append(c);
            if (sb.Length >= maxChars) return sb.ToString() + Ellipsis;
        }
        return sb.ToString();
    }
}
