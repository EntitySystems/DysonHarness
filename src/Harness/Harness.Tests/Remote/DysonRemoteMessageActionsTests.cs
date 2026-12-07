using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DysonHarness;
using ImageMagick;
using Microsoft.Extensions.DependencyInjection;

namespace Harness.Tests;

/// <summary>Plan 464 S1: action classification, the TurnDto actions projection, and contract-fixture drift (C28 to C31).</summary>
public class DysonRemoteMessageActionsTests
{
    [Theory]
    [InlineData("open_plan:464", DysonBuiltInConversationKind.OpenPlan, true)]
    [InlineData("open_plan:12a", DysonBuiltInConversationKind.OpenPlan, false)]
    [InlineData("open_plan:0", DysonBuiltInConversationKind.OpenPlan, false)]
    [InlineData("open_scratch:12", DysonBuiltInConversationKind.OpenScratch, true)]
    [InlineData("open_scratch:", DysonBuiltInConversationKind.OpenScratch, false)]
    [InlineData("open_file:docs/a.md", DysonBuiltInConversationKind.OpenFile, true)]
    [InlineData("open_file:../x", DysonBuiltInConversationKind.OpenFile, false)]
    [InlineData("open_file:/abs/x", DysonBuiltInConversationKind.OpenFile, false)]
    [InlineData("open_file:.", DysonBuiltInConversationKind.OpenFile, false)]
    [InlineData("open_file:C:\\Windows\\win.ini", DysonBuiltInConversationKind.OpenFile, false)]
    [InlineData("open_file:C:/Windows/win.ini", DysonBuiltInConversationKind.OpenFile, false)]
    [InlineData("open_file:c:x.txt", DysonBuiltInConversationKind.OpenFile, false)]
    [InlineData("open_file:\\foo\\x.txt", DysonBuiltInConversationKind.OpenFile, false)]
    [InlineData("open_file:\\\\server\\share\\x.txt", DysonBuiltInConversationKind.OpenFile, false)]
    [InlineData("open_file://server/share/x.txt", DysonBuiltInConversationKind.OpenFile, false)]
    [InlineData("open_file:sub/C:x.txt", DysonBuiltInConversationKind.OpenFile, true)]
    [InlineData("open_folder:D:\\data", DysonBuiltInConversationKind.OpenFolder, false)]
    [InlineData("open_folder:D:data", DysonBuiltInConversationKind.OpenFolder, false)]
    [InlineData("open_folder:\\\\server\\share", DysonBuiltInConversationKind.OpenFolder, false)]
    [InlineData("open_folder:.", DysonBuiltInConversationKind.OpenFolder, true)]
    [InlineData("open_folder:a/../b", DysonBuiltInConversationKind.OpenFolder, false)]
    [InlineData("open_folder:", DysonBuiltInConversationKind.OpenFolder, false)]
    [InlineData("open_url:https://example.com/x", DysonBuiltInConversationKind.OpenUrl, true)]
    [InlineData("open_url:ftp://example.com", DysonBuiltInConversationKind.OpenUrl, false)]
    public void Classify_names_the_kind_and_whether_the_payload_is_legal(string key, DysonBuiltInConversationKind kind, bool legal)
    {
        var c = DysonBuiltInConversationActions.Classify(key);

        Assert.Equal((kind, legal), c);
        Assert.Equal(legal ? "phone" : "pc", DysonBuiltInConversationActions.RunsOn(key));
    }

    [Theory]
    [InlineData("rebuild_index")]
    [InlineData("Open_plan:1")]
    [InlineData("")]
    [InlineData(null)]
    public void Classify_is_null_for_a_key_that_is_not_reserved_and_RunsOn_is_pc(string? key)
    {
        Assert.Null(DysonBuiltInConversationActions.Classify(key));
        Assert.Equal("pc", DysonBuiltInConversationActions.RunsOn(key));
    }

    [Fact]
    public async Task TryResolveAsync_agrees_with_Classify_on_illegal_payloads()
    {
        foreach (var key in new[] { "open_plan:12a", "open_file:../x", "open_folder:", "open_url:ftp://x", "open_scratch:-1" })
        {
            Assert.False(DysonBuiltInConversationActions.Classify(key)!.Value.Legal);
            var resolved = await DysonBuiltInConversationActions.TryResolveAsync(key, Path.GetTempPath());
            Assert.True(resolved!.IsError, key);
        }
    }

