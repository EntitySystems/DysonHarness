using System.Net;
using DysonHarness;

namespace Harness.Tests;

public class OpenAiCodexModelRefreshTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 14, 12, 0, 0, TimeSpan.Zero);

    private const string LiveJson = """
        {"models":[
          {"slug":"gpt-6-astra","display_name":"GPT-6-Astra","visibility":"list","default_reasoning_level":"low",
           "supported_reasoning_levels":[{"effort":"low","description":""},{"effort":"medium","description":""},{"effort":"ultra","description":""}]},
          {"slug":"gpt-5.6-terra","display_name":"GPT-5.6-Terra","visibility":"hide","default_reasoning_level":"medium",
           "supported_reasoning_levels":[{"effort":"low"},{"effort":"medium"},{"effort":"high"}]},
          {"slug":"internal","display_name":"Internal","visibility":"none","supported_reasoning_levels":[]},
          {"slug":"gpt-6-astra","display_name":"dup","visibility":"list","supported_reasoning_levels":[]},
          {"display_name":"no slug"}
        ]}
        """;

    [Fact]
    public void Parse_reads_the_codex_models_shape_and_drops_none_dupes_and_ultra()
    {
        var parsed = OpenAiCodexModelCatalog.ParseLiveModels(LiveJson);

        Assert.True(parsed.IsSuccess);
        Assert.Equal(["gpt-6-astra", "gpt-5.6-terra"], parsed.Value.Select(m => m.Id).ToArray());
        var astra = parsed.Value[0];
        Assert.Equal("GPT-6-Astra", astra.DisplayName);
        Assert.Equal(["low", "medium"], astra.ThinkingLevels);
        Assert.Equal("low", OpenAiCodexModelCatalog.DefaultEffort(astra));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("""{"data":[{"id":"gpt-5"}]}""")]
    [InlineData("""{"models":[]}""")]
    public void Parse_errors_on_empty_invalid_or_wrong_shape(string json) =>
        Assert.True(OpenAiCodexModelCatalog.ParseLiveModels(json).IsError);

    [Fact]
    public async Task Verify_queries_models_with_client_version_merges_and_keeps_user_settings()
    {
        using var rig = NewRig(_ => FakeXaiHttpHandler.Json(LiveJson));
        var id = await SeedAsync(rig, new ManagedSlugSpec("gpt-5.6-terra", "Old", "high", ["low", "high"]),
            new ManagedSlugSpec("gpt-5.4", "GPT-5.4", "medium", ["medium"]));
        var provider = (await rig.Models.ListProvidersAsync()).Value.Single(p => p.Id == id);
        var terra = provider.Slugs.Single(s => s.Slug == "gpt-5.6-terra");
        Assert.True((await rig.Models.SetSlugEnabledAsync(terra.Id, false)).IsSuccess);

        var verify = await rig.Provider.VerifyConnectionAsync();

        Assert.True(verify.IsSuccess, verify.IsError ? verify.Error : null);
        var request = rig.Http.Requests.Single();
        Assert.Equal(OpenAiCodexClientProfile.InferenceBaseUrl + "/models", request.Uri.GetLeftPart(UriPartial.Path));
        Assert.Equal("?client_version=0.175.0", request.Uri.Query);
        Assert.StartsWith("Bearer dyson-openai-codex:", request.Headers["Authorization"]);

        var after = (await rig.Models.ListProvidersAsync()).Value.Single(p => p.Id == id);
        Assert.Equal(["gpt-5.6-terra", "gpt-6-astra"], after.Slugs.Select(s => s.Slug).OrderBy(s => s).ToArray());
        var keptTerra = after.Slugs.Single(s => s.Slug == "gpt-5.6-terra");
        Assert.Equal(terra.Id, keptTerra.Id);
        Assert.False(keptTerra.IsEnabled);
        Assert.Equal("high", keptTerra.DefaultReasoningEffort);
        Assert.Equal(["low", "medium", "high"], keptTerra.ReasoningModes);
        Assert.Equal("low", after.Slugs.Single(s => s.Slug == "gpt-6-astra").DefaultReasoningEffort);
    }

    [Fact]
    public async Task Verify_surfaces_a_models_error_and_leaves_the_slug_list_untouched()
    {
        using var rig = NewRig(_ => FakeXaiHttpHandler.Json("""{"error":{"message":"client_version Field required"}}""", HttpStatusCode.BadRequest));
        var id = await SeedAsync(rig, new ManagedSlugSpec("gpt-5.4", "GPT-5.4", "medium", ["medium"]));

        var verify = await rig.Provider.VerifyConnectionAsync();

        Assert.True(verify.IsError);
        Assert.Contains("400", verify.Error);
        Assert.Contains("client_version", verify.Error);
        var after = (await rig.Models.ListProvidersAsync()).Value.Single(p => p.Id == id);
        Assert.Equal("gpt-5.4", after.Slugs.Single().Slug);
    }

    [Fact]
    public async Task Verify_sends_the_configured_codex_version_as_client_version()
    {
        using var rig = NewRig(_ => FakeXaiHttpHandler.Json(LiveJson), new OpenAiCodexClientOptions { CodexVersion = " 0.180.1-alpha.2 " });
        await SeedAsync(rig, new ManagedSlugSpec("gpt-5.4", "GPT-5.4", "medium", ["medium"]));

        var verify = await rig.Provider.VerifyConnectionAsync();

        Assert.True(verify.IsSuccess, verify.IsError ? verify.Error : null);
        Assert.Equal("?client_version=0.180.1", rig.Http.Requests.Single().Uri.Query);
    }

    [Fact]
    public void Default_version_is_0_175_0_in_models_url_and_user_agent()
    {
        Assert.Equal("0.175.0", OpenAiCodexClientProfile.CodexVersion);
        Assert.EndsWith("/models?client_version=0.175.0", OpenAiCodexClientProfile.ModelsUrl(null));
        Assert.Contains("codex-tui/0.175.0 ", OpenAiCodexClientProfile.DefaultUserAgent);
        Assert.Equal(OpenAiCodexClientProfile.DefaultUserAgent, OpenAiCodexClientProfile.EffectiveUserAgent(null));
    }

    [Theory]
    [InlineData("0.180.1", "0.180.1")]
    [InlineData("  0.180.1  ", "0.180.1")]
    [InlineData("0.180.1-alpha.2", "0.180.1")]
    public void Configured_version_drives_models_url_and_default_user_agent(string configured, string expected)
    {
        var options = new OpenAiCodexClientOptions { CodexVersion = configured };

        Assert.EndsWith("/models?client_version=" + expected, OpenAiCodexClientProfile.ModelsUrl(options));
        var ua = OpenAiCodexClientProfile.EffectiveUserAgent(options);
        Assert.StartsWith("codex-tui/" + expected + " ", ua);
        Assert.EndsWith("(codex-tui; " + expected + ")", ua);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("latest")]
    [InlineData("0.180")]
    [InlineData("1.2.3.4")]
    [InlineData("v0.180.1")]
    [InlineData("0.180.1&x=1")]
    [InlineData("-alpha")]
    public void Blank_or_invalid_version_falls_back_to_the_default(string? configured)
    {
        var options = new OpenAiCodexClientOptions { CodexVersion = configured };

        Assert.EndsWith("/models?client_version=0.175.0", OpenAiCodexClientProfile.ModelsUrl(options));
        Assert.Equal(OpenAiCodexClientProfile.DefaultUserAgent, OpenAiCodexClientProfile.EffectiveUserAgent(options));
    }

    [Fact]
    public void Explicit_user_agent_wins_but_the_version_still_reaches_the_models_url()
    {
        var options = new OpenAiCodexClientOptions { CodexVersion = "0.180.1", UserAgent = "custom-ua/1" };

        Assert.Equal("custom-ua/1", OpenAiCodexClientProfile.EffectiveUserAgent(options));
        Assert.EndsWith("client_version=0.180.1", OpenAiCodexClientProfile.ModelsUrl(options));
    }

    private static async Task<Guid> SeedAsync(Rig rig, params ManagedSlugSpec[] slugs)
    {
        var imported = await rig.Provider.ImportAsync();
        var row = (await rig.Models.ListProvidersAsync()).Value.Single(p => p.Id == imported.Value);
        OpenAiCodexAuthService.TryParseHandle(row.ApiKey, out var credentialId);
        rig.Store.Put(credentialId, new OpenAiCodexCredential
        {
            AccessToken = "access-1",
            RefreshToken = "refresh-1",
            AccountId = "acct_1",
            Expired = OpenAiCodexCredential.FormatUtc(Now.AddHours(1)),
        }.ToJson());
        var seeded = await rig.Models.UpsertManagedProviderAsync(
            DysonManagedSources.OpenAiCodex, "ChatGPT Codex", OpenAiCodexClientProfile.InferenceBaseUrl,
            row.ApiKey, DysonOpenAiApiModes.Responses, slugs);
        Assert.True(seeded.IsSuccess);
        return seeded.Value;
    }

    private static Rig NewRig(Func<CapturedRequest, HttpResponseMessage> responder, OpenAiCodexClientOptions? options = null)
    {
        var accessor = DysonTempDb.OpenMemoryAccessor(out var conn);
        var models = DysonTempDb.Models(accessor);
        var store = new InMemoryOpenAiCodexCredentialStore();
        var clock = new FixedTimeProvider(Now);
        var auth = new OpenAiCodexAuthService(
            store,
            new OpenAiCodexOAuthClient(() => new HttpClient(), clock),
            clock);
        var http = new FakeXaiHttpHandler(responder);
        var provider = new OpenAiCodexManagedInferenceProvider(
            auth,
            new HttpClient(http, disposeHandler: false),
            models,
            DysonFixedLocalSubjectContext.Instance,
            DysonTempDb.Settings(accessor),
            options: options);
        return new Rig(provider, models, store, http, conn);
    }

    private sealed record Rig(
        OpenAiCodexManagedInferenceProvider Provider,
        DysonModelRepository Models,
        InMemoryOpenAiCodexCredentialStore Store,
        FakeXaiHttpHandler Http,
        Microsoft.Data.Sqlite.SqliteConnection Conn) : IDisposable
    {
        public void Dispose() => Conn.Dispose();
    }
}
