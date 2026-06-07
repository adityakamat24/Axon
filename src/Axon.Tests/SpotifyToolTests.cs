using System.Text.Json;
using Axon.Actions;
using Axon.Core;
using Axon.Safety;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Offline coverage of the seven Tier-2 AppApi Spotify tools (Axon.Actions) — AXON_PRD.md §8 tier 2. The
/// real <see cref="SpotifyService"/> (live OAuth + SpotifyClient) is NEVER exercised here; every test drives
/// the tools against a recording <see cref="StubSpotifyService"/>, so there is no network, no browser, and
/// no token store.
///
/// <para>The headline properties are: (1) every descriptor passes the §12
/// <see cref="CapabilityEnforcer.EnsureScopeConsistent"/> (a tier-2 tool with NetHosts is legitimate) AND a
/// representative input does NOT trip <see cref="CapabilityEnforcer.EnsureWithinScope"/> — proving the field
/// names (query/kind/percent) never collide with the enforcer's path-field classifier (the lessons.md
/// footgun regression); (2) <c>spotify_play</c> forwards the query verbatim and maps the kind; (3) a
/// non-Ok <see cref="SpotifyResult"/> (e.g. NoPremium) becomes an ERROR <see cref="ToolResult"/> carrying
/// the spoken message; (4) the factory yields exactly seven tools, all tier AppApi, none requiring
/// confirmation, none spending money.</para>
/// </summary>
public sealed class SpotifyToolTests
{
    private readonly CapabilityEnforcer _enforcer = new();

    private static JsonElement Input(object obj) => JsonSerializer.SerializeToElement(obj);

    /// <summary>
    /// A recording <see cref="ISpotifyService"/> that captures call arguments and returns a scripted
    /// <see cref="SpotifyResult"/> — no SpotifyClient, no OAuth, no network. Each op records that it was
    /// invoked (and Play records its query/kind) so the tool↔service wiring can be asserted.
    /// </summary>
    private sealed class StubSpotifyService : ISpotifyService
    {
        public SpotifyResult Next = SpotifyResult.Ok("ok");

        public string? LastPlayQuery;
        public string? LastPlayKind;
        public int? LastVolumePercent;
        public string? LastOp;

        public Task<SpotifyResult> PlayAsync(string query, string kind, CancellationToken ct = default)
        {
            LastOp = "play";
            LastPlayQuery = query;
            LastPlayKind = kind;
            return Task.FromResult(Next);
        }

        public Task<SpotifyResult> PauseAsync(CancellationToken ct = default) { LastOp = "pause"; return Task.FromResult(Next); }
        public Task<SpotifyResult> ResumeAsync(CancellationToken ct = default) { LastOp = "resume"; return Task.FromResult(Next); }
        public Task<SpotifyResult> NextAsync(CancellationToken ct = default) { LastOp = "next"; return Task.FromResult(Next); }
        public Task<SpotifyResult> PreviousAsync(CancellationToken ct = default) { LastOp = "previous"; return Task.FromResult(Next); }

        public Task<SpotifyResult> SetVolumeAsync(int percent, CancellationToken ct = default)
        {
            LastOp = "volume";
            LastVolumePercent = percent;
            return Task.FromResult(Next);
        }

        public Task<SpotifyResult> NowPlayingAsync(CancellationToken ct = default) { LastOp = "now_playing"; return Task.FromResult(Next); }

        public Task<NowPlayingInfo?> GetNowPlayingAsync(CancellationToken ct = default)
        {
            LastOp = "get_now_playing";
            return Task.FromResult<NowPlayingInfo?>(null);
        }
    }

    // ── Factory shape: 7 tools, all AppApi, none confirm, none spend money ─────────────

    [Fact]
    public void Factory_CreatesAllSeven_AtAppApiTier_NoneConfirm_NoneSpendMoney()
    {
        IReadOnlyList<ITool> tools = SpotifyToolFactory.CreateAll(new StubSpotifyService());

        Assert.Equal(7, tools.Count);
        Assert.All(tools, t => Assert.Equal(ToolTier.AppApi, t.Descriptor.Tier));
        Assert.All(tools, t => Assert.False(t.Descriptor.Scope.RequiresConfirmation));
        Assert.All(tools, t => Assert.False(t.Descriptor.Scope.SpendsMoney));
        // A NetHosts-only scope is NOT dangerous (no money, no FsWrite), so these register without the gate.
        Assert.All(tools, t => Assert.False(t.Descriptor.Scope.IsDangerous));

        var names = tools.Select(t => t.Descriptor.Name).ToArray();
        Assert.Equal(
            new[]
            {
                "spotify_play", "spotify_pause", "spotify_resume", "spotify_next",
                "spotify_previous", "spotify_set_volume", "spotify_now_playing",
            },
            names);
    }

