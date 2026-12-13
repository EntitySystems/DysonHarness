using System.Security.Cryptography;
using System.Text.Json.Nodes;
using DysonHarness;

namespace Harness.Tests;

public class DysonMetaChimeTests
{
    [Fact]
    public void Applies_only_to_visible_display_info_on_meta_root()
    {
        var meta = new StubSession(DysonAgentModes.MetaAgent);

        Assert.True(DysonMetaChime.Applies(meta, Display("hello")));
        Assert.True(DysonMetaChime.Applies(meta, Display("question?", userQuestion: Question())));
        Assert.True(DysonMetaChime.Applies(meta, Display("card", surface: Surface(revision: 1, lastError: null))));

        Assert.False(DysonMetaChime.Applies(meta, Display("bad card", surface: Surface(revision: 0, lastError: "boom"))));
        Assert.False(DysonMetaChime.Applies(meta, Display("[spoken] hello")));
        Assert.False(DysonMetaChime.Applies(meta, Display(DysonVoiceMode.InputPrefix + "hello")));
        Assert.False(DysonMetaChime.Applies(meta, Display(DysonMetaChime.VoiceNoticePrefix + "switched the screen to Plans")));
        Assert.False(DysonMetaChime.Applies(meta, new DysonAgentTurn
        {
            Kind = DysonAgentTurnKind.Normal,
            Instruction = "go",
            StartedUtc = DateTime.UtcNow,
        }));

        Assert.False(DysonMetaChime.Applies(new StubSession(DysonAgentModes.Work), Display("hello")));

        var drone = new StubSession(DysonAgentModes.MetaAgentDrone);
        meta.RegisterForTest(drone);
        Assert.False(DysonMetaChime.Applies(drone, Display("hello")));

        var childMeta = new StubSession(DysonAgentModes.MetaAgent);
        meta.RegisterForTest(childMeta);
        Assert.False(DysonMetaChime.Applies(childMeta, Display("hello")));
    }

    [Fact]
    public void Hud_turn_makes_no_chime()
    {
        var meta = new StubSession(DysonAgentModes.MetaAgent);

        Assert.False(DysonMetaChime.Applies(meta, Display(DysonMetaHud.TurnText, surface: Surface(revision: 3, lastError: null))));
        Assert.False(DysonMetaChime.Applies(meta, Display(DysonMetaHud.TurnText)));
    }

    [Fact]
    public void Publisher_raises_meta_message_posted_only_for_chime_turns()
    {
        using var bus = new DysonMessageBus();
        using var publisher = new DysonSessionEventPublisher(bus);
        var posted = new List<DysonMetaMessagePostedEvent>();
        Assert.True(bus.Subscribe<DysonMetaMessagePostedEvent>(DysonBusScopes.Wildcard, posted.Add).IsSuccess);

        var meta = new StubSession(DysonAgentModes.MetaAgent);
        var metaId = Guid.NewGuid();
        meta.SetPersistenceIdForTest(metaId);
        var work = new StubSession(DysonAgentModes.Work);
        work.SetPersistenceIdForTest(Guid.NewGuid());
        using var metaAttach = Attach(publisher, meta);
        using var workAttach = Attach(publisher, work);

        var shown = meta.AppendDisplayInfoTurn("hello");
        Assert.Single(posted);
        Assert.Equal(metaId, posted[0].PersistenceId);
        Assert.Equal(shown.Id, posted[0].TurnId);

        meta.AddTurnForTest(new DysonAgentTurn
        {
            Kind = DysonAgentTurnKind.Normal,
            Instruction = "go",
            StartedUtc = DateTime.UtcNow,
        });
        work.AppendDisplayInfoTurn("hello");

        Assert.Single(posted);
    }

    [Fact]
    public void Throttle_allows_one_per_window()
    {
        var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var throttle = new DysonChimeThrottle(DysonChimeThrottle.DefaultWindow);

        Assert.True(throttle.TryEnter(t0));
        Assert.False(throttle.TryEnter(t0 + TimeSpan.FromSeconds(1)));
        Assert.True(throttle.TryEnter(t0 + TimeSpan.FromSeconds(3.1)));
        // A clock stepped backwards does not mute the chime until it catches up.
        Assert.True(throttle.TryEnter(t0 - TimeSpan.FromMinutes(10)));

        var burst = new DysonChimeThrottle(DysonChimeThrottle.DefaultWindow);
        var entered = 0;
        Parallel.For(0, 100, _ =>
        {
            if (burst.TryEnter(t0))
                Interlocked.Increment(ref entered);
        });
        Assert.Equal(1, entered);
    }

