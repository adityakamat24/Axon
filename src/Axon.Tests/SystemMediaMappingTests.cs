using System;
using System.Runtime.Versioning;
using System.Threading.Tasks;
using Axon.Core;
using Axon.Perception;
using Windows.Media.Control;
using Xunit;
using GsmtcPlaybackStatus = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;

namespace Axon.Tests;

/// <summary>
/// OFFLINE coverage of <see cref="SystemMediaService.MapSnapshot"/> — the PURE mapping from raw Windows
/// System Media Transport Controls (SMTC) session-property values to the shared
/// <see cref="Axon.Core.NowPlayingInfo"/> the Dynamic Island renders. The mapper touches no WinRT session
/// object and no I/O (the thumbnail is already decoded to a <c>byte[]</c> by the caller), so it is unit-tested
/// directly with hand-built values. It must: surface IsPlaying ONLY for the Playing status; convert the
/// Position/EndTime TimeSpans to non-negative progress/duration milliseconds; expose the album-art BYTES
/// (never a URL — SMTC has none); and return null when there is no usable title. NO real media session is
/// touched here; the live-session smoke test below is gated behind an env var so CI stays offline.
/// </summary>
[SupportedOSPlatform("windows10.0.22000.0")]
public sealed class SystemMediaMappingTests
{
    [Fact]
    public void MapSnapshot_Playing_WithArtAndTimeline_MapsAllFields()
    {
        var art = new byte[] { 0x89, 0x50, 0x4E, 0x47 }; // a few stand-in PNG-magic bytes

        NowPlayingInfo? info = SystemMediaService.MapSnapshot(
            title: "Bohemian Rhapsody",
            artist: "Queen",
            status: GsmtcPlaybackStatus.Playing,
            position: TimeSpan.FromSeconds(42),
            endTime: TimeSpan.FromSeconds(355),
            albumArt: art);

        Assert.NotNull(info);
        Assert.Equal("Bohemian Rhapsody", info!.Track);
        Assert.Equal("Queen", info.Artist);
        Assert.True(info.IsPlaying);
        Assert.Equal(42_000, info.ProgressMs);
        Assert.Equal(355_000, info.DurationMs);
        Assert.Null(info.AlbumArtUrl);          // SMTC supplies bytes, never a URL
        Assert.Same(art, info.AlbumArt);        // the exact bytes flow through untouched
    }

