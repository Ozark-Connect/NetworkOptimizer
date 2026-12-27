using FluentAssertions;
using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.Web.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services;

public class PastAuditSearchTests
{
    private static readonly DateTime Moment = new(2026, 12, 3, 14, 5, 0); // a Thursday

    [Theory]
    [InlineData("")]
    [InlineData("dec 3")]
    [InlineData("Dec 3, 2026, 2:05 PM")]
    [InlineData("december 3")]
    [InlineData("3 dec")]
    [InlineData("  Dec   3 2:05")]
    [InlineData("thu")]
    [InlineData("thursday december 3")]
    [InlineData("12/3")]
    [InlineData("12/03/2026")]
    [InlineData("2026-12-03")]
    [InlineData("2:05 pm")]
    public void Finds(string search) => PastAuditSearch.Matches(Terms(DateOrder.MonthFirst), search).Should().BeTrue();

    [Theory]
    [InlineData("dec 4")]
    [InlineData("nov")]
    [InlineData("3/12")]
    [InlineData("05 pm")]
    [InlineData("friday")]
    public void DoesNotFind(string search) => PastAuditSearch.Matches(Terms(DateOrder.MonthFirst), search).Should().BeFalse();

    [Fact]
    public void ASlashDate_FollowsTheViewersOrder()
    {
        PastAuditSearch.Matches(Terms(DateOrder.DayFirst), "3/12").Should().BeTrue();
        PastAuditSearch.Matches(Terms(DateOrder.DayFirst), "12/3").Should().BeFalse();
    }

    private static string Terms(DateOrder order) => PastAuditSearch.Terms(Moment, new DisplayFormat(ClockStyle.TwelveHour, order));
}
