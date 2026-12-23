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
}