    [Theory]
    [InlineData(GsmtcPlaybackStatus.Paused)]
    [InlineData(GsmtcPlaybackStatus.Stopped)]
    [InlineData(GsmtcPlaybackStatus.Closed)]
    [InlineData(GsmtcPlaybackStatus.Changing)]
    [InlineData(GsmtcPlaybackStatus.Opened)]
    public void MapSnapshot_NonPlayingStatus_IsPlayingFalse(GsmtcPlaybackStatus status)
    {
        NowPlayingInfo? info = SystemMediaService.MapSnapshot(
            title: "A Track",
            artist: "An Artist",
            status: status,
            position: TimeSpan.Zero,
            endTime: TimeSpan.FromMinutes(3),
            albumArt: null);

        Assert.NotNull(info);
        Assert.False(info!.IsPlaying); // only Playing maps to true
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void MapSnapshot_NoTitle_ReturnsNull(string? title)
    {
        // A session with no usable media title is "nothing playing" for the island.
        Assert.Null(SystemMediaService.MapSnapshot(
            title: title,
            artist: "irrelevant",
            status: GsmtcPlaybackStatus.Playing,
            position: TimeSpan.Zero,
            endTime: TimeSpan.Zero,
            albumArt: null));
    }

    [Fact]
    public void MapSnapshot_NegativeTimeline_ClampsToZero()
    {
        // Some sources briefly report a negative/garbage timeline during a track switch; clamp to >= 0 so the
        // progress bar never goes haywire.
        NowPlayingInfo? info = SystemMediaService.MapSnapshot(
            title: "Edge Case",
            artist: "",
            status: GsmtcPlaybackStatus.Playing,
            position: TimeSpan.FromSeconds(-5),
            endTime: TimeSpan.FromSeconds(-1),
            albumArt: Array.Empty<byte>()); // empty art is treated as no art

        Assert.NotNull(info);
        Assert.Equal(0, info!.ProgressMs);
        Assert.Equal(0, info.DurationMs);
        Assert.Equal(string.Empty, info.Artist);
        Assert.Null(info.AlbumArt); // zero-length bytes normalise to null (nothing to render)
    }

    [Fact]
    public void MapSnapshot_TrimsTitleAndArtistWhitespace()
    {
        NowPlayingInfo? info = SystemMediaService.MapSnapshot(
            title: "  Trimmed Title  ",
            artist: "  Trimmed Artist  ",
            status: GsmtcPlaybackStatus.Paused,
            position: TimeSpan.Zero,
            endTime: TimeSpan.Zero,
            albumArt: null);

        Assert.NotNull(info);
        Assert.Equal("Trimmed Title", info!.Track);
        Assert.Equal("Trimmed Artist", info.Artist);
    }

    [Fact]
    public void MapSnapshot_OmittedControlFlags_DefaultToFalse()
    {
        // The original 6-arg call site (no control args) must still compile AND report every capability as
        // unavailable — the island then renders inert controls rather than wrongly-live ones.
        NowPlayingInfo? info = SystemMediaService.MapSnapshot(
            title: "No Controls",
            artist: "Someone",
            status: GsmtcPlaybackStatus.Playing,
            position: TimeSpan.Zero,
            endTime: TimeSpan.FromMinutes(3),
            albumArt: null);

        Assert.NotNull(info);
        Assert.False(info!.CanPlayPause);
        Assert.False(info.CanNext);
        Assert.False(info.CanPrevious);
        Assert.False(info.CanSeek);
    }

    [Fact]
    public void MapSnapshot_FullControls_PopulatesEveryCanFlag()
    {
        NowPlayingInfo? info = SystemMediaService.MapSnapshot(
            title: "Fully Controllable",
            artist: "Band",
            status: GsmtcPlaybackStatus.Playing,
            position: TimeSpan.FromSeconds(10),
            endTime: TimeSpan.FromSeconds(200),
            albumArt: null,
            canPlay: true,
            canPause: false,
            canNext: true,
            canPrevious: true,
            canSeek: true);

        Assert.NotNull(info);
        Assert.True(info!.CanPlayPause); // canPlay OR canPause
        Assert.True(info.CanNext);
        Assert.True(info.CanPrevious);
        Assert.True(info.CanSeek);
    }

    [Theory]
    [InlineData(false, false, false)] // neither toggle available → no play/pause
    [InlineData(true, false, true)]   // only play available (paused state)
    [InlineData(false, true, true)]   // only pause available (playing state)
    [InlineData(true, true, true)]    // both reported
    public void MapSnapshot_CanPlayPause_IsOrOfPlayAndPause(bool canPlay, bool canPause, bool expected)
    {
        // SMTC surfaces IsPlayEnabled / IsPauseEnabled separately depending on the current state; the island
        // needs a single "can I toggle?" bit, which is their OR.
        NowPlayingInfo? info = SystemMediaService.MapSnapshot(
            title: "Toggle",
            artist: "",
            status: GsmtcPlaybackStatus.Paused,
            position: TimeSpan.Zero,
            endTime: TimeSpan.Zero,
            albumArt: null,
            canPlay: canPlay,
            canPause: canPause);

        Assert.NotNull(info);
        Assert.Equal(expected, info!.CanPlayPause);
    }

    [Theory]
    [InlineData(0L, 0L)]
    [InlineData(1L, 10_000L)]              // 1 ms = 10,000 ticks (100 ns each)
    [InlineData(42_000L, 420_000_000L)]    // 42 s
    [InlineData(-5L, 0L)]                  // negative scrub clamps to 0
    public void MsToTicks_ConvertsMillisecondsToHundredNanosecondTicks(long ms, long expectedTicks)
    {
        Assert.Equal(expectedTicks, SystemMediaService.MsToTicks(ms));
    }

    /// <summary>
    /// GATED live smoke test (mirrors the project's live-sandbox/Anthropic pattern): a NO-OP unless the env var
    /// AXON_LIVE_MEDIA is set, so CI never depends on a real playing media session. When set, it actually spins
    /// up the SMTC manager via <see cref="SystemMediaService.InitAsync"/> and confirms it initialises + disposes
    /// without throwing (and, if something is playing, that a snapshot can be pushed). Run deliberately, with a
    /// media app playing:  AXON_LIVE_MEDIA=1 dotnet test --filter LiveMedia_InitDoesNotThrow
    /// </summary>
    [Fact]
    public async Task LiveMedia_InitDoesNotThrow()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AXON_LIVE_MEDIA")))
            return; // no live flag → no-op (keeps CI offline and deterministic)

        NowPlayingInfo? captured = null;
        using var media = new SystemMediaService();
        media.Changed += info => captured = info;

        await media.InitAsync(); // must never throw, regardless of whether anything is playing
        // No assertion on `captured` — it depends on whether a session is active. The point is: it runs clean.
        _ = captured;
    }
}
