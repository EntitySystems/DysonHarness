using System.Text;

namespace DysonHarness;

/// <summary>
/// Formats file-viewer comments (any file, optional line range) into one Normal-turn prompt.
/// Plan files (<c>metaplan:</c> and <c>.dyson/plans/</c>) get the "Plan comments" heading; every other file gets "File comments".
/// Output uses LF line endings. The mobile plan viewer ports this format (fixture <c>plan-comment-message.json</c>, F39).
/// </summary>
public static class DysonFileViewerComments
{
    public const int ExcerptMaxLength = 120;

    public static string FormatExcerpt(string blockOrLine)
    {
        var trimmed = blockOrLine.Trim().Replace("\r\n", "\n").Replace('\n', ' ');
        if (trimmed.Length <= ExcerptMaxLength)
            return trimmed;
        return trimmed[..ExcerptMaxLength];
    }

    public static string FormatPrompt(string relativePath, IEnumerable<(string Excerpt, string Text)> comments) =>
        FormatPrompt(relativePath, comments.Select(c => (c.Excerpt, c.Text, (int?)null, (int?)null)));

    public static string FormatPrompt(
        string relativePath,
        IEnumerable<(string Excerpt, string Text, int? StartLine, int? EndLine)> comments)
    {
        var sb = new StringBuilder();
        var isMetaPlan = DysonMetaPlanDisplayPath.TryParse(relativePath, out var planId);
        var isPlan = isMetaPlan
                     || relativePath.Replace('\\', '/').StartsWith(".dyson/plans/", StringComparison.OrdinalIgnoreCase);
        sb.Append(isPlan ? "# Plan comments on `" : "# File comments on `").Append(relativePath).Append("`\n");
        if (isMetaPlan)
        {
            sb.Append('\n').Append("Plan ").Append(planId)
                .Append(" can be edited in place with EditMetaPlan (ReadMetaPlan first for the exact text). " +
                        "Apply small fixes yourself; relay substantive revisions to the authoring drone. Do not ask for a new plan.\n");
        }

        var first = true;
        foreach (var (excerpt, text, startLine, endLine) in comments)
        {
            if (!first)
                sb.Append("\n---\n");

            first = false;
            sb.Append('\n');
            if (startLine is { } a)
            {
                var b = endLine ?? a;
                sb.Append("**Lines:** ").Append(a);
                if (b != a)
                    sb.Append('-').Append(b);
                sb.Append('\n');
            }

            sb.Append("**On:** ").Append(excerpt).Append('\n');
            sb.Append('\n');
            sb.Append(text).Append('\n');
        }

        return sb.ToString();
    }
}
