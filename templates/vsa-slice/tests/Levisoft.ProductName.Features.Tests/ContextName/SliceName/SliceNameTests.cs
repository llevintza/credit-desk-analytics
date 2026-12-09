using Levisoft.ProductName.Features.ContextName.SliceName;
using Levisoft.ProductName.SharedKernel;

namespace Levisoft.ProductName.Features.Tests.ContextName.SliceName;

// Mirrors the slice path. Validator tests are pure; the handler test runs on the Testcontainers Postgres fixture
// (never skipped). Portfolio-owned slices also need the ADR-0021 pair: a single-portfolio scope sees only that
// portfolio, and an empty scope returns 0 rows.
public sealed class SliceNameTests
{
#if (isQuery)
    [Theory]
    [InlineData(0, 0)]
    [InlineData(-1, 100)]
    [InlineData(0, 501)]
    public void Validator_rejects_out_of_range_paging(int offset, int take) =>
        Assert.NotNull(SliceNameValidator.Validate(new SliceNameQuery(offset, take)));

    [Fact]
    public void Validator_accepts_the_defaults() =>
        Assert.Null(SliceNameValidator.Validate(new SliceNameQuery()));
#else
    [Theory]
    [InlineData(0, 10)]
    [InlineData(1, -1)]
    public void Validator_rejects_a_bad_command(long id, decimal amount) =>
        Assert.NotNull(SliceNameValidator.Validate(new SliceNameCommand(id, amount)));

    [Fact]
    public void Validator_accepts_a_valid_command() =>
        Assert.Null(SliceNameValidator.Validate(new SliceNameCommand(1, 10m)));
#endif

    // Fails until written: replace with the handler test on the Postgres fixture (scoped and empty-scope cases).
    // Never mark it Skip: a skipped test fails the review gate (clause 1).
    [Fact]
    public void Handler_applies_the_portfolio_scope_in_sql() =>
        Assert.Fail($"Write the {nameof(SliceNameHandler)} test: a single-portfolio {nameof(PortfolioScope)} sees only that portfolio; an empty one returns 0 rows.");
#if (isCommand)

    // Fails until written (ADR-0021, ADR-0036 §2), the cross-portfolio case: seed an aggregate in portfolio 9, call the
    // handler for its Id with a scope entitled only to portfolio 7, and assert NotFound and that the row in portfolio 9
    // is unchanged in the database. Repeat with an empty scope.
    [Fact]
    public void Handler_returns_NotFound_and_changes_nothing_for_an_aggregate_outside_the_scope() =>
        Assert.Fail($"Write the out-of-scope {nameof(SliceNameHandler)} test: entitled to 7, row in 9 returns NotFound and changes nothing.");
#endif
}
