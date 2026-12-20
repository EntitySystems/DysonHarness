using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DysonHarness;

public static class DysonLocalDbServiceCollectionExtensions
{
    /// <summary>
    /// Registers SQLite LocalDb: context factory, accessor, and repository implementations.
    /// Caller must also register <see cref="IDysonSubjectContext"/> and <see cref="IDysonAccessEvaluator"/>.
    /// </summary>
    public static IServiceCollection AddDysonLocalDb(
        this IServiceCollection services,
        string databasePath)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);

        services.AddDbContextFactory<DysonDbContext>(options =>
            DysonSqliteConfigurator.Configure(options, databasePath));

        services.AddSingleton(sp =>
            new DysonDbAccessor(
                sp.GetRequiredService<IDbContextFactory<DysonDbContext>>(),
                databasePath));

        // Singleton: used from IHttpClientFactory handlers, which have no circuit/subject scope.
        services.AddSingleton<IDysonXaiCredentialStore, DysonXaiCredentialStore>();
        services.AddSingleton<IDysonOpenAiCodexCredentialStore, DysonOpenAiCodexCredentialStore>();
        // Singleton: process-wide MCP hosts (outlive any circuit) read/write tokens; subject is an explicit argument.
        services.AddSingleton<IDysonMcpOAuthCredentialRepository, DysonMcpOAuthCredentialRepository>();

        services.AddScoped<IDysonSessionRepository, DysonSessionRepository>();
        services.AddScoped<IDysonWorkDirectoryRepository, DysonWorkDirectoryRepository>();
        services.AddScoped<IDysonWorkDirectoryConfigurationRepository, DysonWorkDirectoryConfigurationRepository>();
        services.AddScoped<IDysonPlanRepository, DysonPlanRepository>();
        services.AddScoped<IDysonMetaScratchFileRepository, DysonMetaScratchFileRepository>();
        services.AddScoped<IDysonMetaSubagentReportRepository, DysonMetaSubagentReportRepository>();
        services.AddScoped<IDysonVoiceSidecarMemoryRepository, DysonVoiceSidecarMemoryRepository>();
        services.AddScoped<IDysonPendingUserQuestionRepository, DysonPendingUserQuestionRepository>();
        services.AddScoped<IDysonSessionSecretRepository, DysonSessionSecretRepository>();
        services.AddScoped<IDysonComposerDraftRepository, DysonComposerDraftRepository>();
        services.AddScoped<IDysonFileChangeRepository, DysonFileChangeRepository>();
        services.AddScoped<IDysonPluginInstallationRepository, DysonPluginInstallationRepository>();
        services.AddScoped<IDysonPluginVariableValueRepository, DysonPluginVariableValueRepository>();
        services.AddScoped<IDysonPluginMcpGrantRepository, DysonPluginMcpGrantRepository>();
        services.AddScoped<IDysonPluginHookSecurityRepository, DysonPluginHookSecurityRepository>();
        services.AddScoped<IDysonModelRepository>(sp => new DysonModelRepository(
            sp.GetRequiredService<DysonDbAccessor>(),
            sp.GetRequiredService<IDysonSubjectContext>(),
            sp.GetRequiredService<IDysonAccessEvaluator>(),
            sp.GetService<DysonSlugDefaultMaxTargetContextChanged>() is { } hook
                ? hook.Invoke
                : null));
        services.AddScoped<IDysonConfiguredShellRepository, DysonConfiguredShellRepository>();
        services.AddScoped<IDysonSubjectSettingsRepository, DysonSubjectSettingsRepository>();
        services.AddScoped<IDysonUsageAnalyticsRepository, DysonUsageAnalyticsRepository>();
        services.AddScoped<IDysonSpeechModelRepository, DysonSpeechModelRepository>();
        services.AddScoped<IDysonRemoteDeviceRepository, DysonRemoteDeviceRepository>();
        services.AddScoped<IDysonRemotePeerRepository, DysonRemotePeerRepository>();

        services.AddHostedService<DysonSqliteVacuumHostedService>();

        return services;
    }
}
