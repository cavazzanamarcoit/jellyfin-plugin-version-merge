using Jellyfin.Plugin.VersionMerge.Core;

namespace Jellyfin.Plugin.VersionMerge.Tests;

public class MergePlannerTests
{
    private static readonly Guid _series = Guid.NewGuid();
    private static readonly PlannerOptions _options = new() { MaxRuntimeDifferencePercent = 25 };

    private static Candidate Episode(int? season, int? episode, int? end = null, string path = "/tv/Serie/file.mkv") => new()
    {
        Id = Guid.NewGuid(),
        Kind = VideoKind.Episode,
        LibraryId = "tv",
        SeriesId = _series,
        SeriesName = "Serie",
        Season = season,
        Episode = episode,
        EpisodeEnd = end,
        Path = path
    };

    private static Candidate Movie(string library = "film", params (string Key, string Value)[] ids) => new()
    {
        Id = Guid.NewGuid(),
        Kind = VideoKind.Movie,
        LibraryId = library,
        Name = "Film",
        ProviderIds = ids.ToDictionary(i => i.Key, i => i.Value)
    };

    private static IReadOnlyList<VersionGroup> Find(params Candidate[] items) => MergePlanner.FindGroups(items, _options);

    [Fact]
    public void SameEpisodeInDifferentFoldersIsGrouped()
    {
        var group = Assert.Single(Find(
            Episode(1, 1, path: "/tv/Serie/S01E01/a 1080p.mkv"),
            Episode(1, 1, path: "/tv/Serie/Altro/b 2160p.mkv"),
            Episode(1, 2)));
        Assert.Equal(2, group.Items.Count);
        Assert.Null(group.SkipReason);
        Assert.Equal("Serie S01E01", group.Title);
    }

    [Fact]
    public void DoubleEpisodeIsNotGroupedWithSingle() => Assert.Empty(Find(Episode(1, 1), Episode(1, 1, 2)));

    [Fact]
    public void DoubleEpisodesAreGroupedTogether() => Assert.Single(Find(Episode(1, 1, 2), Episode(1, 1, 2)));

    [Fact]
    public void ExplicitEndEqualToStartIsASingleEpisode() => Assert.Single(Find(Episode(1, 1), Episode(1, 1, 1)));

    [Fact]
    public void SameNumberInDifferentSeasonsIsNotGrouped() => Assert.Empty(Find(Episode(1, 1), Episode(2, 1)));

    [Fact]
    public void SpecialsAreGrouped() => Assert.Single(Find(Episode(0, 1), Episode(0, 1)));

    [Fact]
    public void EpisodesWithoutNumbersAreIgnored() => Assert.Empty(Find(Episode(null, null), Episode(null, null)));

    [Fact]
    public void MissingNumbersAreReadFromFileName()
        => Assert.Single(Find(Episode(null, null, path: "/tv/Serie/Serie S01E03 - 4K.mkv"), Episode(1, 3)));

    [Fact]
    public void SameSeriesSplitInTwoFoldersIsGroupedById()
    {
        var ids = new Dictionary<string, string> { ["Tvdb"] = "42" };
        Assert.Single(Find(
            Episode(1, 1) with { SeriesId = Guid.NewGuid(), ProviderIds = ids },
            Episode(1, 1) with { SeriesId = Guid.NewGuid(), ProviderIds = ids }));
    }

    [Fact]
    public void RemakesWithSameNameAreNotGrouped()
    {
        Assert.Empty(Find(
            Episode(1, 1) with { SeriesId = Guid.NewGuid(), SeriesYear = 1978 },
            Episode(1, 1) with { SeriesId = Guid.NewGuid(), SeriesYear = 2004 }));
        Assert.Empty(Find(
            Episode(1, 1) with { SeriesId = Guid.NewGuid() },
            Episode(1, 1) with { SeriesId = Guid.NewGuid() }));
    }

    [Fact]
    public void EpisodesWithoutSeriesAreNeverGrouped() => Assert.Empty(Find(
        Episode(1, 1) with { SeriesId = Guid.Empty, SeriesName = string.Empty },
        Episode(1, 1) with { SeriesId = Guid.Empty, SeriesName = string.Empty }));

    [Fact]
    public void MoviesAreGroupedByAnySharedId()
        => Assert.Single(Find(Movie("film", ("Tmdb", "1"), ("Imdb", "tt1")), Movie("film", ("imdb", "TT1"))));

    [Fact]
    public void MoviesWithConflictingIdsAreNotGrouped()
        => Assert.Empty(Find(Movie("film", ("Tmdb", "1"), ("Imdb", "tt1")), Movie("film", ("Tmdb", "2"), ("Imdb", "tt1"))));

    [Fact]
    public void MoviesWithoutIdsAreNotGrouped() => Assert.Empty(Find(Movie(), Movie(), Movie("film", ("Tmdb", "0"))));

    [Fact]
    public void LibrariesAreSeparateUnlessAllowed()
    {
        Candidate[] items = [Movie("film", ("Tmdb", "1")), Movie("film4k", ("Tmdb", "1"))];
        Assert.Empty(MergePlanner.FindGroups(items, _options));
        Assert.Single(MergePlanner.FindGroups(items, _options with { MergeAcrossLibraries = true }));
    }

    [Theory]
    [InlineData(100, 90, 25, false)]
    [InlineData(100, 50, 25, true)]
    [InlineData(100, 50, 0, false)]
    public void RuntimeDifferenceIsChecked(long a, long b, int limit, bool skipped)
    {
        var group = Assert.Single(MergePlanner.FindGroups(
            [Episode(1, 1) with { RunTimeTicks = a }, Episode(1, 1) with { RunTimeTicks = b }],
            new PlannerOptions { MaxRuntimeDifferencePercent = limit }));
        Assert.Equal(skipped, group.SkipReason is not null);
    }

    [Theory]
    [InlineData("/x/Serie S01E02 - 1080p.mkv", 1, 2, null)]
    [InlineData("/x/serie.s01e02-e03.mkv", 1, 2, 3)]
    [InlineData("/x/Serie S01E02E03.mkv", 1, 2, 3)]
    [InlineData("/x/Serie S01E02-03.mkv", 1, 2, 3)]
    [InlineData("/x/Serie S01E02-1080p.mkv", 1, 2, null)]
    [InlineData("/x/Serie S01E02-720p.mkv", 1, 2, null)]
    [InlineData("C:\\x\\Serie S01 E02.mkv", 1, 2, null)]
    public void NumbersAreParsed(string path, int season, int episode, int? end)
        => Assert.Equal((season, episode, end), MergePlanner.ParseNumbers(path));

    [Theory]
    [InlineData("/x/S01E01/senza numero.mkv")]
    [InlineData("/x/Film 1920x1080.mkv")]
    public void UnrelatedNamesAreNotParsed(string path) => Assert.Null(MergePlanner.ParseNumbers(path));
}
