using LogForesight.Web.Services;
using Xunit;

namespace LogForesight.Tests;

/// <summary>「找資料」的日期換算：哪天到哪天由程式算，邊界在週一、週日、月初、跨年。</summary>
public sealed class FindDatesTests
{
    private static DateTime D(string text) => DateTime.ParseExact(text, "yyyy-MM-dd", null);

    [Theory]
    // 上週＝上個週一到週日：今天是週一、週日、跨年、月初
    [InlineData("2026-12-21", "last_week", "2026-12-14", "2026-12-20")]
    [InlineData("2026-12-27", "last_week", "2026-12-14", "2026-12-20")]
    [InlineData("2027-01-01", "last_week", "2026-12-21", "2026-12-27")]
    [InlineData("2027-01-04", "last_week", "2026-12-28", "2027-01-03")]
    [InlineData("2026-06-01", "last_week", "2026-05-25", "2026-05-31")]
    // 進行中的期間到最新一天（昨天）為止；第一天就是今天時到今天
    [InlineData("2026-12-23", "this_week", "2026-12-21", "2026-12-22")]
    [InlineData("2026-12-21", "this_week", "2026-12-21", "2026-12-21")]
    [InlineData("2026-12-27", "this_week", "2026-12-21", "2026-12-26")]
    [InlineData("2026-12-23", "this_month", "2026-12-01", "2026-12-22")]
    [InlineData("2026-12-01", "this_month", "2026-12-01", "2026-12-01")]
    [InlineData("2027-01-01", "last_month", "2026-12-01", "2026-12-31")]
    [InlineData("2028-03-31", "last_month", "2028-02-01", "2028-02-29")]
    [InlineData("2026-12-23", "this_year", "2026-01-01", "2026-12-22")]
    [InlineData("2027-01-01", "last_year", "2026-01-01", "2026-12-31")]
    [InlineData("2027-01-01", "today", "2027-01-01", "2027-01-01")]
    [InlineData("2027-01-01", "yesterday", "2026-12-31", "2026-12-31")]
    [InlineData("2027-01-01", "day_before_yesterday", "2026-12-30", "2026-12-30")]
    public void 日期代碼(string today, string code, string from, string to)
    {
        var day = D(today);
        Assert.Equal(new FindRange(D(from), D(to)), FindDates.Of(code, null, day, day.AddDays(-1)));
    }

    /// <summary>清單裡每個代碼都算得出日期（不限日期除外），新增代碼忘了換算時會紅</summary>
    [Fact]
    public void 清單上的代碼都有換算()
    {
        foreach (var option in FindDates.Codes(unlimited: false))
        {
            var range = FindDates.Of(option.Code, null, D("2026-12-23"), D("2026-12-22"));
            Assert.True(range.From <= range.To, option.Code);
        }
        Assert.Contains(FindDates.Codes(unlimited: true), o => o.Code == FindDates.Unlimited);
        Assert.DoesNotContain(FindDates.Codes(unlimited: false), o => o.Code == FindDates.Unlimited);
    }

    [Theory]
    [InlineData("last_week", 1, "2026-12-14")]
    [InlineData("last_week", 7, "2026-12-20")]
    [InlineData("this_week", 3, "2026-12-23")]
    public void 星期幾搭配本週上週(string code, int weekday, string expected) =>
        Assert.Equal(new FindRange(D(expected), D(expected)), FindDates.Of(code, weekday, D("2026-12-23"), D("2026-12-22")));

    [Fact]
    public void 最近幾天含最新那一天()
    {
        Assert.Equal(new FindRange(D("2026-12-26"), D("2027-01-01")), FindDates.LastDays(7, D("2027-01-01")));
        Assert.Equal(new FindRange(D("2027-01-01"), D("2027-01-01")), FindDates.LastDays(1, D("2027-01-01")));
    }

    [Theory]
    [InlineData("2026-10-05", "2026-10-05", "2026-10-05")]
    [InlineData("2026/10/5", "2026-10-05", "2026-10-05")]
    [InlineData("2026年10月5號", "2026-10-05", "2026-10-05")]
    [InlineData("10/5", "2026-10-05", "2026-10-05")]
    [InlineData("10 月 5 日", "2026-10-05", "2026-10-05")]
    [InlineData("12/25", "2025-12-25", "2025-12-25")]   // 還沒到的月日＝去年那一天
    [InlineData("12/23", "2026-12-23", "2026-12-23")]
    [InlineData("2/29", "2024-02-29", "2024-02-29")]
    [InlineData("10月", "2026-10-01", "2026-10-31")]
    [InlineData("2026年2月", "2026-02-01", "2026-02-28")]
    public void 使用者寫的日期(string text, string from, string to) =>
        Assert.Equal(new FindRange(D(from), D(to)), FindDates.Parse(text, D("2026-12-23")));

    [Theory]
    [InlineData("下次開會那天")]
    [InlineData("13/40")]
    [InlineData("")]
    [InlineData("10/5; DROP TABLE")]
    public void 看不懂的日期回null(string text) => Assert.Null(FindDates.Parse(text, D("2026-12-23")));

    [Theory]
    [InlineData("2026-12-28", "1/3", "2027-01-10", "2027-01-03")]   // 跨年的起訖
    [InlineData("2026-12-28", "1/3", "2026-12-30", "2027-01-03")]   // 跨年而且還沒到
    [InlineData("2026-12-20", "12/25", "2026-12-23", "2026-12-25")] // 訖日還沒到，仍是同一年
    [InlineData("2026-10-08", "10/5", "2026-12-23", "2026-10-05")]  // 起訖顛倒：保留同一年，交給呼叫端說明
    [InlineData("2026-10-08", "4/8", "2026-12-23", "2027-04-08")]   // 跨年最多接到六個月後
    [InlineData("2026-10-08", "4/9", "2026-12-23", "2026-04-09")]   // 再遠就當成起訖顛倒
    public void 結束日期沒寫年份時接在起始日期之後(string start, string text, string today, string expected) =>
        Assert.Equal(D(expected), FindDates.Parse(text, D(today), D(start))!.Value.To);
}
