using DysonHarness;
using Harness.UI.Markdown;

namespace Harness.UI.UiHost;

/// <summary>Host state for the chat-preserving file viewer overlay.</summary>
public sealed class DysonFileViewerState
{
    public required string RelativePath { get; init; }
    public required string Title { get; init; }
    public required string Content { get; init; }
    public required bool IsMarkdown { get; init; }

    /// <summary>When true, <see cref="PdfPreviewUrl"/> is the iframe src for a browser PDF view.</summary>
    public bool IsPdf { get; init; }

    /// <summary>Relative URL under <see cref="DysonFilePreviewStore.RoutePrefix"/>, or null when not a PDF preview.</summary>
    public string? PdfPreviewUrl { get; init; }

    /// <summary>Preview store token to revoke on close; null when not a PDF preview.</summary>
    public string? PdfPreviewId { get; init; }

    /// <summary>When true, <see cref="ImagePreviewUrl"/> is the <c>img</c> src for a browser image view.</summary>
    public bool IsImage { get; init; }

    /// <summary>Relative URL under <see cref="DysonFilePreviewStore.RoutePrefix"/>, or null when not an image preview.</summary>
    public string? ImagePreviewUrl { get; init; }

    /// <summary>Preview store token to revoke on close; null when not an image preview.</summary>
    public string? ImagePreviewId { get; init; }

    /// <summary>When true, <see cref="AudioPreviewUrl"/> is the <c>audio</c> src for the custom audio player.</summary>
    public bool IsAudio { get; init; }

    /// <summary>When true, <see cref="AudioPreviewUrl"/> is the <c>video</c> src (same player, video element shown).</summary>
    public bool IsVideo { get; init; }

    /// <summary>Audio or video media preview: relative URL under <see cref="DysonFilePreviewStore.RoutePrefix"/> (on-disk, range-enabled), or null.</summary>
    public string? AudioPreviewUrl { get; init; }

    /// <summary>Preview store token to revoke on close; null when not an audio or video media preview.</summary>
    public string? AudioPreviewId { get; init; }

    /// <summary>When true, the overlay renders <see cref="ZipEntries"/> as a folder listing.</summary>
    public bool IsZip { get; init; }

    /// <summary>Every file entry of the archive (flat, '/'-separated); empty when not a zip or unreadable.</summary>
    public IReadOnlyList<DysonZipEntry> ZipEntries { get; init; } = [];

    /// <summary>Work root the archive was opened under (so "Back" can reopen it); null when not a zip.</summary>
    public string? ZipWorkRoot { get; init; }

    /// <summary>Folder the zip listing opens at ("" = archive root; "Back" from an entry restores its folder).</summary>
    public string ZipFolder { get; init; } = "";

    /// <summary>True while the host is preparing in-memory content off the circuit.</summary>
    public bool IsLoading { get; init; }

    /// <summary>When true, <see cref="TextPreviewUrl"/> is the iframe src for a <c>text/plain</c> preview-store body.</summary>
    public bool IsTextPreview { get; init; }

    /// <summary>Relative URL under <see cref="DysonFilePreviewStore.RoutePrefix"/>, or null when not a text preview.</summary>
    public string? TextPreviewUrl { get; init; }

    /// <summary>Preview store token to revoke on close; null when not a text preview.</summary>
    public string? TextPreviewId { get; init; }

    public string? AbsolutePath { get; init; }

    /// <summary>True when the overlay may show "Open in default editor" (resolved path; no render-time File.Exists).</summary>
    public bool CanOpenInDefaultEditor { get; init; }

    /// <summary>Precomputed markdown blocks (Html + Source). Empty when not markdown or on error.</summary>
    public IReadOnlyList<DysonFileViewerMarkdownBlock> MarkdownBlocks { get; init; } = [];

    public string? Error { get; init; }

    /// <summary>Ordered footer CTAs (stable button order). Empty when none.</summary>
    public IReadOnlyList<DysonFileViewerAction> Actions { get; init; } = [];

    /// <summary>
    /// Git hunk annotations for a workspace text file. Empty when Git metadata is
    /// unavailable or the viewer is not a workspace text file.
    /// </summary>
    public IReadOnlyList<DysonGitDiffAnnotation> GitDiffAnnotations { get; init; } = [];

    public static bool IsPdfPath(string path) =>
        path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when bytes look like a PDF (%PDF magic), used when extension is absent.</summary>
    public static bool LooksLikePdf(ReadOnlySpan<byte> head) =>
        head.Length >= 5
        && head[0] == (byte)'%'
        && head[1] == (byte)'P'
        && head[2] == (byte)'D'
        && head[3] == (byte)'F'
        && head[4] == (byte)'-';
}
