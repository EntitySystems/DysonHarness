using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace DysonHarness;

/// <summary>
/// Test helpers: factory + accessor over temp SQLite (memory or file), plus LocalDb repos
/// bound to a mutable subject context.
/// </summary>
internal static class DysonTempDb
{
    public static DysonDbAccessor OpenMemoryAccessor(out SqliteConnection connection)
    {
        connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<DysonDbContext>()
            .UseSqlite(connection)
            .Options;

        using (var db = new DysonDbContext(options))
            db.Database.EnsureCreated();

        var factory = new DelegateDbContextFactory(options);
        return new DysonDbAccessor(factory, $"memory:{Guid.NewGuid():N}");
    }

    public static (DysonDbAccessor Accessor, string Path) OpenFileAccessor()
    {
        var path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            $"dyson-test-{Guid.NewGuid():N}.db");
        var optionsBuilder = new DbContextOptionsBuilder<DysonDbContext>();
        DysonSqliteConfigurator.Configure(optionsBuilder, path);
        var options = optionsBuilder.Options;

        using (var db = new DysonDbContext(options))
            db.Database.Migrate();

        var factory = new DelegateDbContextFactory(options);
        return (new DysonDbAccessor(factory, path), path);
    }

    /// <summary>Mutable subject for isolation tests (repos read SubjectId per call).</summary>
    public sealed class MutableSubjectContext(string subjectId) : IDysonSubjectContext
    {
        public string SubjectId { get; set; } = subjectId;
    }

    /// <summary>Access evaluator that denies every permission (ManageSharedProviders denial tests).</summary>
    public sealed class DenyingAccessEvaluator : IDysonAccessEvaluator
    {
        public IReadOnlyList<DysonRole> Roles { get; } = [DysonRole.Member];

        public bool Can(DysonPermission permission) => false;
    }

    public static MutableSubjectContext Subject(string subjectId = DysonSubjects.Local) =>
        new(subjectId);

    public static DysonSessionRepository Sessions(
        DysonDbAccessor accessor,
        IDysonSubjectContext? subject = null) =>
        new(accessor, subject ?? DysonFixedLocalSubjectContext.Instance);

    public static DysonModelRepository Models(
        DysonDbAccessor accessor,
        IDysonSubjectContext? subject = null,
        IDysonAccessEvaluator? access = null) =>
        new(
            accessor,
            subject ?? DysonFixedLocalSubjectContext.Instance,
            access ?? new DysonPermissiveAccessEvaluator());

    public static DysonConfiguredShellRepository Shells(
        DysonDbAccessor accessor,
        IDysonSubjectContext? subject = null) =>
        new(accessor, subject ?? DysonFixedLocalSubjectContext.Instance);

    public static DysonSubjectSettingsRepository Settings(
        DysonDbAccessor accessor,
        IDysonSubjectContext? subject = null) =>
        new(accessor, subject ?? DysonFixedLocalSubjectContext.Instance);

    public static DysonWorkDirectoryRepository WorkDirectories(
        DysonDbAccessor accessor,
        IDysonSubjectContext? subject = null) =>
        new(accessor, subject ?? DysonFixedLocalSubjectContext.Instance);

    public static DysonPlanRepository Plans(
        DysonDbAccessor accessor,
        IDysonSubjectContext? subject = null) =>
        new(accessor, subject ?? DysonFixedLocalSubjectContext.Instance);

    public static DysonMetaScratchFileRepository ScratchFiles(
        DysonDbAccessor accessor,
        IDysonSubjectContext? subject = null) =>
        new(accessor, subject ?? DysonFixedLocalSubjectContext.Instance);

    public static DysonMetaSubagentReportRepository SubagentReports(
        DysonDbAccessor accessor,
        IDysonSubjectContext? subject = null) =>
        new(accessor, subject ?? DysonFixedLocalSubjectContext.Instance);

    public static DysonVoiceSidecarMemoryRepository VoiceSidecarMemories(
        DysonDbAccessor accessor,
        IDysonSubjectContext? subject = null) =>
        new(accessor, subject ?? DysonFixedLocalSubjectContext.Instance);

    public static DysonPendingUserQuestionRepository PendingUserQuestions(
        DysonDbAccessor accessor,
        IDysonSubjectContext? subject = null) =>
        new(accessor, subject ?? DysonFixedLocalSubjectContext.Instance);

    public static DysonFileChangeRepository FileChanges(
        DysonDbAccessor accessor,
        IDysonSubjectContext? subject = null,
        int? retainPerRoot = null) =>
        retainPerRoot is { } n
            ? new(accessor, subject ?? DysonFixedLocalSubjectContext.Instance, n)
            : new(accessor, subject ?? DysonFixedLocalSubjectContext.Instance);

    public static DysonSessionSecretRepository SessionSecrets(
        DysonDbAccessor accessor,
        IDysonSubjectContext? subject = null) =>
        new(accessor, subject ?? DysonFixedLocalSubjectContext.Instance);

    public static DysonWorkDirectoryConfigurationRepository WorkDirectoryConfigurations(
        DysonDbAccessor accessor,
        IDysonSubjectContext? subject = null) =>
        new(accessor, subject ?? DysonFixedLocalSubjectContext.Instance);

    public static DysonPluginInstallationRepository Plugins(
        DysonDbAccessor accessor,
        IDysonSubjectContext? subject = null) =>
        new(accessor, subject ?? DysonFixedLocalSubjectContext.Instance);

    public static DysonPluginVariableValueRepository PluginVariables(
        DysonDbAccessor accessor,
        IDysonSubjectContext? subject = null) =>
        new(accessor, subject ?? DysonFixedLocalSubjectContext.Instance);

    public static DysonPluginHookSecurityRepository PluginHookSecurity(
        DysonDbAccessor accessor,
        IDysonSubjectContext? subject = null) =>
        new(accessor, subject ?? DysonFixedLocalSubjectContext.Instance);

    public static DysonUsageAnalyticsRepository Usage(
        DysonDbAccessor accessor,
        IDysonSubjectContext? subject = null) =>
        new(accessor, subject ?? DysonFixedLocalSubjectContext.Instance);

    public static DysonSpeechModelRepository Speech(
        DysonDbAccessor accessor,
        IDysonSubjectContext? subject = null) =>
        new(accessor, subject ?? DysonFixedLocalSubjectContext.Instance);

    public static DysonRemoteDeviceRepository RemoteDevices(
        DysonDbAccessor accessor,
        IDysonSubjectContext? subject = null) =>
        new(accessor, subject ?? DysonFixedLocalSubjectContext.Instance);

    public static DysonRemotePeerRepository RemotePeers(DysonDbAccessor accessor) => new(accessor);

    /// <summary>
    /// A Meta Agent session row with only the columns every migrated schema has, for migration-upgrade tests
    /// (an EF insert would name columns the old schema lacks). Guid/DateTime in EF's SQLite TEXT formats.
    /// </summary>
    public static Task<int> InsertOldSessionRowAsync(DysonDbContext db, Guid sessionId)
    {
        var now = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", System.Globalization.CultureInfo.InvariantCulture);
        return db.Database.ExecuteSqlRawAsync(
            "INSERT INTO sessions (Id, SubjectId, RuntimeId, AgentMode, McpAccessMode, Status, SystemPromptSnapshot, "
            + "WorktreeEnabled, CreatedUtc, UpdatedUtc, LastActivityUtc) VALUES ({0}, {1}, 1, {2}, 0, 0, 'old', 0, {3}, {3}, {3})",
            sessionId.ToString().ToUpperInvariant(),
            DysonSubjects.Local,
            DysonAgentModes.MetaAgent,
            now);
    }

    private sealed class DelegateDbContextFactory(DbContextOptions<DysonDbContext> options)
        : IDbContextFactory<DysonDbContext>
    {
        public DysonDbContext CreateDbContext() => new(options);
    }
}