    private static DysonAgentTurn DisplayWithActions(string text, params (string Name, string Func)[] actions)
    {
        var turn = new DysonAgentTurn
        {
            Kind = DysonAgentTurnKind.DisplayInfo,
            AssistantText = text,
            StartedUtc = DateTime.UtcNow,
        };
        turn.RestoreConversationActions(actions.Select(a => new DysonConversationAction(a.Name, a.Func)));
        return turn;
    }

    [Fact]
    public void ToTurnDto_maps_actions_with_runsOn_for_a_meta_root()
    {
        var turn = DisplayWithActions(
            "Pick",
            ("Plan", "open_plan:464"),
            ("Scratch", "open_scratch:12"),
            ("File", "open_file:docs/a.md"),
            ("Folder", "open_folder:."),
            ("Url", "open_url:https://example.com"),
            ("Custom", "rebuild_index"),
            ("Escape", "open_file:../x"),
            ("BadPlan", "open_plan:12a"));

        var dto = DysonRemoteSessionFacade.ToTurnDto(turn, metaRoot: true);

        Assert.Equal(
            ["phone", "phone", "phone", "phone", "phone", "pc", "pc", "pc"],
            dto.Actions!.Select(a => a.RunsOn));
        Assert.Equal(new TurnActionDto("Plan", "open_plan:464", "phone"), dto.Actions![0]);
    }

    [Fact]
    public void ToTurnDto_has_no_actions_for_a_voice_utterance_a_non_meta_session_or_a_turn_without_actions()
    {
        var voice = DisplayWithActions(DysonVoiceMode.InputPrefix + "open it", ("Plan", "open_plan:1"));
        var plain = DisplayWithActions("Pick", ("Plan", "open_plan:1"));
        var none = DisplayWithActions("Nothing");

        Assert.Null(DysonRemoteSessionFacade.ToTurnDto(voice, metaRoot: true).Actions);
        Assert.Null(DysonRemoteSessionFacade.ToTurnDto(plain, metaRoot: false).Actions);
        Assert.Null(DysonRemoteSessionFacade.ToTurnDto(none, metaRoot: true).Actions);
    }

    // ---- fixture drift (C28 to C31) ---------------------------------------------------------

    [Fact]
    public void Contract_fixtures_for_actions_scratch_files_and_directory_entries_decode_and_keep_every_field_name()
    {
        var eventNode = DysonRemoteToolCallsTests.Parse("hub-event-turn-upserted-actions.json");
        var turn = eventNode.AsArray()[1]!.Deserialize<TurnDto>(DysonRemoteToolCallsTests.HubJson)!;
        var scratch = DysonRemoteToolCallsTests.Load<ScratchFileDto>("hub-scratch-file.json", out var scratchNode);
        var entries = DysonRemoteToolCallsTests.Load<WorkDirectoryListingDto>("hub-work-directory-entries.json", out var entriesNode);

        Assert.Equal(8, turn.Actions!.Count);
        Assert.Equal("phone", turn.Actions[0].RunsOn);
        Assert.False(string.IsNullOrEmpty(scratch.Markdown));
        Assert.Equal(3, entries.Entries.Count);

        DysonRemoteToolCallsTests.AssertSameKeys(eventNode.AsArray()[1]!, JsonSerializer.SerializeToNode(turn, DysonRemoteToolCallsTests.HubJson)!);
        DysonRemoteToolCallsTests.AssertSameKeys(scratchNode, JsonSerializer.SerializeToNode(scratch, DysonRemoteToolCallsTests.HubJson)!);
        DysonRemoteToolCallsTests.AssertSameKeys(entriesNode, JsonSerializer.SerializeToNode(entries, DysonRemoteToolCallsTests.HubJson)!);
    }

