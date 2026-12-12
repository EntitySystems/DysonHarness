using DysonHarness;
using ImageMagick;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Harness.Tests;

/// <summary>Share to Dyson: SendPromptWithUploads (files, images, atomic id check, worktree guard) and the C23 storage step.</summary>
public class DysonRemoteSessionFacadeShareTests
{
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly ServiceProvider _services;
        private readonly string _stagingRoot = Path.Combine(Path.GetTempPath(), "dyson-share-staging-" + Guid.NewGuid().ToString("N"));
        private readonly Dictionary<Guid, DysonAgentSession> _sessions = [];

        public DysonRemoteSessionFacade Facade { get; }
        public DysonRemoteUploadStaging Staging { get; }
        public DysonSessionRuntimeRegistry Registry { get; }
        public IDysonSessionRepository Sessions { get; }
        public Guid DeviceId { get; } = Guid.NewGuid();
        public string WorkRoot { get; private set; } = "";
        public Guid SessionId { get; private set; }
        public StubSession Session { get; private set; } = null!;

        private Fixture()
        {
            var accessor = DysonTempDb.OpenMemoryAccessor(out _connection);
            var services = new ServiceCollection();
            services.AddScoped<IDysonSessionRepository>(_ => DysonTempDb.Sessions(accessor));
            services.AddScoped<IDysonWorkDirectoryRepository>(_ => DysonTempDb.WorkDirectories(accessor));
            services.AddScoped<IDysonSubjectSettingsRepository>(_ => DysonTempDb.Settings(accessor));
            _services = services.BuildServiceProvider();
            Sessions = DysonTempDb.Sessions(accessor);
            Registry = new DysonSessionRuntimeRegistry(new ScopeFactory(this));
            Staging = new DysonRemoteUploadStaging(_stagingRoot, null);
            Facade = new DysonRemoteSessionFacade(_services.GetRequiredService<IServiceScopeFactory>(), Registry, null, Staging);
            Accessor = accessor;
        }

        private DysonDbAccessor Accessor { get; }

        public static async Task<Fixture> StartAsync(string mode, bool worktreePending = false)
        {
            var f = new Fixture();
            var wd = await DysonMetaAgentRootsTests.NewWorkDirectoryAsync(f.Accessor);
            f.WorkRoot = (await DysonTempDb.WorkDirectories(f.Accessor).GetAsync(wd)).Value.AbsolutePath;
            var created = await f.Sessions.CreateSessionAsync(new DysonSessionCreateRequest
            {
                RuntimeId = 0,
                AgentMode = mode,
                Title = "root",
                SystemPromptSnapshot = "root",
                WorkDirectoryId = wd,
            });
            Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
            f.SessionId = created.Value;
            f.Session = new StubSession(mode, f.Sessions, f.SessionId) { WorktreeEnabled = worktreePending };
            f._sessions[f.SessionId] = f.Session;
            return f;
        }

        public async Task<DysonRemoteUploadStaging> StageAsync(string name, byte[] bytes, Action<StagedUpload>? onStaged = null)
        {
            var staged = await Staging.StageAsync(DeviceId, name, new MemoryStream(bytes), bytes.Length);
            Assert.True(staged.IsSuccess, staged.IsError ? staged.Error : null);
            Last = staged.Value;
            onStaged?.Invoke(staged.Value);
            return Staging;
        }

        public StagedUpload Last { get; private set; } = null!;