    // ── Scope declaration: the two Spotify hosts, no filesystem ────────────────────────

    [Fact]
    public void EveryTool_DeclaresSpotifyHosts_AndNoFilesystemScope()
    {
        IReadOnlyList<ITool> tools = SpotifyToolFactory.CreateAll(new StubSpotifyService());

        foreach (ITool tool in tools)
        {
            CapabilityScope scope = tool.Descriptor.Scope;
            Assert.Equal(new[] { "api.spotify.com", "accounts.spotify.com" }, scope.NetHosts);
            Assert.Empty(scope.FsRead);
            Assert.Empty(scope.FsWrite);
            // now_playing returns first-party playback metadata Axon asked Spotify for — trusted, not untrusted.
            Assert.False(scope.TouchesUntrustedContent);
        }
    }

    // ── §12 layer 1: descriptors are scope-consistent AND inputs don't collide with the path classifier ─

    [Fact]
    public void EveryDescriptor_PassesScopeConsistency_AndRepresentativeInputs_StayWithinScope()
    {
        IReadOnlyList<ITool> tools = SpotifyToolFactory.CreateAll(new StubSpotifyService());
        var byName = tools.ToDictionary(t => t.Descriptor.Name, t => t.Descriptor);

        // A representative input per tool. spotify_play carries a query that LOOKS path-ish on purpose
        // (drive letter + slashes) to prove the 'query' field name is NOT classified as a path argument.
        var inputs = new Dictionary<string, object>
        {
            ["spotify_play"] = new { query = @"C:\not\a\path but a song title", kind = "playlist" },
            ["spotify_pause"] = new { },
            ["spotify_resume"] = new { },
            ["spotify_next"] = new { },
            ["spotify_previous"] = new { },
            ["spotify_set_volume"] = new { percent = 40 },
            ["spotify_now_playing"] = new { },
        };

        foreach (ITool tool in tools)
        {
            ToolDescriptor d = tool.Descriptor;

            // (a) Registration-time least-privilege check: a tier-2 tool with NetHosts is consistent.
            _enforcer.EnsureScopeConsistent(d);

            // (b) Call-time confinement: NONE of the Spotify fields (query/kind/percent) are treated as a
            // path argument, so EnsureWithinScope does NOT throw even though the tools declare no FsRead/Write.
            _enforcer.EnsureWithinScope(d, Input(inputs[d.Name]));
        }
    }

    // ── spotify_play forwards the query verbatim + maps the kind ───────────────────────

    [Fact]
    public async Task SpotifyPlay_ForwardsQueryVerbatim_AndMapsKind()
    {
        var stub = new StubSpotifyService { Next = SpotifyResult.Ok("Playing Yesterday by The Beatles.") };
        var tool = new SpotifyPlayTool(stub);

        ToolResult r = await tool.ExecuteAsync("tu_play",
            Input(new { query = "Yesterday by The Beatles", kind = "track" }));

        Assert.False(r.IsError);
        Assert.Equal("Playing Yesterday by The Beatles.", r.Content);
        Assert.Equal("Yesterday by The Beatles", stub.LastPlayQuery); // verbatim, untouched
        Assert.Equal("track", stub.LastPlayKind);
    }

    [Fact]
    public async Task SpotifyPlay_DefaultsKindToTrack_WhenKindOmitted()
    {
        var stub = new StubSpotifyService();
        var tool = new SpotifyPlayTool(stub);

        await tool.ExecuteAsync("tu_play", Input(new { query = "lofi beats" }));

        Assert.Equal("lofi beats", stub.LastPlayQuery);
        Assert.Equal("track", stub.LastPlayKind);
    }