    [Theory]
    [InlineData("hub-work-file-text.json", "text")]
    [InlineData("hub-work-file-image.json", "image")]
    [InlineData("hub-work-file-video.json", "video")]
    [InlineData("hub-work-file-unplayable.json", "video")]
    [InlineData("hub-work-file-binary.json", "binary")]
    public void Contract_fixtures_for_work_files_decode_and_keep_every_field_name(string file, string kind)
    {
        var dto = DysonRemoteToolCallsTests.Load<WorkFileDto>(file, out var node);

        Assert.Equal(kind, dto.Kind);
        DysonRemoteToolCallsTests.AssertSameKeys(node, JsonSerializer.SerializeToNode(dto, DysonRemoteToolCallsTests.HubJson)!);
    }
}

/// <summary>Media tokens (C32): sliding and absolute lifetime, device binding, LRU bound.</summary>
public class DysonRemoteMediaTokensTests
{
    private static readonly Guid Device = Guid.NewGuid();
    private static readonly Guid Wd = Guid.NewGuid();

    private static (DysonRemoteMediaTokens Tokens, DysonManualClock Clock) Create(int capacity = 2000)
    {
        var clock = new DysonManualClock(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
        return (new DysonRemoteMediaTokens(clock, capacity), clock);
    }

    [Fact]
    public void A_token_is_43_chars_url_safe_and_resolves_for_its_device_only()
    {
        var (tokens, _) = Create();
        var token = tokens.Mint(Device, Wd, "a/b.mp4", "video");

        Assert.Equal(43, token.Length);
        Assert.Matches("^[A-Za-z0-9_-]+$", token);
        Assert.True(tokens.TryGet(token, Device, out var entry));
        Assert.Equal(("a/b.mp4", "video", Wd), (entry.RelativePath, entry.Kind, entry.WorkDirectoryId));
        Assert.False(tokens.TryGet(token, Guid.NewGuid(), out _));
        Assert.False(tokens.TryGet("nope", Device, out _));
        Assert.False(tokens.TryGet(null, Device, out _));
    }

    [Fact]
    public void The_sliding_window_renews_on_use_and_expires_after_15_idle_minutes()
    {
        var (tokens, clock) = Create();
        var token = tokens.Mint(Device, Wd, "a.mp3", "audio");

        clock.Now += TimeSpan.FromMinutes(14);
        Assert.True(tokens.TryGet(token, Device, out _));
        clock.Now += TimeSpan.FromMinutes(14);
        Assert.True(tokens.TryGet(token, Device, out _));
        clock.Now += TimeSpan.FromMinutes(16);
        Assert.False(tokens.TryGet(token, Device, out _));
        Assert.Equal(0, tokens.Count);
    }

    [Fact]
    public void The_absolute_lifetime_is_12_hours_even_with_constant_use()
    {
        var (tokens, clock) = Create();
        var token = tokens.Mint(Device, Wd, "a.mp3", "audio");

        for (var i = 0; i < 72; i++) // every 10 min up to exactly 12 h
        {
            clock.Now += TimeSpan.FromMinutes(10);
            Assert.True(tokens.TryGet(token, Device, out _), $"step {i}");
        }

        clock.Now += TimeSpan.FromMinutes(10);
        Assert.False(tokens.TryGet(token, Device, out _));
    }

    [Fact]
    public void Minting_the_same_file_again_reuses_the_live_token()
    {
        var (tokens, _) = Create(capacity: 3);
        var a = tokens.Mint(Device, Wd, "a", "image");
        Assert.Equal(a, tokens.Mint(Device, Wd, "a", "image"));
        Assert.NotEqual(a, tokens.Mint(Guid.NewGuid(), Wd, "a", "image"));
        Assert.NotEqual(a, tokens.Mint(Device, Wd, "a", "audio"));
        Assert.Equal(3, tokens.Count);
    }

    [Fact]
    public void The_store_is_bounded_and_evicts_the_least_recently_used()
    {
        var (tokens, _) = Create(capacity: 3);
        var a = tokens.Mint(Device, Wd, "a", "image");
        var b = tokens.Mint(Device, Wd, "b", "image");
        var c = tokens.Mint(Device, Wd, "c", "image");
        Assert.True(tokens.TryGet(a, Device, out _)); // a is now the most recent
        var d = tokens.Mint(Device, Wd, "d", "image");

        Assert.Equal(3, tokens.Count);
        Assert.False(tokens.TryGet(b, Device, out _));
        Assert.True(tokens.TryGet(a, Device, out _));
        Assert.True(tokens.TryGet(c, Device, out _));
        Assert.True(tokens.TryGet(d, Device, out _));
    }
}

/// <summary>Remote work-file reads (C29 to C32) over a temp work directory.</summary>
public sealed class DysonRemoteWorkFilesTests : IDisposable
{
    private static readonly Guid Device = Guid.NewGuid();
    private readonly DysonRemoteServiceFixture _fx = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dyson-wf-" + Guid.NewGuid().ToString("N"));
    private Guid _wd;

    public DysonRemoteWorkFilesTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        _fx.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private async Task<DysonRemoteWorkFiles> StartAsync(
        int slots = 2,
        TimeSpan? wait = null,
        TimeSpan? render = null,
        Func<string, CancellationToken, Result<DysonImageCompress.CompressedImage, string>>? renderFunc = null)
    {
        var created = await DysonTempDb.WorkDirectories(_fx.Accessor).CreateAsync(_root, "WF");
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
        _wd = created.Value;
        return new DysonRemoteWorkFiles(
            _fx.Services.GetRequiredService<IServiceScopeFactory>(), null, slots, wait, render, renderFunc);
    }

    private string Write(string rel, byte[] bytes)
    {
        var path = Path.Combine(_root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private string WriteImage(string rel, uint w, uint h, MagickColor? color = null)
    {
        var path = Path.Combine(_root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var image = new MagickImage(color ?? MagickColors.Red, w, h);
        image.Write(path);
        return path;
    }

    private async Task<WorkFileDto> GetAsync(DysonRemoteWorkFiles wf, string rel)
    {
        var r = await wf.GetWorkFileAsync(Device, _wd, rel);
        Assert.True(r.IsSuccess, r.IsError ? r.Error : null);
        return r.Value;
    }

    // ---- C29 --------------------------------------------------------------------------------

    [Fact]
    public async Task GetScratchFile_returns_the_markdown_and_unknown_ids_are_errors()
    {
        var wf = await StartAsync();
        var id = (await DysonTempDb.ScratchFiles(_fx.Accessor).CreateAsync(_wd, "Notes", "# hi")).Value;

        var found = await wf.GetScratchFileAsync(_wd, id);
        Assert.True(found.IsSuccess);
        Assert.Equal(("Notes", "# hi"), (found.Value.Title, found.Value.Markdown));
        Assert.Equal(DateTimeKind.Utc, found.Value.UpdatedUtc.Kind);

        Assert.Equal(DysonRemoteWorkFiles.UnknownScratchError, (await wf.GetScratchFileAsync(_wd, id + 99)).Error);
        Assert.Equal(DysonRemoteWorkFiles.UnknownWorkDirectoryError, (await wf.GetScratchFileAsync(Guid.NewGuid(), id)).Error);
        Assert.Equal(DysonRemoteWorkFiles.UnknownWorkDirectoryError, (await wf.GetScratchFileAsync(Guid.Empty, id)).Error);
    }

    // ---- C30 --------------------------------------------------------------------------------

    [Fact]
    public async Task GetWorkFile_reads_text_and_markdown_inline_with_a_line_count()
    {
        var wf = await StartAsync();
        Write("docs/a.md", "# T\nline\n"u8.ToArray());
        Write("src/b.cs", "a\nb\nc"u8.ToArray());

        var md = await GetAsync(wf, "docs/a.md");
        var cs = await GetAsync(wf, "src\\b.cs");

        Assert.Equal(("markdown", "text/markdown", "# T\nline\n", false, 2), (md.Kind, md.ContentType, md.Text, md.TextTruncated, md.LineCount));
        Assert.Equal(("text", "src/b.cs", 3), (cs.Kind, cs.RelativePath, cs.LineCount));
        Assert.Null(md.MediaToken);
    }

    [Fact]
    public async Task GetWorkFile_cuts_text_at_256_KiB_on_a_character_boundary()
    {
        var wf = await StartAsync();
        // 3-byte characters: 262144 is not a multiple of 3, so a naive cut would split one.
        Write("big.txt", Encoding.UTF8.GetBytes(new string('\u20AC', 100_000)));

        var dto = await GetAsync(wf, "big.txt");

        Assert.True(dto.TextTruncated);
        Assert.Equal(262_143 / 3, dto.Text!.Length);
        Assert.DoesNotContain('\uFFFD', dto.Text);
        Assert.Equal(300_000, dto.Size);
    }

    [Theory]
    [InlineData("a.mp3", "audio", "audio/mpeg")]
    [InlineData("a.mp4", "video", "video/mp4")]
    [InlineData("a.avi", "video", "video/x-msvideo")]
    [InlineData("a.wmv", "video", "video/x-ms-wmv")]
    [InlineData("a.wma", "audio", "audio/x-ms-wma")]
    public async Task GetWorkFile_gives_audio_and_video_a_media_token(string name, string kind, string type)
    {
        var wf = await StartAsync();
        Write(name, [1, 2, 3, 4]);

        var dto = await GetAsync(wf, name);

        Assert.Equal((kind, type), (dto.Kind, dto.ContentType));
        Assert.Equal(43, dto.MediaToken!.Length);
        Assert.True(wf.Tokens.TryGet(dto.MediaToken, Device, out var entry));
        Assert.Equal((_wd, name, kind), (entry.WorkDirectoryId, entry.RelativePath, entry.Kind));
    }

    [Fact]
    public async Task GetWorkFile_classifies_zip_pdf_and_binary_without_a_token()
    {
        var wf = await StartAsync();
        Write("a.zip", [0x50, 0x4B, 3, 4]);
        Write("a.pdf", "%PDF-1.4"u8.ToArray());
        Write("a.dat", [0, 1, 2, 0, 0, 255, 0, 7]);

        Assert.Equal("zip", (await GetAsync(wf, "a.zip")).Kind);
        Assert.Equal("pdf", (await GetAsync(wf, "a.pdf")).Kind);
        var bin = await GetAsync(wf, "a.dat");
        Assert.Equal(("binary", "application/octet-stream"), (bin.Kind, bin.ContentType));
        Assert.Null(bin.MediaToken);
    }

    [Fact]
    public async Task GetWorkFile_describes_an_image_with_dimensions_token_and_an_etag_that_follows_the_file()
    {
        var wf = await StartAsync();
        WriteImage("p/a.png", 8, 6);

        var first = await GetAsync(wf, "p/a.png");
        Assert.Equal(("image", "image/png", 8, 6), (first.Kind, first.ContentType, first.Width, first.Height));
        Assert.Matches("^r1-[0-9a-f]{32}$", first.Etag);
        Assert.NotNull(first.MediaToken);
        Assert.Equal(first.Etag, (await GetAsync(wf, "p/a.png")).Etag);

        WriteImage("p/a.png", 20, 10);
        var second = await GetAsync(wf, "p/a.png");
        Assert.NotEqual(first.Etag, second.Etag);
        Assert.Equal((20, 10), (second.Width, second.Height));
    }

    [Fact]
    public async Task GetWorkFile_marks_an_image_over_the_caps_tooLarge_without_a_token()
    {
        var wf = await StartAsync();
        var path = Write("huge.jpg", []);
        using (var fs = new FileStream(path, FileMode.Open))
            fs.SetLength(DysonImageCompress.MaxSourceBytes + 1);

        var dto = await GetAsync(wf, "huge.jpg");

        Assert.Equal("tooLarge", dto.Kind);
        Assert.Null(dto.MediaToken);
        Assert.True(DysonImageCompress.ExceedsCaps(30_001, 10));
        Assert.True(DysonImageCompress.ExceedsCaps(13_000, 12_000));
        Assert.False(DysonImageCompress.ExceedsCaps(12_000, 12_000));
        Assert.Equal(DysonImageCompress.TooLargeError, DysonImageCompress.ToDisplayRendition(path).Error);
    }

    [Theory]
    [InlineData("../x.txt")]
    [InlineData("a/../../x.txt")]
    [InlineData("/etc/passwd")]
    [InlineData("C:\\Windows\\win.ini")]
    [InlineData("C:/Windows/win.ini")]
    [InlineData("C:win.ini")]
    [InlineData("\\Windows\\win.ini")]
    [InlineData("\\\\server\\share\\x.txt")]
    [InlineData("//server/share/x.txt")]
    [InlineData("")]
    [InlineData(".")]
    public async Task GetWorkFile_rejects_paths_that_leave_the_work_directory(string rel)
    {
        var wf = await StartAsync();

        var r = await wf.GetWorkFileAsync(Device, _wd, rel);

        Assert.Equal(DysonRemoteWorkFiles.InvalidPathError, r.Error);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData(".", false)]
    [InlineData("a/./b", false)]
    [InlineData("C", false)]
    [InlineData("sub/C:x.txt", false)]
    [InlineData("C:", true)]
    [InlineData("a\\..\\b", true)]
    [InlineData("\\\\?\\C:\\x", true)]
    public void EscapesWorkDirectory_is_lexical_and_the_same_on_every_os(string path, bool escapes) =>
        Assert.Equal(escapes, DysonBuiltInConversationActions.EscapesWorkDirectory(path));

    [Fact]
    public async Task GetWorkFile_serves_a_colon_leaf_off_windows()
    {
        if (OperatingSystem.IsWindows())
            return; // ":" is not a legal file name character there
        var wf = await StartAsync();
        Directory.CreateDirectory(Path.Combine(_root, "sub"));
        Write("sub/C:x.txt", Encoding.UTF8.GetBytes("hi"));

        var r = await wf.GetWorkFileAsync(Device, _wd, "sub/C:x.txt");

        Assert.True(r.IsSuccess, r.Error);
    }

    [Fact]
    public async Task GetWorkFile_rejects_a_drive_relative_leaf_on_windows()
    {
        if (!OperatingSystem.IsWindows())
            return; // ":" is a legal file name character elsewhere
        var wf = await StartAsync();
        Directory.CreateDirectory(Path.Combine(_root, "sub"));

        var r = await wf.GetWorkFileAsync(Device, _wd, "sub/C:x.txt");

        Assert.Equal(DysonRemoteWorkFiles.InvalidPathError, r.Error);
    }

    [Fact]
    public async Task GetWorkFile_reports_a_missing_file_and_an_unknown_work_directory()
    {
        var wf = await StartAsync();

        Assert.Equal(DysonRemoteWorkFiles.FileNotFoundError, (await wf.GetWorkFileAsync(Device, _wd, "nope.txt")).Error);
        Assert.Equal(DysonRemoteWorkFiles.FileNotFoundError, (await wf.GetWorkFileAsync(Device, _wd, "nodir/nope.txt")).Error);
        Assert.Equal(DysonRemoteWorkFiles.UnknownWorkDirectoryError, (await wf.GetWorkFileAsync(Device, Guid.NewGuid(), "a.txt")).Error);
    }

    [Fact]
    public async Task GetWorkFile_never_follows_a_link_out_of_the_work_directory()
    {
        var wf = await StartAsync();
        var outside = Path.Combine(Path.GetTempPath(), "dyson-wf-out-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        try
        {
            File.WriteAllText(Path.Combine(outside, "secret.txt"), "SECRET");
            try
            {
                Directory.CreateSymbolicLink(Path.Combine(_root, "dirlink"), outside);
                File.CreateSymbolicLink(Path.Combine(_root, "filelink.txt"), Path.Combine(outside, "secret.txt"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                return; // this OS / account may not create links: nothing to assert
            }

            var viaDir = await wf.GetWorkFileAsync(Device, _wd, "dirlink/secret.txt");
            var viaFile = await wf.GetWorkFileAsync(Device, _wd, "filelink.txt");
            var listed = await wf.ListWorkDirectoryEntriesAsync(_wd, "");

            Assert.True(viaDir.IsError);
            Assert.True(viaFile.IsError);
            Assert.True(listed.IsSuccess);
            Assert.DoesNotContain(listed.Value.Entries, e => e.Name is "dirlink" or "filelink.txt");
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    // ---- C31 --------------------------------------------------------------------------------

    [Fact]
    public async Task ListWorkDirectoryEntries_lists_a_folder_with_its_parent_and_stays_inside_the_root()
    {
        var wf = await StartAsync();
        Write("docs/sub/x.txt", [1]);
        Write("docs/a.md", [1, 2]);

        var root = await wf.ListWorkDirectoryEntriesAsync(_wd, "");
        var docs = await wf.ListWorkDirectoryEntriesAsync(_wd, "docs");

        Assert.Equal(("", null, false), (root.Value.RelativePath, root.Value.Parent, root.Value.Truncated));
        Assert.Equal("docs", Assert.Single(root.Value.Entries).Name);
        Assert.Equal(("docs", ""), (docs.Value.RelativePath, docs.Value.Parent));
        Assert.Equal(["sub", "a.md"], docs.Value.Entries.Select(e => e.Name));
        Assert.Null(docs.Value.Entries[0].Size);
        Assert.Equal(2, docs.Value.Entries[1].Size);
        Assert.Equal(DysonRemoteWorkFiles.InvalidPathError, (await wf.ListWorkDirectoryEntriesAsync(_wd, "..")).Error);
        Assert.Equal(DysonRemoteWorkFiles.FileNotFoundError, (await wf.ListWorkDirectoryEntriesAsync(_wd, "missing")).Error);
        Assert.Equal(DysonRemoteWorkFiles.UnknownWorkDirectoryError, (await wf.ListWorkDirectoryEntriesAsync(Guid.NewGuid(), "")).Error);
    }

    [Fact]
    public async Task ListWorkDirectoryEntries_caps_a_huge_folder_at_1000_entries()
    {
        var wf = await StartAsync();
        for (var i = 0; i < 1005; i++)
            File.WriteAllBytes(Path.Combine(_root, $"f{i:D4}.txt"), []);

        var listed = await wf.ListWorkDirectoryEntriesAsync(_wd, "");

        Assert.Equal(1000, listed.Value.Entries.Count);
        Assert.True(listed.Value.Truncated);
    }

    // ---- C32 --------------------------------------------------------------------------------

    private async Task<string> ImageTokenAsync(DysonRemoteWorkFiles wf, string rel) => (await GetAsync(wf, rel)).MediaToken!;

    [Fact]
    public async Task OpenMedia_renders_a_1080_jpeg_with_orientation_applied_and_metadata_stripped()
    {
        var wf = await StartAsync();
        var path = Path.Combine(_root, "photo.jpg");
        using (var src = new MagickImage(MagickColors.Teal, 4000, 3000))
        {
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.Orientation, (ushort)6);
            exif.SetValue(ExifTag.Software, "SECRET-CAMERA");
            src.SetProfile(exif);
            src.Orientation = OrientationType.RightTop; // EXIF orientation 6
            src.Write(path);
        }

        var token = await ImageTokenAsync(wf, "photo.jpg");
        var opened = await wf.OpenMediaAsync(token, Device, null);

        Assert.True(opened.IsSuccess, opened.IsError ? opened.Error.ToString() : null);
        Assert.Equal(("image/jpeg", DysonRemoteMediaKind.Image), (opened.Value.ContentType, opened.Value.Kind));
        using var result = new MagickImage(opened.Value.Bytes!);
        Assert.Equal(MagickFormat.Jpeg, result.Format);
        Assert.Equal(1080u, result.Height);
        Assert.True(result.Width < result.Height, "orientation 6 turns a landscape into a portrait");
        Assert.Null(result.GetExifProfile());
        Assert.DoesNotContain("SECRET-CAMERA", Encoding.Latin1.GetString(opened.Value.Bytes!));
    }

    [Fact]
    public async Task OpenMedia_uses_webp_for_alpha_and_never_upscales_a_small_image()
    {
        var wf = await StartAsync();
        WriteImage("clear.png", 40, 30, MagickColors.Transparent);
        WriteImage("small.png", 40, 30);

        var alpha = await wf.OpenMediaAsync(await ImageTokenAsync(wf, "clear.png"), Device, null);
        var small = await wf.OpenMediaAsync(await ImageTokenAsync(wf, "small.png"), Device, null);

        Assert.Equal("image/webp", alpha.Value.ContentType);
        using var decoded = new MagickImage(small.Value.Bytes!);
        Assert.Equal((40u, 30u), (decoded.Width, decoded.Height));
    }

    [Fact]
    public async Task OpenMedia_answers_a_matching_etag_with_NotModified_without_decoding()
    {
        var renders = 0;
        var wf = await StartAsync(renderFunc: (p, ct) =>
        {
            Interlocked.Increment(ref renders);
            return DysonImageCompress.ToDisplayRendition(p, ct: ct);
        });
        WriteImage("a.png", 10, 10);
        var dto = await GetAsync(wf, "a.png");

        var fresh = await wf.OpenMediaAsync(dto.MediaToken, Device, $"\"{dto.Etag}\"");
        var weak = await wf.OpenMediaAsync(dto.MediaToken, Device, $"\"zzz\", W/\"{dto.Etag}\"");
        var stale = await wf.OpenMediaAsync(dto.MediaToken, Device, "\"r1-other\"");

        Assert.Equal(DysonRemoteMediaKind.NotModified, fresh.Value.Kind);
        Assert.Equal(DysonRemoteMediaKind.NotModified, weak.Value.Kind);
        Assert.Equal(DysonRemoteMediaKind.Image, stale.Value.Kind);
        Assert.Equal(1, renders);
    }

    [Fact]
    public async Task OpenMedia_maps_decode_failures_and_caps_to_errors_and_never_returns_the_original()
    {
        var wf = await StartAsync();
        Write("bad.png", Encoding.ASCII.GetBytes("this is not an image at all"));
        var dto = await GetAsync(wf, "bad.png");

        var bad = await wf.OpenMediaAsync(dto.MediaToken, Device, null);

        Assert.True(bad.IsError);
        Assert.Equal(DysonRemoteMediaError.Unprocessable, bad.Error);

        var tooLarge = await StartCustomAsync((_, _) => Result<DysonImageCompress.CompressedImage, string>.AsError(DysonImageCompress.TooLargeError));
        WriteImage("ok.png", 4, 4);
        var capped = await tooLarge.OpenMediaAsync(await ImageTokenAsync(tooLarge, "ok.png"), Device, null);
        Assert.Equal(DysonRemoteMediaError.TooLarge, capped.Error);
    }

    private Task<DysonRemoteWorkFiles> StartCustomAsync(Func<string, CancellationToken, Result<DysonImageCompress.CompressedImage, string>> render) =>
        Task.FromResult(new DysonRemoteWorkFiles(
            _fx.Services.GetRequiredService<IServiceScopeFactory>(), null, 2, null, null, render));

    [Fact]
    public async Task OpenMedia_is_busy_when_every_slot_is_taken_and_when_a_render_times_out()
    {
        var gate = new ManualResetEventSlim();
        var wf = await StartAsync(
            slots: 1,
            wait: TimeSpan.FromMilliseconds(100),
            render: TimeSpan.FromMilliseconds(300),
            renderFunc: (p, ct) =>
            {
                gate.Wait(TimeSpan.FromSeconds(5), ct);
                return DysonImageCompress.ToDisplayRendition(p, ct: ct);
            });
        WriteImage("a.png", 10, 10);
        var token = await ImageTokenAsync(wf, "a.png");

        var first = wf.OpenMediaAsync(token, Device, null);
        await Task.Delay(50);
        var second = await wf.OpenMediaAsync(token, Device, null); // no free slot within 100 ms

        Assert.Equal(DysonRemoteMediaError.Busy, second.Error);
        var timedOut = await first; // the 300 ms render budget cancels the stuck render
        Assert.Equal(DysonRemoteMediaError.Busy, timedOut.Error);
        gate.Set();
    }

    [Fact]
    public async Task OpenMedia_streams_audio_by_path_and_hides_a_file_that_is_gone_or_belongs_to_another_device()
    {
        var wf = await StartAsync();
        var path = Write("a.mp3", [1, 2, 3]);
        var dto = await GetAsync(wf, "a.mp3");

        var ok = await wf.OpenMediaAsync(dto.MediaToken, Device, null);
        var other = await wf.OpenMediaAsync(dto.MediaToken, Guid.NewGuid(), null);
        File.Delete(path);
        var gone = await wf.OpenMediaAsync(dto.MediaToken, Device, null);

        Assert.Equal((DysonRemoteMediaKind.File, "audio/mpeg"), (ok.Value.Kind, ok.Value.ContentType));
        Assert.Equal(DysonRemoteMediaError.NotFound, other.Error);
        Assert.Equal(DysonRemoteMediaError.NotFound, gone.Error);
    }
}
