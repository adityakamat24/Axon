// Asserts on the Anthropic SDK's request-shape surface (image content blocks), where the SDK exposes
// legitimately-nullable values; disable nullable-analysis noise for the file.
#nullable disable
using System.Collections.Generic;
using System.Linq;
using Anthropic.Models.Messages;
using Axon.Core;
using Axon.Reasoning;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// OFFLINE coverage of the vision image-input path through <see cref="AnthropicLlmClient.BuildCreateParams"/>:
/// a <see cref="TurnImage"/> in a user turn must map to an SDK <c>image</c> content block carrying a
/// <c>base64</c> source with the right <c>media_type</c> and <c>data</c> — the wire shape
/// {type:"image", source:{type:"base64", media_type, data}} (Anthropic 12.24.1). NO network is touched.
/// </summary>
public sealed class VisionImageMappingTests
{
    private const string Base64Jpeg = "QUJDREVG"; // "ABCDEF" base64; opaque to the mapper

    private static LlmRequest RequestWithImageTurn() => new(
        Model: "claude-haiku-4-5",
        System: new[] { new SystemBlock("You can see the screen.", CacheBreakpoint: true) },
        Tools: System.Array.Empty<ToolDescriptor>(),
        Messages: new[]
        {
            Turn.User(new TurnText("What's on screen?")),
            // The realistic alternating flow: the model asks for the vision tool, then the follow-up user turn
            // carries that tool's text result AND the captured image. (The assistant turn is required for valid
            // role alternation — without it the two user turns would coalesce at the wire.)
            Turn.Assistant(new TurnToolUse("tu_look", "look_at_screen", default)),
            Turn.User(
                new TurnToolResult("tu_look", "Captured the active screen (1920x1080); image attached.", IsError: false),
                new TurnImage("image/jpeg", Base64Jpeg)),
        },
        MaxTokens: 512,
        Thinking: ThinkingMode.Off,
        Effort: null);

    private static IReadOnlyList<ContentBlockParam> ContentOf(MessageParam msg) =>
        (IReadOnlyList<ContentBlockParam>)((MessageParamContent)msg.Content).Value;

    [Fact]
    public void TurnImage_maps_to_an_sdk_image_block_with_base64_source_media_type_and_data()
    {
        var p = AnthropicLlmClient.BuildCreateParams(RequestWithImageTurn());

        // Third message is the follow-up user turn: [tool_result, image] (after user, assistant tool_use).
        var content = ContentOf(p.Messages[2]);
        Assert.Equal(2, content.Count);

        // The tool_result is preserved alongside the image (one per id), with the matching id.
        var toolResult = Assert.IsType<ToolResultBlockParam>(content[0].Value);
        Assert.Equal("tu_look", toolResult.ToolUseID);

        // The image block carries a base64 source with the JPEG media type and our data, verbatim.
        var image = Assert.IsType<ImageBlockParam>(content[1].Value);
        var source = Assert.IsType<Base64ImageSource>(image.Source.Value);
        string mediaType = source.MediaType; // implicit ApiEnum -> wire string
        Assert.Equal("image/jpeg", mediaType);
        Assert.Equal(Base64Jpeg, source.Data);
    }

    [Fact]
    public void Image_block_carries_no_cache_control_of_its_own()
    {
        var p = AnthropicLlmClient.BuildCreateParams(RequestWithImageTurn());

        // The single ephemeral cache breakpoint lives on the system prefix, never on message content.
        foreach (var msg in p.Messages)
            Assert.All(ContentOf(msg), block => Assert.Null(block.CacheControl));
    }
}
