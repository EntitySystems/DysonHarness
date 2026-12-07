using System.Text.Json;

using DysonHarness;

namespace Harness.Tests;

/// <summary>Meta chat session-comment prompt (F40): drift guard against the shared mobile fixture.</summary>
public class DysonMetaSessionCommentsTests
{
    [Fact]
    public void FormatPrompt_matches_mobile_session_comment_fixture()
    {
        var path = Path.Combine(FindRepoRoot(), "mobile", "contract-fixtures", "v1", "session-comment-message.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var cases = doc.RootElement.GetProperty("cases").EnumerateArray().ToList();
        Assert.NotEmpty(cases);

        foreach (var c in cases)
        {
            var name = c.GetProperty("name").GetString();
            var items = c.GetProperty("comments").EnumerateArray()
                .Select(i => (
                    TurnId: Guid.Parse(i.GetProperty("turnId").GetString()!),
                    FromAgent: i.GetProperty("fromAgent").GetBoolean(),
                    Excerpt: DysonFileViewerComments.FormatExcerpt(i.GetProperty("selection").GetString()!),
                    Text: i.GetProperty("comment").GetString()!.Trim()))
                .ToList();
            var actual = DysonMetaSessionComments.FormatPrompt(Guid.Parse(c.GetProperty("sessionId").GetString()!), items);
            Assert.True(actual == c.GetProperty("message").GetString(), $"Fixture case '{name}' drifted from the C# formatter.");
        }

        Assert.Contains(cases, c =>
        {
            var turns = c.GetProperty("comments").EnumerateArray().Select(i => i.GetProperty("turnId").GetString()).ToList();
            return turns.Count >= 2 && turns.Distinct().Count() >= 2;
        });
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "mobile", "contract-fixtures")))
                return dir.FullName;
        }

        throw new InvalidOperationException("Could not locate the repository root from the test output directory.");
    }
}
