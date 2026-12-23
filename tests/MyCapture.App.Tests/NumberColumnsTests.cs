using MyCapture.App.Pinning;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class NumberColumnsTests
{
    [Theory]
    [InlineData("0")]
    [InlineData("42")]
    [InlineData(" 1,450,000 ")]
    [InlineData("3.14")]
    [InlineData(".5")]
    [InlineData("0.5")]
    [InlineData("1,234,567.89")]
    [InlineData("-12")]
    [InlineData("\u22125.0")]
    [InlineData("+0.8%")]
    [InlineData("12 %")]
    [InlineData("₩12,900")]
    [InlineData("$ 1,200.50")]
    [InlineData("-$30")]
    [InlineData("€9.99")]
    [InlineData("9.99 €")]
    [InlineData("438,000원")]
    [InlineData("1,200만원")]
    [InlineData("(1,234)")]
    [InlineData("( 1,234 )")]
    [InlineData("△1,234")]
    public void Numbers(string text) => Assert.True(NumberColumns.IsNumber(text));

    [Theory]
    [InlineData("")]
    [InlineData("-")]
    [InlineData("2026-12-23")]
    [InlineData("2026.12.23")]
    [InlineData("12/23")]
    [InlineData("09:30")]
    [InlineData("010-1234-5678")]
    [InlineData("01012345678")]
    [InlineData("0042")]
    [InlineData("00.5")]
    [InlineData("0,123")]
    [InlineData("1234,567")]
    [InlineData("1,23")]
    [InlineData("12,3456")]
    [InlineData("7.1.0")]
    [InlineData("A-102")]
    [InlineData("3개")]
    [InlineData("5 GB")]
    [InlineData("(1,234")]
    [InlineData("1,234)")]
    [InlineData("12-15")]
    [InlineData("#12")]
    [InlineData("5.")]
    [InlineData(".")]
    [InlineData("()")]
    [InlineData("(")]
    public void OtherText(string text) => Assert.False(NumberColumns.IsNumber(text));

    [Theory]
    [InlineData(true, "금액", "1,200", "38,000")]
    [InlineData(true, "1,200", "38,000")]
    [InlineData(true, "금액", "1,200", "", "-", "\u2014", "38,000")]
    [InlineData(false, "금액")]
    [InlineData(false, "금액", "", "")]
    [InlineData(false, "금액", "1,200", "미정")]
    [InlineData(false, "날짜", "2026-12-23", "2026-12-24")]
    [InlineData(false, "연락처", "010-1234-5678")]
    [InlineData(false, "코드", "0012", "0145")]
    public void AColumnIsNumericWhenEverythingUnderItsHeadingIs(bool expected, params string[] cells) =>
        Assert.Equal(expected, NumberColumns.IsNumeric(cells, headingFirst: true));

    [Fact]
    public void ATableThatNamesItsHeadingsHasNoneAmongItsNumbers()
    {
        Assert.False(NumberColumns.IsNumeric(["미정", "1,200"], headingFirst: false));
        Assert.True(NumberColumns.IsNumeric(["", "1,200"], headingFirst: false));
    }

    [Fact]
    public void AVeryLongCellIsNotReadAsANumber() => Assert.False(NumberColumns.IsNumber(new string('9', 1_000_000)));
}