    [Fact]
    public void Notification_sound_assets_are_identical()
    {
        var root = FindRepoRoot();
        var android = Path.Combine(root, "mobile", "android", "app", "src", "main", "res", "raw", "meta_notify.mp3");
        var desktop = Path.Combine(root, "src", "Harness", "Harness.UI", "wwwroot", "sounds", "meta-notify.mp3");

        Assert.True(File.Exists(android), android);
        Assert.True(File.Exists(desktop), desktop);
        Assert.Equal(SHA256.HashData(File.ReadAllBytes(android)), SHA256.HashData(File.ReadAllBytes(desktop)));
    }

    private static DysonAgentTurn Display(
        string text,
        DysonUserQuestion? userQuestion = null,
        DysonA2uiSurface? surface = null) =>
        new()
        {
            Kind = DysonAgentTurnKind.DisplayInfo,
            AssistantText = text,
            StartedUtc = DateTime.UtcNow,
            CompletedUtc = DateTime.UtcNow,
            UserQuestion = userQuestion,
            A2uiSurface = surface,
        };

    private static DysonA2uiSurface Surface(int revision, string? lastError) =>
        new("s1", null, new Dictionary<string, JsonObject>(), new JsonObject(), revision, lastError);

    private static DysonUserQuestion Question() =>
        new(Guid.NewGuid(), "Pick one?", ["a", "b"], false, false, null);

    private static IDisposable Attach(DysonSessionEventPublisher publisher, DysonAgentSession root)
    {
        var attached = publisher.Attach(root);
        Assert.True(attached.IsSuccess, attached.IsError ? attached.Error : "");
        return attached.Value;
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

    private sealed class StubProvider : DysonAgentProvider;

    private sealed class StubSession(string mode) : DysonAgentSession(
        mode,
        new DysonAgentSessionConfig(),
        new StubProvider())
    {
        public void RegisterForTest(DysonAgentSession child) => RegisterSubagent(child);

        public void SetPersistenceIdForTest(Guid persistenceId) => SetPersistenceId(persistenceId);

        public void AddTurnForTest(DysonAgentTurn turn) => AddTurn(turn);

        public override Task<Result<DysonStartSubagentResult, string>> CreateChildAsync(
            string agentMode,
            string task,
            string? context = null,
            IReadOnlyList<DysonSessionTodoReplaceItem>? initialTodos = null,
            string? modelSlug = null,
            string? reasoningEffort = null,
            IReadOnlyList<string>? contextFiles = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<VoidResult<string>> LoadFunctionalContextAsync(
            CancellationToken cancellationToken = default)
            => Task.FromResult(VoidResult<string>.Success);

        public override Task<VoidResult<string>> PromptAsync(
            string prompt,
            CancellationToken cancellationToken = default)
            => Task.FromResult(VoidResult<string>.Success);

        public override Task<VoidResult<string>> PromptAsync(
            string prompt,
            IReadOnlyList<string> filePaths,
            CancellationToken cancellationToken = default)
            => Task.FromResult(VoidResult<string>.Success);

        public override Task<VoidResult<string>> PromptHarnessTurnAsync(
            DysonAgentTurn turn,
            CancellationToken cancellationToken = default)
            => Task.FromResult(VoidResult<string>.Success);

        public override Task<VoidResult<string>> PromptBeginBuildPlanAsync(
            string planRelativePath,
            IReadOnlyList<string>? reportBlocks = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(VoidResult<string>.Success);

        public override Task<VoidResult<string>> PromptSubagentReportProcessingAsync(
            DysonAgentInterrupt interrupt,
            string? title = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(VoidResult<string>.Success);

        public override Task<VoidResult<string>> PromptSubagentReportProcessingAsync(
            string instruction,
            CancellationToken cancellationToken = default)
            => Task.FromResult(VoidResult<string>.Success);

        public override Task<VoidResult<string>> PromptShellExitedAsync(
            DysonAgentInterrupt interrupt,
            CancellationToken cancellationToken = default)
            => Task.FromResult(VoidResult<string>.Success);

        public override Task<Result<DysonAgentSessionEvent, string>> WaitForNotifyAsync(
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
