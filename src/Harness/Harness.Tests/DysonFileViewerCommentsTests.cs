using System.Text.Json;

using DysonHarness;

namespace Harness.Tests;

/// <summary>Plan comment excerpt / prompt formatting (Xunit).</summary>
public class DysonFileViewerCommentsTests
{
    [Fact]
    public void Run()
    {
        var longLine = new string('a', DysonFileViewerComments.ExcerptMaxLength + 20);
        var excerpt = DysonFileViewerComments.FormatExcerpt($"  {longLine}\nmore  ");
        if (excerpt.Length != DysonFileViewerComments.ExcerptMaxLength
            || excerpt.Contains('\n', StringComparison.Ordinal))
        {
            throw new InvalidOperationException("FormatExcerpt must trim and cap at ExcerptMaxLength.");
        }

        var prompt = DysonFileViewerComments.FormatPrompt(
            ".dyson/plans/demo.md",
            [("first block", "note one"), ("second", "note two")]);

        if (!prompt.StartsWith("# Plan comments on `.dyson/plans/demo.md`", StringComparison.Ordinal)
            || !prompt.Contains("**On:** first block", StringComparison.Ordinal)
            || !prompt.Contains("note one", StringComparison.Ordinal)
            || !prompt.Contains("---", StringComparison.Ordinal)
            || !prompt.Contains("**On:** second", StringComparison.Ordinal)
            || !prompt.Contains("note two", StringComparison.Ordinal)
            || prompt.Contains("## On:", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("FormatPrompt shape mismatch.");
        }
    }

    [Fact]
    public void FormatPrompt_metaplan_path_keeps_plan_id_and_anchors()
    {
        var prompt = DysonFileViewerComments.FormatPrompt(
            "metaplan:7/hello-world.md",
            [("the recap block", "tighten the scope")]);

        Assert.StartsWith("# Plan comments on `metaplan:7/hello-world.md`", prompt);
        Assert.Contains("**On:** the recap block", prompt, StringComparison.Ordinal);
        Assert.Contains("tighten the scope", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void FormatPrompt_non_plan_path_gets_File_comments_heading()
    {
        var prompt = DysonFileViewerComments.FormatPrompt("src/App/Program.cs", [("var x = 1;", "rename x")]);

        Assert.StartsWith("# File comments on `src/App/Program.cs`\n", prompt);
        Assert.DoesNotContain("Plan comments", prompt, StringComparison.Ordinal);
        Assert.StartsWith("# Plan comments on `.dyson/plans/p.md`", DysonFileViewerComments.FormatPrompt(".dyson/plans/p.md", [("a", "b")]));
    }

    [Fact]
    public void FormatPrompt_emits_Lines_before_On_only_when_known()
    {
        var prompt = DysonFileViewerComments.FormatPrompt(
            "a.cs",
            [("range", "c1", (int?)3, (int?)7), ("single", "c2", (int?)4, (int?)4), ("none", "c3", (int?)null, (int?)null)]);

        Assert.Contains("**Lines:** 3-7\n**On:** range", prompt, StringComparison.Ordinal);
        Assert.Contains("**Lines:** 4\n**On:** single", prompt, StringComparison.Ordinal);
        Assert.Contains("\n**On:** none", prompt, StringComparison.Ordinal);
        Assert.Equal(2, prompt.Split("**Lines:**").Length - 1);
        Assert.DoesNotContain('\r', prompt);
    }

    /// <summary>Drift guard: the mobile apps port this formatter and test against the same fixture (F39).</summary>
    [Fact]
    public void FormatPrompt_matches_mobile_plan_comment_fixture()
    {
        var path = Path.Combine(FindRepoRoot(), "mobile", "contract-fixtures", "v1", "plan-comment-message.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var cases = doc.RootElement.GetProperty("cases").EnumerateArray().ToList();
        Assert.NotEmpty(cases);

        foreach (var c in cases)
        {
            var name = c.GetProperty("name").GetString();
            var items = c.GetProperty("comments").EnumerateArray()
                .Select(i => (
                    Excerpt: DysonFileViewerComments.FormatExcerpt(i.GetProperty("selection").GetString()!),
                    Text: i.GetProperty("comment").GetString()!.Trim()))
                .ToList();
            var actual = DysonFileViewerComments.FormatPrompt(
                    DysonMetaPlanDisplayPath.Format(c.GetProperty("planId").GetInt64(), c.GetProperty("title").GetString()),
                    items)
                .ReplaceLineEndings("\n");
            Assert.True(actual == c.GetProperty("message").GetString(), $"Fixture case '{name}' drifted from the C# formatter.");
        }

        Assert.Contains(cases, c => c.GetProperty("comments").GetArrayLength() >= 2);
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
