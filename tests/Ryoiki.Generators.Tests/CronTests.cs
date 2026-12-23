using Cronos;
using Ryoiki.Generators.Parsing;

namespace Ryoiki.Generators.Tests;

public sealed class CronTests
{
    /// <summary>The compile-time check must agree with the library that runs the expression.</summary>
    [Theory]
    [InlineData("0 3 * * *")]
    [InlineData("*/0 * * * *")]
    [InlineData("*/59 * * * *")]
    [InlineData("*/60 * * * *")]
    [InlineData("5/10 * * * *")]
    [InlineData("22-2 * * * *")]
    [InlineData("1,2,30-40/5 * * * *")]
    [InlineData("1,,2 * * * *")]
    [InlineData("1- * * * *")]
    [InlineData("*,5 * * * *")]
    [InlineData("*-5 * * * *")]
    [InlineData("-1 * * * *")]
    [InlineData("+1 * * * *")]
    [InlineData("05 * * * *")]
    [InlineData("005 * * * *")]
    [InlineData("60 * * * *")]
    [InlineData("99 99 * * *")]
    [InlineData("0 24 * * *")]
    [InlineData("0 0 0 * *")]
    [InlineData("0 0 32 * *")]
    [InlineData("0 0 */32 * *")]
    [InlineData("0 0 L * *")]
    [InlineData("0 0 LW * *")]
    [InlineData("0 0 L-3 * *")]
    [InlineData("0 0 L-3W * *")]
    [InlineData("0 0 L-40 * *")]
    [InlineData("0 0 15W * *")]
    [InlineData("0 0 32W * *")]
    [InlineData("0 0 1W,31 * *")]
    [InlineData("0 0 31,1W * *")]
    [InlineData("0 0 L,5 * *")]
    [InlineData("0 0 5,L * *")]
    [InlineData("0 0 LW,5 * *")]
    [InlineData("0 0 * * 5L,1")]
    [InlineData("0 0 * * 1,5L")]
    [InlineData("0 0 * * MON#2,3")]
    [InlineData("0 0 * * 3,MON#2")]
    [InlineData("0 0 * 13 *")]
    [InlineData("0 0 ? JAN-mar ?")]
    [InlineData("0 0 * JANUARY *")]
    [InlineData("0 0 * * 7")]
    [InlineData("0 0 * * 8")]
    [InlineData("0 0 * * */8")]
    [InlineData("0 0 * * 5L")]
    [InlineData("0 0 * * MON#2")]
    [InlineData("0 0 * * MON#6")]
    [InlineData("0 0 * * SUN-TUE/2")]
    [InlineData("0 0 * * MON-FRI")]
    [InlineData("0 0 * * FOO")]
    [InlineData("* * * *")]
    [InlineData("0 0 0 * * *")]
    [InlineData("")]
    public void The_check_agrees_with_cronos(string expression) =>
        Assert.Equal(CronExpression.TryParse(expression, out _), CronParser.Problem(expression) is null);

    [Fact]
    public void A_day_that_no_given_month_has_is_found()
    {
        string[] days =
        [
            "*", "?", "1", "28", "29", "30", "31", "30,31", "31,5", "30-31", "29-31", "31-2", "30/1", "31/2", "*/30", "28-31/3",
            "28-31/2", "L", "LW", "L-1", "L-28", "L-29", "L-30", "L-30W", "15W", "30W", "31W",
        ];
        string[] months = ["*", "?", "2", "FEB", "4", "apr,jun", "2,4", "2,12", "2/12", "2/2", "2-3", "4-6/2", "11-2", "11-2/3", "*/3", "9,11"];
        var from = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        Assert.All(days.SelectMany(day => months.Select(month => $"0 0 {day} {month} *")), expression =>
            Assert.Equal(CronExpression.Parse(expression).GetNextOccurrence(from) is null, CronParser.Problem(expression) is not null));
    }
}
