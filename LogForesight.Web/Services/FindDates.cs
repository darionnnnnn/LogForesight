using System.Globalization;

namespace LogForesight.Web.Services;

/// <summary>一段日期，含頭尾兩天</summary>
public readonly record struct FindRange(DateTime From, DateTime To);

/// <summary>
/// 「找資料」的日期換算：代碼與使用者寫的日期 → 哪天到哪天。全部是查表與日曆計算，不解讀句子。
/// <c>latest</c> 是該頁最新一天有資料的日子（問題查詢到昨天、稽核到今天），進行中的期間算到那一天為止。
/// </summary>
internal static class FindDates
{
    public const string Unlimited = "all";
    public const string ThisWeek = "this_week";
    public const string LastWeek = "last_week";
    public const string LastYear = "last_year";

    /// <summary>「最近 N 天」的上限</summary>
    public const int MaxLastDays = 366;

    /// <summary>沒寫年份的日期往前找幾年（2 月 29 日最久要隔 8 年）</summary>
    private const int YearsBack = 8;

    /// <summary>沒寫年份的結束日期最多接在起始日期之後幾個月；再遠就是起訖寫反了</summary>
    private const int MaxMonthsAfterStart = 6;

    private static readonly FindOption[] RangeCodes =
    {
        new("today", "今天", "今天"),
        new("yesterday", "昨天", "昨天"),
        new("day_before_yesterday", "前天", "前天"),
        new(ThisWeek, "本週", "這個禮拜"),
        new(LastWeek, "上週", "上個禮拜，週一到週日"),
        new("this_month", "本月", "這個月"),
        new("last_month", "上月", "上個月整個月"),
        new("this_year", "今年", "今年"),
        new(LastYear, "去年", "去年整年")
    };

    public static bool IsMonthOrYear(string code) => code is "this_month" or "last_month" or "this_year" or LastYear;

    public static IReadOnlyList<FindOption> Codes(bool unlimited) => unlimited
        ? RangeCodes.Append(new FindOption(Unlimited, "不限日期", "全部期間、從以前到現在")).ToList()
        : RangeCodes;

    /// <summary><paramref name="weekday"/> 為 1（週一）到 7（週日），只搭配本週與上週</summary>
    public static FindRange Of(string code, int? weekday, DateTime today, DateTime latest)
    {
        var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        var month = new DateTime(today.Year, today.Month, 1);
        var year = new DateTime(today.Year, 1, 1);
        if (weekday is { } day && code is ThisWeek or LastWeek)
        {
            var date = (code == LastWeek ? monday.AddDays(-7) : monday).AddDays(day - 1);
            return new FindRange(date, date);
        }

        return code switch
        {
            "today" => new FindRange(today, today),
            "yesterday" => new FindRange(today.AddDays(-1), today.AddDays(-1)),
            "day_before_yesterday" => new FindRange(today.AddDays(-2), today.AddDays(-2)),
            ThisWeek => UpTo(monday, today, latest),
            LastWeek => new FindRange(monday.AddDays(-7), monday.AddDays(-1)),
            "this_month" => UpTo(month, today, latest),
            "last_month" => new FindRange(month.AddMonths(-1), month.AddDays(-1)),
            "this_year" => UpTo(year, today, latest),
            LastYear => new FindRange(year.AddYears(-1), year.AddDays(-1)),
            _ => throw new ArgumentOutOfRangeException(nameof(code), code, "沒有這個日期代碼")
        };
    }

    public static FindRange LastDays(int days, DateTime latest) => new(latest.AddDays(1 - days), latest);

    /// <summary>期間的第一天就是今天時（週一說本週、1 號說本月），最新一天在期間之前，改到今天為止</summary>
    private static FindRange UpTo(DateTime from, DateTime today, DateTime latest) => new(from, from <= latest ? latest : today);

    private static readonly string[] DayFormats = { "yyyy-M-d", "yyyy/M/d", "yyyy.M.d", "yyyy年M月d日", "yyyy年M月d號", "yyyyMMdd" };
    private static readonly string[] MonthFormats = { "yyyy-M", "yyyy/M", "yyyy年M月", "yyyy年M月份" };
    private static readonly string[] YearlessDayFormats = { "M-d", "M/d", "M.d", "M月d日", "M月d號", "M月d" };
    private static readonly string[] YearlessMonthFormats = { "M月", "M月份" };

    /// <summary>
    /// 使用者寫的日期 → 那一天，或那個月的第一天到最後一天。沒寫年份時取 <paramref name="notAfter"/> 以前最近的一次；
    /// 給了 <paramref name="notBefore"/>（起始日期）時，改取它以後最近的一次，「12/28 到 1/3」才會落在下一年，還沒到的也算。看不懂回 null。
    /// </summary>
    public static FindRange? Parse(string text, DateTime notAfter, DateTime? notBefore = null)
    {
        var value = string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
        if (Exact(value, DayFormats) is { } day) return new FindRange(day, day);
        if (Exact(value, MonthFormats) is { } month) return new FindRange(month, month.AddMonths(1).AddDays(-1));

        var years = notBefore is { } start
            ? new[] { start.Year, start.Year + 1 }
            : Enumerable.Range(0, YearsBack + 1).Select(back => notAfter.Year - back);
        FindRange? fallback = null;
        foreach (var year in years)
        {
            FindRange? range = null;
            if (Exact($"{year:D4}|{value}", YearlessDayFormats.Select(f => "yyyy|" + f).ToArray()) is { } d) range = new FindRange(d, d);
            else if (Exact($"{year:D4}|{value}", YearlessMonthFormats.Select(f => "yyyy|" + f).ToArray()) is { } m) range = new FindRange(m, m.AddMonths(1).AddDays(-1));
            if (range is not { } found) continue;

            fallback ??= found;
            var fits = notBefore is { } s
                ? found.To >= s && (year == s.Year || found.From <= notAfter || found.From <= s.AddMonths(MaxMonthsAfterStart))
                : found.From <= notAfter;
            if (fits) return found;
        }
        // 起訖顛倒時保留同一年的解讀，由呼叫端說明「結束早於開始」
        return notBefore is null ? null : fallback;
    }

    private static DateTime? Exact(string value, string[] formats) =>
        DateTime.TryParseExact(value, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date.Date : null;
}