        public async ValueTask DisposeAsync()
        {
            await Registry.DisposeAsync();
            await _services.DisposeAsync();
            _connection.Dispose();
            foreach (var dir in new[] { _stagingRoot, WorkRoot })
            {
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
        }

        private sealed class ScopeFactory(Fixture owner) : IDysonSessionRuntimeScopeFactory
        {
            public Task<Result<RuntimeScopeLease, string>> CreateAsync(string subjectId, CancellationToken cancellationToken = default)
            {
                var runtime = new DysonSessionRuntime(
                    new DysonTempDb.MutableSubjectContext(subjectId),
                    owner.Sessions,
                    new Loader(owner),
                    new DysonSessionEventPublisher(new DysonMessageBus()));
                return Task.FromResult(Result<RuntimeScopeLease, string>.AsValue(new RuntimeScopeLease(subjectId, runtime)));
            }
        }

        private sealed class Loader(Fixture owner) : IDysonAgentSessionRuntimeFactory
        {
            public Task<Result<DysonAgentSessionRuntimeLease, string>> CreateRootAsync(
                DysonAgentSessionRuntimeCreateRequest request, CancellationToken cancellationToken = default) =>
                throw new NotSupportedException();

            public Task<Result<DysonAgentSessionRuntimeLease, string>> LoadAsync(
                Guid sessionId, CancellationToken cancellationToken = default) =>
                Task.FromResult(owner._sessions.TryGetValue(sessionId, out var session)
                    ? Result<DysonAgentSessionRuntimeLease, string>.AsValue(
                        new DysonAgentSessionRuntimeLease(session, static () => ValueTask.CompletedTask))
                    : Result<DysonAgentSessionRuntimeLease, string>.AsError("Session not found."));
        }
    }

    private static byte[] PngBytes()
    {
        using var image = new MagickImage(MagickColors.Red, 8, 8) { Format = MagickFormat.Png };
        return image.ToByteArray();
    }

    private static string ComposerUploadsDir(string root) => Path.Combine(root, ".dyson", "composer-uploads");

    [Fact]
    public async Task Pdf_lands_in_composer_uploads_and_hidden_instruction_lists_it()
    {
        await using var f = await Fixture.StartAsync(DysonAgentModes.MetaAgent);
        await f.StageAsync("report.pdf", "%PDF-1.4 test"u8.ToArray());
        var staged = f.Last;

        var sent = await f.Facade.SendPromptWithUploadsAsync(f.DeviceId, f.SessionId, "see attached", "cid-1", [staged.Id]);

        Assert.True(sent.IsSuccess, sent.IsError ? sent.Error : null);
        Assert.Equal("cid-1", sent.Value.ClientMessageId);
        Assert.Equal("%PDF-1.4 test", File.ReadAllText(Path.Combine(ComposerUploadsDir(f.WorkRoot), "report.pdf")));
        var turn = Assert.Single(f.Session.Prompted, t => t.Kind == DysonAgentTurnKind.Normal);
        Assert.Equal("see attached", turn.Instruction);
        Assert.Equal(DysonComposerUploads.FormatAttachedPaths([".dyson/composer-uploads/report.pdf"]), turn.HiddenInstruction);
        Assert.Empty(turn.UserImages);
        Assert.False(File.Exists(staged.Path)); // staged file deleted after the send
    }

    [Fact]
    public async Task Png_becomes_a_user_image_and_is_not_written_to_disk()
    {
        await using var f = await Fixture.StartAsync(DysonAgentModes.MetaAgent);
        await f.StageAsync("photo.png", PngBytes());
        var staged = f.Last;

        var sent = await f.Facade.SendPromptWithUploadsAsync(f.DeviceId, f.SessionId, null, null, [staged.Id]);

        Assert.True(sent.IsSuccess, sent.IsError ? sent.Error : null);
        var turn = Assert.Single(f.Session.Prompted, t => t.Kind == DysonAgentTurnKind.Normal);
        Assert.Equal(string.Empty, turn.Instruction);
        var image = Assert.Single(turn.UserImages);
        Assert.Equal("photo.jpg", image.FileName);
        Assert.False(string.IsNullOrEmpty(image.Base64Data));
        Assert.True(string.IsNullOrWhiteSpace(turn.HiddenInstruction));
        Assert.False(Directory.Exists(ComposerUploadsDir(f.WorkRoot)));
        Assert.False(File.Exists(staged.Path));
    }

    [Fact]
    public async Task Bad_upload_id_queues_nothing_and_writes_nothing()
    {
        await using var f = await Fixture.StartAsync(DysonAgentModes.MetaAgent);
        await f.StageAsync("report.pdf", "%PDF"u8.ToArray());
        var good = f.Last;

        var sent = await f.Facade.SendPromptWithUploadsAsync(f.DeviceId, f.SessionId, "hi", null, [good.Id, Guid.NewGuid()]);

        Assert.True(sent.IsError);
        Assert.Equal(DysonRemoteUploadStaging.NotFound, sent.Error);
        Assert.Empty(f.Session.Prompted);
        Assert.False(Directory.Exists(ComposerUploadsDir(f.WorkRoot)));
        Assert.True(f.Staging.Claim(f.DeviceId, [good.Id]).IsSuccess); // all-or-nothing: the good one is still staged
    }

