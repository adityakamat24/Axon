using System.Collections.Generic;
using System.Runtime.Versioning;
using Axon.Actions;
using Axon.Core;
using SpotifyAPI.Web;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// OFFLINE coverage of <see cref="SpotifyService.MapNowPlaying"/>, the PURE mapping from a Spotify
/// <see cref="CurrentlyPlayingContext"/> to the structured <see cref="NowPlayingInfo"/> the Dynamic Island
/// presence UI renders. The mapping touches no client/network, so it is tested directly with hand-built
/// SDK models: it must comma-join multiple artists, surface a null album-art URL when the album exposes no
/// image, and return null when the playing item is not a <see cref="FullTrack"/> (e.g. a podcast episode).
/// NO network is touched.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SpotifyNowPlayingMappingTests
{
    private static FullTrack Track(string name, int durationMs, List<SimpleArtist> artists, SimpleAlbum? album) =>
        new() { Name = name, DurationMs = durationMs, Artists = artists, Album = album! };

    private static SimpleArtist Artist(string name) => new() { Name = name };

    [Fact]
    public void MapNowPlaying_MultipleArtists_JoinedWithCommaAndArtUrlAndProgress()
    {
        var album = new SimpleAlbum
        {
            Images = new List<Image>
            {
                new() { Url = "https://art/first.jpg", Height = 640, Width = 640 },
                new() { Url = "https://art/second.jpg", Height = 300, Width = 300 },
            },
        };
        var playback = new CurrentlyPlayingContext
        {
            Item = Track("Sue Lee", durationMs: 215_000,
                new List<SimpleArtist> { Artist("The 1975"), Artist("Phoebe Bridgers") }, album),
            IsPlaying = true,
            ProgressMs = 42_000,
        };

        NowPlayingInfo? info = SpotifyService.MapNowPlaying(playback);

        Assert.NotNull(info);
        Assert.Equal("Sue Lee", info!.Track);
        Assert.Equal("The 1975, Phoebe Bridgers", info.Artist);
        Assert.Equal("https://art/first.jpg", info.AlbumArtUrl); // the FIRST image
        Assert.True(info.IsPlaying);
        Assert.Equal(42_000, info.ProgressMs);
        Assert.Equal(215_000, info.DurationMs);
    }

    [Fact]
    public void MapNowPlaying_MissingAlbumImage_AlbumArtUrlIsNull()
    {
        // Album present but with no images, and a paused track — art must be null, IsPlaying false.
        var playback = new CurrentlyPlayingContext
        {
            Item = Track("Solo Track", durationMs: 180_000,
                new List<SimpleArtist> { Artist("Lone Artist") },
                new SimpleAlbum { Images = new List<Image>() }),
            IsPlaying = false,
            ProgressMs = 1_000,
        };

        NowPlayingInfo? info = SpotifyService.MapNowPlaying(playback);

        Assert.NotNull(info);
        Assert.Equal("Solo Track", info!.Track);
        Assert.Equal("Lone Artist", info.Artist);
        Assert.Null(info.AlbumArtUrl);
        Assert.False(info.IsPlaying);
    }

    [Fact]
    public void MapNowPlaying_NonTrackItem_ReturnsNull()
    {
        // A podcast EPISODE is an IPlayableItem but not a FullTrack — the island does not render it.
        var playback = new CurrentlyPlayingContext
        {
            Item = new FullEpisode { Name = "Some Podcast Episode", DurationMs = 3_600_000 },
            IsPlaying = true,
            ProgressMs = 120_000,
        };

        Assert.Null(SpotifyService.MapNowPlaying(playback));
    }

    [Fact]
    public void MapNowPlaying_NothingPlaying_ReturnsNull()
    {
        // No playback context at all (GetCurrentPlayback returns null when nothing is playing / no device).
        Assert.Null(SpotifyService.MapNowPlaying(null));
        // A context with no item (rare transient state) also maps to "nothing to show".
        Assert.Null(SpotifyService.MapNowPlaying(new CurrentlyPlayingContext()));
    }
}
