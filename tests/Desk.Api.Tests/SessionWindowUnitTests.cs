using Desk.Api.Positions;
using Desk.Data.Catalog;
using Desk.Data.Grid;

namespace Desk.Api.Tests;

/// <summary>#661: which dates read the session relation, and how long their responses are cached.</summary>
public sealed class SessionWindowUnitTests
{
    private static readonly DateOnly Latest = new(2026, 10, 6);
    private static readonly DateOnly Prior = new(2026, 10, 5);
    private static readonly DateOnly Older = new(2026, 9, 8);
    private static readonly DateTimeOffset Batch = new(2026, 10, 7, 10, 30, 0, TimeSpan.Zero);

    private static MetaSnapshot Meta(IReadOnlyList<DateOnly>? wide) =>
        new MetaSnapshot([], null, [Latest, Prior, Older], "v", [], Batch, Batch) { WideAsOfDates = wide };

    [Fact]
    public void A_wide_date_reads_the_snapshot_until_the_batch()
    {
        var meta = Meta([Latest, Prior]);
        Assert.Null(meta.HistoryFor(Latest));
        Assert.Null(meta.HistoryFor(Prior));
        Assert.Equal(Batch, meta.ExpiresFor(Latest));
        Assert.Equal("", meta.CacheTag(Prior));
    }

    [Fact]
    public void An_older_session_reads_the_relation_on_the_latest_wide_date_and_is_kept_until_evicted()
    {
        var meta = Meta([Latest, Prior]);
        Assert.Equal(new SessionBase(Latest, new DateOnly(2026, 9, 4)), meta.HistoryFor(Older));
        Assert.Equal(DateTimeOffset.MaxValue, meta.ExpiresFor(Older));
        Assert.Equal("@2026-10-06", meta.CacheTag(Older));
    }

    [Fact]
    public void Without_wide_dates_or_for_an_unlisted_date_nothing_reads_the_relation()
    {
        Assert.Null(Meta(null).HistoryFor(Older));
        Assert.Null(Meta([]).HistoryFor(Older));
        Assert.Null(Meta([Latest, Prior]).HistoryFor(new DateOnly(2026, 9, 7)));
    }

    [Theory]
    [InlineData("Daily", ColumnHistory.Daily)]
    [InlineData("Static", ColumnHistory.Static)]
    [InlineData("Latest", ColumnHistory.Latest)]
    [InlineData("daily", ColumnHistory.Latest)]
    [InlineData("1", ColumnHistory.Latest)]
    [InlineData(null, ColumnHistory.Latest)]
    public void An_unknown_catalog_history_reads_as_latest_only(string? value, ColumnHistory expected) =>
        Assert.Equal(expected, MetaRepository.ParseHistory(value));
}
