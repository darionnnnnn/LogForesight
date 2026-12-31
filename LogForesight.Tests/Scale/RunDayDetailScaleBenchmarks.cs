using System.Diagnostics;
using System.Globalization;
using LogForesight.Core.Persistence;
using LogForesight.Core.Service;
using LogForesight.Web.Services;
using Xunit;
using Xunit.Abstractions;

namespace LogForesight.Tests;

/// <summary>
/// 執行總表展開某一天的規模量測（3000 台），**預設不執行**（<c>LF_SCALE_BENCH=1</c>）。
/// 量兩條路徑：只讀當頁工作流的一頁，以及依處理進度排序（讀當天全部主機的工作流與分析紀錄）的一頁。
/// <c>LF_SCALE_ITERATIONS</c> 可改量測次數（預設 20）；<c>LF_SCALE_OUT</c> 指定檔案時，數字另外附加寫進該檔。
/// </summary>
public class RunDayDetailScaleBenchmarks
{
    /// <summary>天數只影響產生資料的時間（展開只查一天），所以只給三天</summary>
    private static readonly ScaleProfile Profile =
        new("rundays-3000", HostCount: 3000, Days: 3, DistinctIssues: 600, IssuesPerRecord: 15,
            HandlingRowsPerHostDay: 0.1, OpenCaseCount: 100, TombstoneCount: 60);

    /// <summary>中位數的絕對上限：抓逐台查詢之類的退化（會慢一個量級以上），不是效能目標。</summary>
    private const double PageLimitMs = 1000;
    private const double SortedPageLimitMs = 1000;

    private readonly ITestOutputHelper _out;

    public RunDayDetailScaleBenchmarks(ITestOutputHelper output) => _out = output;

    [ScaleFact]
    public void 執行總表展開一天_3000台()
    {
        using var data = ScaleDataSet.Generate(Profile, _out.WriteLine);
        var backend = data.Backend;
        var dataDate = DateTime.Today.AddDays(-1);

        var runs = new BatchRunStore(backend.LogStore("batch_runs"), backend.LogStore("batch_run_logs"));
        var started = DateTime.Today.AddMinutes(1);
        var site = data.LivingHosts[0].HostName;   // 用清單內的主機名，避免總表多出一台沒有工作流的主機
        var runId = runs.StartRun(new BatchRun { HostName = site, StartedAt = started });
        runs.FinishRun(new BatchRun { RunId = runId, HostName = site, StartedAt = started, FinishedAt = started.AddMinutes(1), ExitCode = 0 });
        NetiqSourceAttempt.RecordBatch(backend, data.LivingHosts.Select(h => h.HostId).ToArray(), dataDate, runId, NetiqAttemptStatus.Success);

        var workflows = new HostDayWorkflowStore(backend);
        for (var i = 0; i < data.LivingHosts.Count; i++)
        {
            var shape = i % 4;
            workflows.Update(data.LivingHosts[i].HostId, dataDate, s =>
            {
                s.Parent = WorkflowLegState.Succeeded;
                s.Prtg = shape == 1 ? WorkflowLegState.Failed : WorkflowLegState.Disabled;
                s.Ai = shape == 2 ? WorkflowLegState.Waiting : WorkflowLegState.Disabled;
                s.CasePlanClosed = true;
                s.MailPlanClosed = shape != 3;
            });
        }

        var service = new RunMonitorService(runs, new HostStore(backend.Blob("hosts")), backend.RecordStore(),
            new UserStore(backend.Blob("users"), backend.Blob("users_last_login")),
            new ScheduleOptionsStore(backend.Blob("schedule_options")),
            new UserDisplayNameService(new SystemSettingsStore(backend.Blob("system_settings"))),
            workflow: new HostDayWorkflowService(workflows), backend: backend);
        var iterations = int.TryParse(Environment.GetEnvironmentVariable("LF_SCALE_ITERATIONS"), out var n) && n > 0 ? n : 20;

        var page = Measure("一頁（主機名排序）", "hostName", service, dataDate, iterations);
        var sorted = Measure("一頁（處理進度排序）", "workflowComplete", service, dataDate, iterations);

        Assert.True(page < PageLimitMs, $"主機名排序的一頁中位數 {page:N0} ms，上限 {PageLimitMs:N0} ms");
        Assert.True(sorted < SortedPageLimitMs, $"處理進度排序的一頁中位數 {sorted:N0} ms，上限 {SortedPageLimitMs:N0} ms");
    }

    private double Measure(string name, string sort, RunMonitorService service, DateTime dataDate, int iterations)
    {
        service.GetDayDetailPage(dataDate, 1, 20, sort, "asc");   // 暖機：EF 查詢編譯不列入
        var times = new List<double>(iterations);
        for (var i = 0; i < iterations; i++)
        {
            var sw = Stopwatch.StartNew();
            var page = service.GetDayDetailPage(dataDate, 1, 20, sort, "asc");
            times.Add(sw.Elapsed.TotalMilliseconds);
            Assert.Equal(Profile.HostCount, page.Total);
            Assert.All(page.Items, row => Assert.NotNull(row.WorkflowOutcome));
        }

        var ordered = times.OrderBy(t => t).ToList();
        var median = (ordered[(ordered.Count - 1) / 2] + ordered[ordered.Count / 2]) / 2;
        var line = string.Create(CultureInfo.InvariantCulture,
            $"{name}：中位數 {median:F1} ms；各次 {string.Join(" ", times.Select(t => t.ToString("F1", CultureInfo.InvariantCulture)))}");
        _out.WriteLine(line);
        if (Environment.GetEnvironmentVariable("LF_SCALE_OUT") is { Length: > 0 } path) File.AppendAllText(path, line + Environment.NewLine);
        return median;
    }
}
