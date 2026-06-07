// This test asserts on the Anthropic SDK's request-shape surface (System/Tools/ToolChoice/...),
// where the SDK exposes legitimately-nullable values; disable nullable-analysis noise for the file.
#nullable disable
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Anthropic.Models.Messages;
using Axon.Core;
using Axon.Reasoning;
using Xunit;
using CoreToolChoice = Axon.Core.ToolChoice;
using SdkTextBlockParam = Anthropic.Models.Messages.TextBlockParam;

namespace Axon.Tests;

/// <summary>
/// OFFLINE coverage of <see cref="AnthropicLlmClient.BuildCreateParams"/> — the pure
/// <see cref="LlmRequest"/> → SDK <see cref="MessageCreateParams"/> mapper (AXON_PRD.md §11 caching).
///
/// <para>
/// The load-bearing invariant is the SINGLE <c>cache_control:{type:ephemeral}</c> breakpoint: it must
/// sit on the LAST stable system block (the one whose <see cref="SystemBlock.CacheBreakpoint"/> is set)
/// and NOWHERE else, so tools + system cache together as one prefix. We also assert the structural
/// mapping (model / max_tokens / tools / tool_choice / thinking / effort) and that a Haiku-shaped request
/// (no effort, thinking off) emits neither an effort nor a thinking field. NO network is touched.
/// </para>
/// </summary>
public sealed class PromptCachePlacementTests
{
    private static JsonElement Schema(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    private static ToolDescriptor Tool(string name, string schema) => new(
        Name: name,
        Description: $"{name} description",
        InputSchema: Schema(schema),
        Tier: ToolTier.ReadOnlyPerception,
        Scope: CapabilityScope.ReadOnly());

    private static IReadOnlyList<SdkTextBlockParam> SystemBlocks(MessageCreateParams p)
        => (IReadOnlyList<SdkTextBlockParam>)((MessageCreateParamsSystem)p.System!).Value;

    /// <summary>
    /// A representative reasoning request: 2 system blocks (only the 2nd is the stable cache breakpoint),
    /// 2 tools, and a multi-block message history. This is the shape the cache prefix is built from.
    /// </summary>
    private static LlmRequest BuildSonnetRequest() => new(
        Model: "claude-sonnet-4-6",
        System: new[]
        {
            new SystemBlock("Volatile preamble (date, ad-hoc context)."),
            new SystemBlock("Stable identity + tool guidance.", CacheBreakpoint: true),
        },
        Tools: new[]
        {
            Tool("read_file", """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}"""),
            Tool("list_windows", """{"type":"object","properties":{}}"""),
        },
        Messages: new[]
        {
            Turn.User(new TurnText("What's open?")),
            Turn.Assistant(
                new TurnThinking("Need the window list.", "sig-abc"),
                new TurnToolUse("tu1", "list_windows", Schema("""{}"""))),
            Turn.User(new TurnToolResult("tu1", "Notepad, Chrome", IsError: false)),
        },
        MaxTokens: 2048,
        Thinking: ThinkingMode.Adaptive,
        Effort: "high",
        ToolChoice: CoreToolChoice.Force("read_file"),
        DisableParallelToolUse: true);

    [Fact]
    public void Exactly_one_cache_breakpoint_and_it_is_on_the_last_system_block()
    {
        var p = AnthropicLlmClient.BuildCreateParams(BuildSonnetRequest());

        var system = SystemBlocks(p);
        Assert.Equal(2, system.Count);

        int withCacheControl = system.Count(b => b.CacheControl is not null);
        Assert.Equal(1, withCacheControl);

        // The breakpoint must be on the LAST block (the stable one), not the volatile preamble.
        Assert.Null(system[0].CacheControl);
        Assert.NotNull(system[^1].CacheControl);

        // And it must be the ephemeral variant (so the prefix caches).
        Assert.IsType<CacheControlEphemeral>(system[^1].CacheControl);

        // Sanity: the texts landed in order.
        Assert.Equal("Volatile preamble (date, ad-hoc context).", system[0].Text);
        Assert.Equal("Stable identity + tool guidance.", system[1].Text);
    }

    [Fact]
    public void Tools_are_present_with_names_and_schema_and_no_cache_control_of_their_own()
    {
        var p = AnthropicLlmClient.BuildCreateParams(BuildSonnetRequest());

        Assert.NotNull(p.Tools);
        Assert.Equal(2, p.Tools!.Count);

        var tools = p.Tools.Select(u => (Anthropic.Models.Messages.Tool)u.Value).ToList();
        Assert.Equal(new[] { "read_file", "list_windows" }, tools.Select(t => t.Name));

        // The breakpoint lives on the LAST system block, not on the tools (the single ephemeral
        // marker after system covers the whole tools+system prefix).
        Assert.All(p.Tools, u => Assert.Null(u.CacheControl));

        // The full input_schema element is passed through verbatim.
        var readFile = tools[0];
        Assert.Equal("read_file", readFile.Name);
        Assert.NotNull(readFile.InputSchema);
    }

    [Fact]
    public void Message_blocks_carry_no_cache_control()
    {
        var p = AnthropicLlmClient.BuildCreateParams(BuildSonnetRequest());

        Assert.Equal(3, p.Messages.Count);

        foreach (var msg in p.Messages)
        {
            var content = (IReadOnlyList<ContentBlockParam>)((MessageParamContent)msg.Content).Value;
            Assert.All(content, block => Assert.Null(block.CacheControl));
        }
    }

    [Fact]
    public void Model_maxtokens_thinking_effort_and_tool_choice_map_correctly()
    {
        var p = AnthropicLlmClient.BuildCreateParams(BuildSonnetRequest());

        string model = p.Model;
        Assert.Equal("claude-sonnet-4-6", model);
        Assert.Equal(2048, p.MaxTokens);

        // Adaptive thinking is emitted.
        Assert.NotNull(p.Thinking);
        Assert.IsType<ThinkingConfigAdaptive>(p.Thinking!.Value);

        // Effort maps onto output_config.
        Assert.NotNull(p.OutputConfig);
        string effort = p.OutputConfig!.Effort;
        Assert.Equal("high", effort);

        // Forced tool choice + disable_parallel_tool_use.
        Assert.NotNull(p.ToolChoice);
        var forced = Assert.IsType<ToolChoiceTool>(p.ToolChoice!.Value);
        Assert.Equal("read_file", forced.Name);
        Assert.True(forced.DisableParallelToolUse);
    }

    [Fact]
    public void Assistant_thinking_block_preserves_signature_and_tool_use_round_trips()
    {
        var p = AnthropicLlmClient.BuildCreateParams(BuildSonnetRequest());

        var assistant = p.Messages[1];
        Assert.Equal(Role.Assistant, (Role)assistant.Role);
        var blocks = (IReadOnlyList<ContentBlockParam>)((MessageParamContent)assistant.Content).Value;

        var thinking = Assert.IsType<ThinkingBlockParam>(blocks[0].Value);
        Assert.Equal("Need the window list.", thinking.Thinking);
        Assert.Equal("sig-abc", thinking.Signature);

        var toolUse = Assert.IsType<ToolUseBlockParam>(blocks[1].Value);
        Assert.Equal("tu1", toolUse.ID);
        Assert.Equal("list_windows", toolUse.Name);

        // The user follow-up echoes the tool_result.
        var userResult = (IReadOnlyList<ContentBlockParam>)((MessageParamContent)p.Messages[2].Content).Value;
        var result = Assert.IsType<ToolResultBlockParam>(userResult[0].Value);
        Assert.Equal("tu1", result.ToolUseID);
        Assert.False(result.IsError);
    }

    [Fact]
    public void Haiku_request_with_no_effort_and_thinking_off_emits_no_effort_or_thinking_fields()
    {
        var haiku = new LlmRequest(
            Model: "claude-haiku-4-5",
            System: new[] { new SystemBlock("Distill the requested fields only.", CacheBreakpoint: true) },
            Tools: System.Array.Empty<ToolDescriptor>(),
            Messages: new[] { Turn.User(new TurnText("Summarize this.")) },
            MaxTokens: 512,
            Thinking: ThinkingMode.Off,
            Effort: null);

        var p = AnthropicLlmClient.BuildCreateParams(haiku);

        // No thinking and no output_config/effort for Haiku (it rejects those params).
        Assert.Null(p.Thinking);
        Assert.Null(p.OutputConfig);

        // The single cache breakpoint still lands on the lone (last) system block.
        var system = SystemBlocks(p);
        Assert.Single(system);
        Assert.NotNull(system[0].CacheControl);

        // Default tool choice maps to Auto (never null), so the cached prefix shape stays stable.
        Assert.NotNull(p.ToolChoice);
        Assert.IsType<ToolChoiceAuto>(p.ToolChoice!.Value);
    }
}
