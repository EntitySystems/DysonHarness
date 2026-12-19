using System.Text;
using System.Text.Json;
using DysonHarness;

namespace Harness.Tests;

/// <summary>
/// Long composer pastes (over <see cref="DysonComposerUploads.MaxInlinePasteChars"/>) become a
/// <c>pasted-text-*.txt</c> composer upload instead of textarea text.
/// </summary>
public class DysonComposerLongPasteTests
{
    [Fact]
    public void Threshold_is_the_existing_prompt_cap_and_reaches_theme_js()
    {
        Assert.Equal(DysonRemoteSessionFacade.MaxPromptLength, DysonComposerUploads.MaxInlinePasteChars);

        // theme.js reads exactly these two property names from the third attachFileCapture argument.
        var json = JsonSerializer.Serialize(DysonComposerUploads.PasteCaptureOptions);
        Assert.Equal(
            $$"""{"maxPasteChars":{{DysonComposerUploads.MaxInlinePasteChars}},"maxPasteBytes":{{DysonComposerUploads.MaxInlinePasteBytes}},"pasteFileName":"{{DysonComposerUploads.PastedTextMarkerName}}"}""",
            json);
    }

    [Fact]
    public void Theme_js_self_checks_use_the_same_cap()
    {
        // The paste decision runs in the browser (it must preventDefault synchronously); theme.js
        // console.asserts the boundary at load. Keep those asserts on the C# cap.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "src", "Harness", "Harness.UI", "wwwroot", "theme.js")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var js = File.ReadAllText(Path.Combine(dir!.FullName, "src", "Harness", "Harness.UI", "wwwroot", "theme.js"));
        var max = DysonComposerUploads.MaxInlinePasteChars;
        Assert.Contains($"pasteOverflows(0, 0, {max}, {max})", js, StringComparison.Ordinal);
        Assert.Contains($"pasteOverflows(0, 0, {max + 1}, {max})", js, StringComparison.Ordinal);
        Assert.Contains("return max > 0 && boxLength - selectedLength + pasteLength > max;", js, StringComparison.Ordinal);
        Assert.Contains($"pasteOverflowsBytes(\"\\u65e5\".repeat(11000), {DysonComposerUploads.MaxInlinePasteBytes})", js, StringComparison.Ordinal);
        // The byte cap must stay under the 32 KB Blazor hub message limit.
        Assert.True(DysonComposerUploads.MaxInlinePasteBytes < 32 * 1024);
    }

    [Fact]
    public void Marker_and_file_name()
    {
        Assert.True(DysonComposerUploads.IsPastedTextMarker("__dyson-long-paste__.txt"));
        Assert.False(DysonComposerUploads.IsPastedTextMarker("pasted-text.txt"));
        Assert.False(DysonComposerUploads.IsPastedTextMarker("notes.txt"));
        Assert.False(DysonComposerUploads.IsPastedTextMarker(null));

        var name = DysonComposerUploads.PastedTextFileName(new DateTime(2026, 12, 19, 7, 5, 9));
        Assert.Equal("pasted-text-20261219-070509.txt", name);
        Assert.Equal(name, DysonComposerUploads.SanitizeFileName(name));
        Assert.Equal("Long paste saved as " + name, DysonComposerUploads.PastedTextSavedNote(name));
        Assert.Contains("clipboard", DysonComposerUploads.PastedTextSaveFailed("disk full"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pasted_text_is_written_as_utf8_unchanged_and_same_second_pastes_do_not_collide()
    {
        var root = Path.Combine(Path.GetTempPath(), "dyson-paste-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var fs = await DysonWorkspaceTestFs.CreateLocalAsync(root);
            // Mixed line endings, non-ASCII and an astral char: the browser Blob is UTF-8 without BOM.
            var text = string.Concat(Enumerable.Repeat("line ü 日本 😀\r\nnext\n", 2_000));
            var bytes = Encoding.UTF8.GetBytes(text);
            var name = DysonComposerUploads.PastedTextFileName(new DateTime(2026, 12, 19, 7, 5, 9));

            var first = await DysonComposerUploads.WriteAsync(fs, name, bytes);
            var second = await DysonComposerUploads.WriteAsync(fs, name, bytes);
            Assert.False(first.IsError, first.Error);
            Assert.False(second.IsError, second.Error);
            Assert.Equal(".dyson/composer-uploads/pasted-text-20261219-070509.txt", first.Value);
            Assert.Equal(".dyson/composer-uploads/pasted-text-20261219-070509-1.txt", second.Value);

            var onDisk = await File.ReadAllBytesAsync(Path.Combine(root, first.Value));
            Assert.Equal(bytes, onDisk);
            Assert.Equal(text, Encoding.UTF8.GetString(onDisk));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best-effort */ }
        }
    }
}
