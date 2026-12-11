using System;
using ConnectNet.Validation.Cel.Runtime;
using Xunit;

namespace ConnectNet.Tests.Cel;

public class TimeZonesTests
{
    private static EvalContext Context(long budget = 1_000_000) => new(Activation.Empty, 0, budget);

    [Theory]
    [InlineData("Asia/Tokyo", 9)]
    [InlineData("America/Argentina/Buenos_Aires", -3)]
    [InlineData("America/Port-au-Prince", -5)]
    [InlineData("Etc/GMT+5", -5)]
    [InlineData("US/Central", -6)]
    [InlineData("Japan", 9)]
    public void Name_ResolvesToItsZone(string name, int januaryOffsetHours)
    {
        var zone = TimeZones.Find(Context(), name);

        Assert.NotNull(zone);
        Assert.Equal(TimeSpan.FromHours(januaryOffsetHours), zone!.GetUtcOffset(new DateTime(2026, 1, 5, 3, 0, 0, DateTimeKind.Utc)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("/")]
    [InlineData("Asia//Tokyo")]
    [InlineData("Asia///Tokyo")]
    [InlineData("/Asia/Tokyo")]
    [InlineData("Asia/Tokyo/")]
    [InlineData("Asia/./Tokyo")]
    [InlineData("./Asia/Tokyo")]
    [InlineData("Asia/../Asia/Tokyo")]
    [InlineData(" Asia/Tokyo")]
    [InlineData("Asia/Tokyo ")]
    [InlineData("Asia\\Tokyo")]
    [InlineData("Asia/Tokyo\0")]
    [InlineData("Asia/T\u014Dky\u014D")]
    [InlineData("Tokyo Standard Time")]
    [InlineData("/etc/hostname")]
    public void TextThatIsNotAName_IsNotLookedUp(string text)
    {
        var ctx = Context();

        Assert.False(TimeZones.IsName(text));
        Assert.Null(TimeZones.Find(ctx, text));
        Assert.Equal(1_000_000, ctx.Remaining);
    }

    [Fact]
    public void NameThatDoesNotResolve_IsChargedEveryTime()
    {
        var ctx = Context();

        Assert.Null(TimeZones.Find(ctx, "No/Such_Zone"));
        Assert.Null(TimeZones.Find(ctx, "No/Such_Zone"));

        Assert.Equal(1_000_000 - 2 * TimeZones.ResolveCost, ctx.Remaining);
    }

    [Fact]
    public void NameThatResolves_IsChargedOnce()
    {
        TimeZones.Find(Context(), "Europe/Paris");
        var ctx = Context();

        Assert.NotNull(TimeZones.Find(ctx, "Europe/Paris"));

        Assert.Equal(1_000_000, ctx.Remaining);
    }

    [Fact]
    public void NamesThatDoNotResolve_RunOutOfBudget()
    {
        var ctx = Context(budget: 3 * TimeZones.ResolveCost);
        for (int i = 0; i < 3; i++)
        {
            Assert.Null(TimeZones.Find(ctx, "No/Zone" + i));
        }

        Assert.Throws<CelEvaluationException>(() => TimeZones.Find(ctx, "No/Zone3"));
    }
}
