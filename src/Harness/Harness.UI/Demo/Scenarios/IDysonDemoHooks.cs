#if DYSON_PREVIEW
using DysonHarness;

namespace Harness.UI.Demo;

public sealed record DysonDemoStart(Guid WorkDirectoryId, Guid SessionId, Guid? PreviousWorkDirectoryId);

public sealed record DysonDemoAgent(Guid PersistenceId, int RuntimeId);

public sealed record DysonDemoQuestion(string Question, IReadOnlyList<string> Choices);

public sealed record DysonDemoVisualization(string Title, string Html, string Css, string JavaScript);

public interface IDysonDemoHooks
{
    Task<Result<DysonDemoStart, string>> StartAsync(string workDirectoryName, CancellationToken ct);

    Task<VoidResult<string>> AppendUserTurnAsync(string instruction, string assistantText, CancellationToken ct);

    Task<Result<Guid?, string>> AppendAssistantMessageAsync(string message, DysonDemoQuestion? question, CancellationToken ct);

    Task<VoidResult<string>> AnswerQuestionAsync(Guid questionId, string selectedChoice, CancellationToken ct);

    /// <summary>DisplayInfo message carrying a rendered visualization (the same payload RenderHtmlVisualization produces). Returns its id.</summary>
    Task<Result<Guid, string>> PostVisualizationAsync(string message, DysonDemoVisualization visualization, CancellationToken ct);

    /// <summary>
    /// Applies RenderA2ui <paramref name="messagesJson"/> the way the tool does (validate, then the session's surface):
    /// a new surface is a DisplayInfo bubble with <paramref name="message"/>, the same surfaceId updates it in place.
    /// </summary>
    Task<VoidResult<string>> RenderA2uiAsync(string message, string messagesJson, CancellationToken ct);

    /// <summary>Opens the latest posted visualization in the Visualizations modal, as the feed's "View visualization" button does.</summary>
    Task<VoidResult<string>> OpenVisualizationAsync(CancellationToken ct);

    Task<Result<long, string>> CreatePlanAsync(
        string title,
        string markdown,
        CancellationToken ct,
        DysonPlanStatus status = DysonPlanStatus.Draft,
        DateTime? updatedUtc = null,
        bool archived = false);

    Task<VoidResult<string>> OpenPlanAsync(long planId, CancellationToken ct);

    Task<VoidResult<string>> SetPlanStatusAsync(long planId, DysonPlanStatus status, CancellationToken ct);

    Task<Result<DysonDemoAgent, string>> AddAgentAsync(Guid? parentPersistenceId, string title, string mode, CancellationToken ct);

    /// <summary>Completed marks the agent done. Active only posts <paramref name="activity"/> as progress.</summary>
    Task<VoidResult<string>> SetAgentStatusAsync(Guid persistenceId, DysonSessionStatus status, string? activity, CancellationToken ct);

    Task<VoidResult<string>> CleanupAsync(CancellationToken ct);
}
#endif