    [Fact]
    public async Task SpotifyPlay_PassesPlaylistKind_ForAMoodQuery()
    {
        var stub = new StubSpotifyService();
        var tool = new SpotifyPlayTool(stub);

        await tool.ExecuteAsync("tu_play",
            Input(new { query = "something low energy and instrumental", kind = "playlist" }));

        Assert.Equal("something low energy and instrumental", stub.LastPlayQuery);
        Assert.Equal("playlist", stub.LastPlayKind);
    }

    // ── A non-Ok result becomes a ToolResult error carrying the spoken message ──────────

    [Fact]
    public async Task NoPremiumResult_BecomesErrorToolResult_WithSpokenMessage()
    {
        const string spoken = "You'll need Spotify Premium to control playback.";
        var stub = new StubSpotifyService { Next = new SpotifyResult(SpotifyStatus.NoPremium, spoken) };
        var tool = new SpotifyPauseTool(stub);

        ToolResult r = await tool.ExecuteAsync("tu_pause", Input(new { }));

        Assert.True(r.IsError);
        Assert.Equal(spoken, r.Content);          // the spoken message is relayed verbatim
        Assert.False(r.ContentIsUntrusted);
        Assert.Equal("pause", stub.LastOp);
    }

    [Fact]
    public async Task NotConnectedResult_BecomesErrorToolResult_WithConnectHint()
    {
        const string spoken = "Connect Spotify from the tray menu first.";
        var stub = new StubSpotifyService { Next = new SpotifyResult(SpotifyStatus.NotConnected, spoken) };
        var tool = new SpotifyNowPlayingTool(stub);

        ToolResult r = await tool.ExecuteAsync("tu_np", Input(new { }));

        Assert.True(r.IsError);
        Assert.Equal(spoken, r.Content);
    }

    // ── Ok results map to a successful ToolResult; the right op is invoked ───────────────

    [Fact]
    public async Task EveryOk_BecomesSuccessfulToolResult_AndInvokesItsOp()
    {
        async Task Check(ITool tool, string expectedOp)
        {
            var stub = (StubSpotifyService)GetService(tool);
            stub.Next = SpotifyResult.Ok("done");
            ToolResult r = await tool.ExecuteAsync("tu", Input(MinimalInputFor(tool.Descriptor.Name)));
            Assert.False(r.IsError);
            Assert.Equal("done", r.Content);
            Assert.Equal(expectedOp, stub.LastOp);
        }

        await Check(new SpotifyPauseTool(new StubSpotifyService()), "pause");
        await Check(new SpotifyResumeTool(new StubSpotifyService()), "resume");
        await Check(new SpotifyNextTool(new StubSpotifyService()), "next");
        await Check(new SpotifyPreviousTool(new StubSpotifyService()), "previous");
        await Check(new SpotifyNowPlayingTool(new StubSpotifyService()), "now_playing");
    }

    // ── set_volume forwards the percent; a missing percent is a clean error (no op invoked) ─

    [Fact]
    public async Task SpotifySetVolume_ForwardsPercent()
    {
        var stub = new StubSpotifyService();
        var tool = new SpotifySetVolumeTool(stub);

        ToolResult r = await tool.ExecuteAsync("tu_vol", Input(new { percent = 65 }));

        Assert.False(r.IsError);
        Assert.Equal(65, stub.LastVolumePercent);
        Assert.Equal("volume", stub.LastOp);
    }

    [Fact]
    public async Task SpotifySetVolume_MissingPercent_IsCleanError_NoOpInvoked()
    {
        var stub = new StubSpotifyService();
        var tool = new SpotifySetVolumeTool(stub);

        ToolResult r = await tool.ExecuteAsync("tu_vol", Input(new { }));

        Assert.True(r.IsError);
        Assert.Null(stub.LastVolumePercent); // the service was never called
        Assert.Null(stub.LastOp);
    }

    // ── helpers ──────────────────────────────────────────────────────────────────────

    /// <summary>Reflectively reads the private _spotify field so the per-tool stub can be asserted on.</summary>
    private static ISpotifyService GetService(ITool tool)
    {
        var field = tool.GetType().GetField("_spotify",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        return (ISpotifyService)field.GetValue(tool)!;
    }

    private static object MinimalInputFor(string toolName) => toolName switch
    {
        "spotify_play" => new { query = "anything" },
        "spotify_set_volume" => new { percent = 50 },
        _ => new { },
    };
}
