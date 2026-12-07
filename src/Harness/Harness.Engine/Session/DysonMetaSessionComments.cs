using System.Text;

namespace DysonHarness;

/// <summary>
/// Formats Meta chat comments (one quoted bubble per item, each with its turn id) into one Normal-turn prompt.
/// Canonical format for desktop and mobile (fixture <c>session-comment-message.json</c>, F40). LF line endings.
/// </summary>
public static class DysonMetaSessionComments
{
    public const string Note =
        "Each comment quotes a message from this Meta chat. Turn is that message's turn id: for the user's messages " +
        "it matches a [turnId=…] header in your history; for your own posts it matches the turnId returned by the tool call that posted it.";

    /// <param name="sessionId">Meta root session id.</param>
    /// <param name="comments">Items in the order added; <c>Excerpt</c> already passed through <see cref="DysonFileViewerComments.FormatExcerpt"/>, <c>Text</c> trimmed.</param>
    public static string FormatPrompt(
        Guid sessionId,
        IEnumerable<(Guid TurnId, bool FromAgent, string Excerpt, string Text)> comments)
    {
        var sb = new StringBuilder();
        sb.Append("# Session comments on `metasession:").Append(sessionId.ToString("D")).Append("`\n");
        sb.Append('\n').Append(Note).Append('\n');

        var first = true;
        foreach (var (turnId, fromAgent, excerpt, text) in comments)
        {
            if (!first)
                sb.Append("\n---\n");

            first = false;
            sb.Append('\n').Append("**Turn:** `").Append(turnId.ToString("D")).Append("` · ")
                .Append(fromAgent ? "Meta Agent" : "user").Append('\n');
            sb.Append('\n').Append("**On:** ").Append(excerpt).Append('\n');
            sb.Append('\n').Append(text).Append('\n');
        }

        return sb.ToString();
    }
}
