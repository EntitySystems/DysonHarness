namespace DysonHarness;

/// <summary>Pending questions of one Meta root for the desktop Questions list: local (this PC) or a paired PC over the hub.</summary>
public interface IDysonPendingQuestionSource : IDisposable
{
    /// <summary>Host PC name for cards that can only be answered there; null for the local source.</summary>
    string? HostName { get; }

    /// <summary>False on a remote source: SecureData rows are read-only and no secret value is ever sent.</summary>
    bool CanAnswerSecureData { get; }

    /// <summary>Raised on any thread when the list may have changed.</summary>
    event Action? Changed;

    /// <summary>Oldest first.</summary>
    Task<Result<IReadOnlyList<DysonPendingUserQuestion>, string>> ListAsync(CancellationToken ct = default);

    Task<VoidResult<string>> AnswerAsync(
        Guid questionGuid, IReadOnlyList<string> selected, string? customText, CancellationToken ct = default);

    /// <summary>
    /// Question: drops the pending row (the chat card stays). SecureData: cancels the request (local only; remote returns
    /// <see cref="DysonRemoteSessionFacade.SecureDataHostOnlyError"/>).
    /// </summary>
    Task<VoidResult<string>> DismissAsync(DysonPendingUserQuestion row, CancellationToken ct = default);
}