    [Fact]
    public async Task Failed_send_keeps_the_uploads_claimable_and_the_files_on_disk()
    {
        await using var f = await Fixture.StartAsync(DysonAgentModes.Work, worktreePending: true);
        await f.StageAsync("report.pdf", "%PDF"u8.ToArray());
        var staged = f.Last;

        var sent = await f.Facade.SendPromptWithUploadsAsync(f.DeviceId, f.SessionId, "hi", null, [staged.Id]);

        Assert.Equal(DysonRemoteSessionFacade.OpenOnDesktopError, sent.Error);
        Assert.Empty(f.Session.Prompted);
        Assert.True(File.Exists(staged.Path)); // released, not deleted: the phone's Retry can claim it again
        Assert.True(f.Staging.Claim(f.DeviceId, [staged.Id]).IsSuccess);
    }

    [Fact]
    public async Task Text_only_and_empty_requests_are_validated()
    {
        await using var f = await Fixture.StartAsync(DysonAgentModes.MetaAgent);

        Assert.True((await f.Facade.SendPromptWithUploadsAsync(f.DeviceId, f.SessionId, "  ", null, [])).IsError);
        Assert.True((await f.Facade.SendPromptWithUploadsAsync(
            f.DeviceId, f.SessionId, "hi", null, Enumerable.Range(0, 9).Select(_ => Guid.NewGuid()).ToList())).IsError);
        Assert.True((await f.Facade.SendPromptWithUploadsAsync(f.DeviceId, f.SessionId, "hi", null, [])).IsSuccess);
    }

    [Fact]
    public async Task C23_images_stay_inline_base64_when_no_file_storage_is_configured()
    {
        await using var f = await Fixture.StartAsync(DysonAgentModes.MetaAgent);
        var dto = new PromptImageDto("p.png", Convert.ToBase64String(PngBytes()));

        var sent = await f.Facade.SendPromptWithImagesAsync(f.SessionId, "look", null, [dto]);

        Assert.True(sent.IsSuccess, sent.IsError ? sent.Error : null);
        var image = Assert.Single(Assert.Single(f.Session.Prompted, t => t.Kind == DysonAgentTurnKind.Normal).UserImages);
        Assert.False(string.IsNullOrEmpty(image.Base64Data));
        Assert.Null(image.RemoteUrl);
        Assert.Null(image.ObjectKey);
    }

    private sealed class StubProvider : DysonAgentProvider;

    private sealed class StubSession : DysonAgentSession
    {
        public List<DysonAgentTurn> Prompted { get; } = [];

        public StubSession(string mode, IDysonSessionRepository store, Guid persistenceId)
            : base(mode, new DysonAgentSessionConfig(), new StubProvider())
        {
            SessionStore = store;
            SetPersistenceId(persistenceId);
        }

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

        public override Task<VoidResult<string>> LoadFunctionalContextAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(VoidResult<string>.Success);

        public override Task<VoidResult<string>> PromptAsync(string prompt, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<VoidResult<string>> PromptAsync(
            string prompt,
            IReadOnlyList<string> filePaths,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        /// <summary>Records the turn as completed (no model call).</summary>
        public override Task<VoidResult<string>> PromptHarnessTurnAsync(
            DysonAgentTurn turn,
            CancellationToken cancellationToken = default)
        {
            turn.AssistantText = "ok";
            turn.CompletedUtc = DateTime.UtcNow;
            lock (Prompted)
                Prompted.Add(turn);
            AddTurn(turn);
            return Task.FromResult(VoidResult<string>.Success);
        }

        public override Task<VoidResult<string>> PromptBeginBuildPlanAsync(
            string planRelativePath,
            IReadOnlyList<string>? reportBlocks = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<VoidResult<string>> PromptSubagentReportProcessingAsync(
            DysonAgentInterrupt interrupt,
            string? title = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<VoidResult<string>> PromptSubagentReportProcessingAsync(
            string instruction,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<VoidResult<string>> PromptShellExitedAsync(
            DysonAgentInterrupt interrupt,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<Result<DysonAgentSessionEvent, string>> WaitForNotifyAsync(
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
