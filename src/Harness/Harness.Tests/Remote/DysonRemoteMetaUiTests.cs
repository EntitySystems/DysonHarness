using System.Text.Json;
using DysonHarness;

namespace Harness.Tests;

/// <summary>Remote Meta page helpers (plan 468 3C).</summary>
public class DysonRemoteMetaUiTests
{
    [Fact]
    public void ToPipelineCard_round_trips_the_facade_projection()
    {
        var card = new DysonA2uiPipelineRunCard(
            null,
            [
                new DysonA2uiPipelineGroup(
                    new DysonA2uiPipelineRunLine(12, "CI #1", "Title", "main", "In progress", "neutral", true, true, "open_url:https://x"),
                    [new DysonA2uiPipelineJobLine(5, "build", "Success", "success", false, false, "1m", null, null)],
                    2),
                new DysonA2uiPipelineGroup(null, [new DysonA2uiPipelineJobLine(9, "", "", "neutral", false, false, null, null, "Job 9 not found")], 0),
            ]);

        var back = DysonRemoteTurnMapper.ToPipelineCard(DysonRemoteSessionFacade.ToPipelineCardDto(card));

        Assert.Equal(JsonSerializer.Serialize(card), JsonSerializer.Serialize(back));
        Assert.True(back.IsActive);
    }

    [Fact]
    public void ToPipelineCard_keeps_a_message_card()
    {
        var back = DysonRemoteTurnMapper.ToPipelineCard(new PipelineCardDto("No repository", [], false));

        Assert.Equal("No repository", back.Message);
        Assert.Empty(back.Groups);
        Assert.False(back.IsActive);
    }

    [Fact]
    public void RestoreKey_round_trips_and_rejects_junk()
    {
        var peer = Guid.NewGuid();
        var wd = Guid.NewGuid();

        Assert.Equal((peer, wd), DysonRemoteTurnMapper.ParseRestoreKey(DysonRemoteTurnMapper.FormatRestoreKey(peer, wd)));
        Assert.Null(DysonRemoteTurnMapper.ParseRestoreKey(null));
        Assert.Null(DysonRemoteTurnMapper.ParseRestoreKey(""));
        Assert.Null(DysonRemoteTurnMapper.ParseRestoreKey(peer.ToString()));
        Assert.Null(DysonRemoteTurnMapper.ParseRestoreKey($"{peer}:nope"));
        Assert.Null(DysonRemoteTurnMapper.ParseRestoreKey($"{Guid.Empty}:{wd}"));
    }

    [Fact]
    public void IsSecureDataBubble_matches_the_secrets_bubble_only()
    {
        var bubble = DysonSecureDataRequest.FormatBubbleMessage([new DysonSecureDataField("api_key", "API key")]);

        Assert.True(DysonRemoteTurnMapper.IsSecureDataBubble(bubble));
        Assert.True(DysonRemoteTurnMapper.IsSecureDataBubble(DysonSecureDataRequest.PendingTitle));
        Assert.False(DysonRemoteTurnMapper.IsSecureDataBubble("Enter secrets please"));
        Assert.False(DysonRemoteTurnMapper.IsSecureDataBubble(null));
    }

    [Fact]
    public void BuildPrompt_never_mixes_images_and_uploads()
    {
        var image = new PromptImageDto("a.png", "AAAA");
        var upload = Guid.NewGuid();

        Assert.Null(DysonRemoteTurnMapper.BuildPrompt("  ", [], []));

        var withImages = DysonRemoteTurnMapper.BuildPrompt(" hi ", [image], [])!;
        Assert.Equal("hi", withImages.Text);
        Assert.Single(withImages.Images!);
        Assert.Null(withImages.UploadIds);

        var withUploads = DysonRemoteTurnMapper.BuildPrompt("hi", [image], [upload])!;
        Assert.Null(withUploads.Images);
        Assert.Equal([upload], withUploads.UploadIds!);

        var textOnly = DysonRemoteTurnMapper.BuildPrompt("hi", [], [])!;
        Assert.Null(textOnly.Images);
        Assert.Null(textOnly.UploadIds);
    }
}
