using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Harness.UI.Components.Shared;

/// <summary>One pending comment row in <see cref="PendingCommentsDock"/>. The host owns the list.</summary>
public sealed record PendingCommentView(Guid Id, string Label, string? LabelTitle, string Excerpt, string Text);

/// <summary>Result of <c>dysonTextComment.read</c>: a non-blank selection inside one comment-key element.</summary>
public sealed record TextCommentSelection(string Text, string Key, int? StartLine, int? EndLine, int Top, int Left);

/// <summary>Async JS interop for <c>wwwroot/text-comment.js</c> (2 s cap, benign failures swallowed).</summary>
public static class TextCommentJs
{
    /// <summary>Null when nothing commentable is selected, or the circuit call failed or timed out.</summary>
    public static ValueTask<TextCommentSelection?> ReadAsync(IJSRuntime js, ElementReference root) =>
        DysonCircuitJs.InvokeAsync<TextCommentSelection>(js, "dysonTextComment.read", root);

    public static async Task ClearAsync(IJSRuntime js) =>
        await DysonCircuitJs.InvokeVoidAsync(js, "dysonTextComment.clear");
}
