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

    /// <summary>Arms the JS watcher after a non-null read: it calls <c>SelectionGone</c> on <paramref name="owner"/> once when the selection is lost or Esc is pressed.</summary>
    public static async Task WatchAsync<T>(IJSRuntime js, ElementReference root, DotNetObjectReference<T> owner)
        where T : class =>
        await DysonCircuitJs.InvokeVoidAsync(js, "dysonTextComment.watch", root, owner);

    public static async Task UnwatchAsync(IJSRuntime js, ElementReference root) =>
        await DysonCircuitJs.InvokeVoidAsync(js, "dysonTextComment.unwatch", root);
}
