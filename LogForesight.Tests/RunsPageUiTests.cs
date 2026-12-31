using Xunit;

namespace LogForesight.Tests;

public class RunsPageUiTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln")))
        {
            dir = dir.Parent;
        }

        Assert.True(dir != null, "找不到 LogForesight.sln，無法定位專案根目錄");
        return dir!.FullName;
    }

    [Fact]
    public void 立即執行只說明選定模式_四個模式都有重建與保留_不再有對照表()
    {
        var root = FindRepoRoot();
        var js = File.ReadAllText(Path.Combine(root, "LogForesight.Web", "wwwroot", "js", "pages", "runs.js"));
        var cshtml = File.ReadAllText(Path.Combine(root, "LogForesight.Web", "Views", "Pages", "Runs.cshtml"));
        var start = js.IndexOf("const RERUN_MODE_CONFIG = {", StringComparison.Ordinal);
        var end = js.IndexOf("\n};", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "找不到 RERUN_MODE_CONFIG");
        var config = js[start..end];
        foreach (var mode in new[] { "None", "Unhandled", "UnhandledAndAssigned", "All" })
            Assert.Contains($"    {mode}: {{", config);
        Assert.Equal(4, System.Text.RegularExpressions.Regex.Matches(config, "rebuilds: '[^']+'").Count);
        Assert.Equal(4, System.Text.RegularExpressions.Regex.Matches(config, "keeps: '[^']+'").Count);
        Assert.Contains("id=\"run-now-rerun-rebuilds\"", cshtml);
        Assert.Contains("id=\"run-now-rerun-keeps\"", cshtml);
        Assert.DoesNotContain("執行模式影響對照", cshtml);
        Assert.Contains("rebuildsEl.textContent = config?.rebuilds", js);
    }

    [Fact]
    public void 重新分析的說明不再說只改整天狀態的日子會重算()
    {
        var root = FindRepoRoot();
        var files = Directory.EnumerateFiles(Path.Combine(root, "LogForesight.Web"), "*", SearchOption.AllDirectories)
            .Where(f => Path.GetExtension(f) is ".md" or ".js" or ".cshtml" or ".cs" or ".json")
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj" or "lib"))
            .Append(Path.Combine(root, "docs", "WEB-SPEC.md"));
        var stale = new[]
        {
            "只改整天狀態的日子，仍會重算",
            "只改整天狀態的日子視為沒有處理過",
            "只改整天狀態、沒有問題列的日子視為沒有處理過",
            "只改整天狀態仍會重算",
            "有沒有處理過只看問題的處理紀錄",
            "有沒有處理過，看的是問題的處理狀態"
        };

        var hits = files.SelectMany(f => stale.Where(File.ReadAllText(f).Contains).Select(s => $"{Path.GetFileName(f)}：{s}"));

        Assert.Empty(hits);
    }

    [Fact]
    public void RunsJs包含三軌完成旗標與文案()
    {
        var root = FindRepoRoot();
        var runsJsPath = Path.Combine(root, "LogForesight.Web", "wwwroot", "js", "pages", "runs.js");
        Assert.True(File.Exists(runsJsPath), $"找不到檔案: {runsJsPath}");
        var jsContent = File.ReadAllText(runsJsPath);

        Assert.Contains("localCompleted", jsContent);
        Assert.Contains("netiqCompleted", jsContent);
        Assert.Contains("prtgCompleted", jsContent);
        Assert.Contains("已取 ", jsContent);
        Assert.Contains("已完成 ", jsContent);
    }

    [Fact]
    public void 執行詳情顯示開始與結束的記憶體標記()
    {
        var root = FindRepoRoot();
        var js = File.ReadAllText(Path.Combine(root, "LogForesight.Web", "wwwroot", "js", "pages", "runs.js"));
        Assert.Contains("detail.memoryStart", js);
        Assert.Contains("detail.memoryEnd", js);
        Assert.Contains("SQLite 峰值", js);
    }

    // 前端以這段字串判斷「原因與狀態字樣重複、不必再寫一次」：後端常數改字時這裡要跟著改
    [Fact]
    public void PRTG未啟用的原因字樣與後端常數一致()
    {
        var js = File.ReadAllText(Path.Combine(FindRepoRoot(), "LogForesight.Web", "wwwroot", "js", "pages", "runs.js"));

        Assert.Contains($"note: '{LogForesight.Core.Persistence.BatchRun.PrtgNoteNotEnabled}'", js);
    }

    [Fact]
    public void 執行總表_空資料待複查與今日待補摘要接上畫面()
    {
        var js = File.ReadAllText(Path.Combine(FindRepoRoot(), "LogForesight.Web", "wwwroot", "js", "pages", "runs.js"));

        Assert.Contains("recheck: statusMeta('空資料待複查'", js);
        // 總表欄位要把今日待補摘要與執行中旗標接進共用的執行時間格（行為測試只驗 renderDayTimingCell 本身）
        // 第 73 輪 F：同一格另帶處理日與補跑行
        Assert.Contains("renderDayTimingCell(s.timing, { runDate: s.runDate, pendingText: s.pendingSummary, inProgress: s.inProgress, catchUp: s.catchUpStartedAt, catchUpMore: s.catchUpMore })", js);
        // 十多欄計數收進展開（renderDayCounts），列上只有後端算好的一句結論與補跑鈕
        Assert.Contains("{ title: '結論', className: 'lf-minw-sm', render: s => conclusionCell(s) }", js);
        Assert.Contains("renderDayCounts(summary)", js);
        Assert.Contains("['空資料待複查', s.recheckCount, 'recheck']", js);
        Assert.Contains("recheckCount", js);
        // 列是資料日、執行日只在執行時間欄
        Assert.Contains("{ title: '資料日', className: 'text-nowrap', render: dataDateCell }", js);
        Assert.Contains("{ title: '執行日與時間',", js);
        Assert.DoesNotContain("'今日（執行中）'", js);
        // 執行詳情「PRTG 逐日」表的日期也是資料日
        Assert.Contains("{ title: '資料日', className: 'text-nowrap', render: d => String(d.date).slice(0, 10) }", js);
    }

    [Fact]
    public void Ai未設定提示只描述預設缺漏模式並隨選擇變化更新()
    {
        var root = FindRepoRoot();
        var js = File.ReadAllText(Path.Combine(root, "LogForesight.Web", "wwwroot", "js", "pages", "runs.js"));

        Assert.Contains("const show = runNowAiDisabled === true && rerunMode === 'None';", js);
        Assert.Contains("此模式僅補跑失敗或未執行項目", js);

        var previewStart = js.IndexOf("async function updateRunNowPreview()", StringComparison.Ordinal);
        Assert.True(previewStart >= 0, "runs.js 應包含立即執行預覽函式。");
        var syncHint = js.IndexOf("updateRunNowAiDisabledHint();", previewStart, StringComparison.Ordinal);
        var emptySegmentReturn = js.IndexOf("if (scope === 'segment' && !segment)", previewStart, StringComparison.Ordinal);
        Assert.True(syncHint > previewStart && emptySegmentReturn > syncHint,
            "模式提示需在預覽可能早退之前同步，否則切換模式後會留下舊提示。");

        var modeChange = js.IndexOf("document.getElementById('run-now-rerun-mode')?.addEventListener('change'", StringComparison.Ordinal);
        Assert.True(modeChange >= 0, "重新分析模式選擇需有 change listener。");
        var modePreview = js.IndexOf("updateRunNowPreview();", modeChange, StringComparison.Ordinal);
        Assert.True(modePreview > modeChange,
            "切換重新分析模式需觸發預覽更新，以同步 AI 未設定提示。");
    }

    [Fact]
    public void Prtg完工進度不得把結構同步台數說成Sensor取值數()
    {
        var root = FindRepoRoot();
        var js = File.ReadAllText(Path.Combine(root, "LogForesight.Web", "wwwroot", "js", "pages", "runs.js"));
        Assert.DoesNotContain("已完成：主機 ${formatNumber(status.prtgProgressDone)} 台／sensor", js);
        Assert.Contains("保守策略的數值由快照累積", js);
    }

    [Fact]
    public void RunsCshtml狀態文字預設包含載入中()
    {
        var root = FindRepoRoot();
        var cshtmlPath = Path.Combine(root, "LogForesight.Web", "Views", "Pages", "Runs.cshtml");
        Assert.True(File.Exists(cshtmlPath), $"找不到檔案: {cshtmlPath}");
        var lines = File.ReadAllLines(cshtmlPath);

        // 狀態文字初值必須顯示「載入中…」（lf-pending 由樣式表補字）而非空白或「閒置」——狀態查詢與 options／ai-status
        // 同時發出、不等彼此，初值寫成閒置的話進站會先看到「沒有執行中」，過一下才跳出執行中。
        // 取數與 AI 兩張狀態卡各一個。
        var runStateLine = Array.Find(lines, l => l.Contains("id=\"schedule-run-state\""));
        Assert.NotNull(runStateLine);
        Assert.Contains("lf-pending", runStateLine);
        Assert.Contains("></span>", runStateLine);

        var aiStateLine = Array.Find(lines, l => l.Contains("id=\"schedule-ai-run-state\""));
        Assert.NotNull(aiStateLine);
        Assert.Contains("lf-pending", aiStateLine);
        Assert.Contains("></span>", aiStateLine);
        var css = File.ReadAllText(Path.Combine(root, "LogForesight.Web", "wwwroot", "css", "components.css"));
        Assert.Matches(@"\.lf-pending:empty::after \{\s*content: ""載入中…"";", css);
    }

    [Fact]
    public void PRTG卡只用主機口徑_不再顯示主機清單外的衝突與查無主機計數()
    {
        var js = ReadRunsJs();
        Assert.DoesNotContain("查無主機", js);
        Assert.DoesNotContain("lastMapConflict", js);
        Assert.DoesNotContain("lastMapUnmatched", js);
        Assert.Contains("prtgHostMapSummary(status)", js);
    }

    [Fact]
    public void 一併補齊確認框顯示全部已對應主機估算_量大預設不勾_不能補時停用()
    {
        var body = ExtractBlock(ReadRunsJs(), "function confirmRunWithPrtgValues(");
        Assert.Contains("全部已對應主機 ${formatNumber(estimate.hosts)} 台", body);
        Assert.Contains("if (estimate.large) input.checked = false;", body);
        // 估算回來（或失敗）前不能按「仍要開始」，標籤要說在估算、且估算有自己的較短逾時
        Assert.Contains("okButton.disabled = true;", body);
        Assert.Contains("（估算中…）", body);
        Assert.Contains("timeoutMs: 15000", body);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(body, @"okButton\.disabled = false;").Count);
        Assert.Contains("input.disabled = true;", body);
        Assert.Contains("estimate.blockedReason", body);
    }

    [Fact]
    public void 保守策略的執行不顯示sensor數_逐日觸發欄顯示破折號並說明()
    {
        var js = ReadRunsJs();
        var cell = ExtractBlock(js, "function renderPrtgCell(");
        var conservativeIdx = cell.IndexOf("strategy === 'conservative'", StringComparison.Ordinal);
        var sensorIdx = cell.IndexOf("`sensor ${fetched ?? 0}`", StringComparison.Ordinal);
        Assert.True(conservativeIdx >= 0 && conservativeIdx < sensorIdx, "保守策略必須在組 sensor 文字之前就返回");
        Assert.DoesNotContain("數值由快照供應", cell);
        // 兩個呼叫點（清單與詳情）都要帶策略與趟次原因，漏一個就有一邊照舊顯示「sensor 0」或看不到早退原因
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(js, @"renderPrtgCell\([^)]*prtgStrategy, \w+\.prtgOutcomeNote\)").Count);

        var detail = ExtractBlock(js, "async function showDetail(");
        Assert.Contains("const triggerCount = value => (conservative ? '—' : formatNumber(value));", detail);
        Assert.Contains("render: d => triggerCount(d.triggerHosts)", detail);
        Assert.Contains("render: d => triggerCount(d.targetSensors)", detail);
        Assert.Contains("render: d => triggerCount(d.failedSensors)", detail);
        Assert.Contains("觸發主機、目標 sensor、失敗 sensor 不適用", detail);
    }

    [Fact]
    public void AI待補為零時依執行狀態區分未結束與全部完成且今日執行有明確入口()
    {
        var js = ReadRunsJs();
        var aiBody = ExtractBlock(js, "function applyAiScheduleStatus(");
        Assert.Contains("status.isRunning", aiBody);
        Assert.Contains("0 件（本次分析尚未結束）", aiBody);
        Assert.Contains("0 件（已全部完成）", aiBody);

        // 今日的執行紀錄使用 List API；每日彙總今天有趟時多一列，畫面講明「尚未處理」不是漏跑。
        Assert.Contains("api.get(`/api/runs/list?days=${currentDays}`)", js);
        var cshtml = ReadRunsCshtml();
        Assert.Contains("每列是一個資料日（事件發生的那一天）", cshtml);
        Assert.Contains("標「今日處理」", cshtml);
        Assert.DoesNotContain("兩者不是同一天的資料", cshtml);
        Assert.Contains("「尚未處理」不是漏跑", cshtml);
        // 狀態卡講得出這趟到幾點停、為什麼又跑一趟；執行紀錄列講得出還留著什麼
        Assert.Contains("本趟到", js);
        Assert.Contains("status.windowNote", js);
        Assert.Contains("仍待補：", js);
        Assert.Contains("台裝置待補，下一次排程自動補", js);
    }

    [Fact]
    public void UpdateProgressBar函式本體內不含特定Phase字串()
    {
        var root = FindRepoRoot();
        var runsJsPath = Path.Combine(root, "LogForesight.Web", "wwwroot", "js", "pages", "runs.js");
        Assert.True(File.Exists(runsJsPath), $"找不到檔案: {runsJsPath}");
        var jsContent = File.ReadAllText(runsJsPath);

        const string startToken = "function updateProgressBar(";
        const string endToken = "function renderScheduleProgress(";
        var startIndex = jsContent.IndexOf(startToken, StringComparison.Ordinal);
        var endIndex = jsContent.IndexOf(endToken, StringComparison.Ordinal);

        Assert.True(startIndex >= 0, "找不到 function updateProgressBar(");
        Assert.True(endIndex > startIndex, "找不到 function renderScheduleProgress(");

        var updateProgressBarBody = jsContent.Substring(startIndex, endIndex - startIndex);
        Assert.DoesNotContain("prtg-triggered", updateProgressBarBody);
    }

    [Fact]
    public void RunsJs包含三路成果欄位與四種徽章文字()
    {
        var root = FindRepoRoot();
        var runsJsPath = Path.Combine(root, "LogForesight.Web", "wwwroot", "js", "pages", "runs.js");
        Assert.True(File.Exists(runsJsPath), $"找不到檔案: {runsJsPath}");
        var jsContent = File.ReadAllText(runsJsPath);

        // 欄位名稱
        Assert.Contains("localDaysAnalyzed", jsContent);
        Assert.Contains("netiqDaysAnalyzed", jsContent);
        Assert.Contains("prtgOutcome", jsContent);

        // 四種徽章文字
        Assert.Contains("未啟用", jsContent);
        Assert.Contains("成功", jsContent);
        Assert.Contains("部分失敗", jsContent);
        Assert.Contains("失敗", jsContent);
    }

    /// <summary>
    /// AI 分析沒有獨立的啟用開關（回饋第 40 輪批次E）：服務設定好就一律啟用，
    /// 取數產出結果後立刻跟上。畫面因此不該再出現「排程未啟用」那套字眼與勾選框，
    /// 閒置說明改由閒置原因對照表承擔。
    /// </summary>
    [Fact]
    public void AI分析沒有啟用開關且閒置說明仍在()
    {
        var root = FindRepoRoot();
        var runsJsPath = Path.Combine(root, "LogForesight.Web", "wwwroot", "js", "pages", "runs.js");
        var jsContent = File.ReadAllText(runsJsPath);

        // 閒置說明的容器與對照表仍在——那是「為什麼現在沒在跑」的唯一出口
        Assert.Contains("ai-schedule-disabled-hint", jsContent);
        Assert.Contains("AI_IDLE_REASON_TEXT", jsContent);

        // 舊的啟用開關與其文案必須整組消失，否則畫面會出現按不動或說謊的控制項
        Assert.DoesNotContain("AI 分析排程未啟用", jsContent);
        Assert.DoesNotContain("schedule-ai-enabled", jsContent);
        Assert.DoesNotContain("aiEnabled", jsContent);

        var cshtmlPath = Path.Combine(root, "LogForesight.Web", "Views", "Pages", "Runs.cshtml");
        var cshtmlContent = File.ReadAllText(cshtmlPath);

        Assert.Contains("ai-schedule-disabled-hint", cshtmlContent);
        Assert.DoesNotContain("schedule-ai-enabled", cshtmlContent);
    }

    [Fact]
    public void RunsJs包含pausedReason且RunsCshtml包含暫停徽章容器()
    {
        var root = FindRepoRoot();
        var runsJsPath = Path.Combine(root, "LogForesight.Web", "wwwroot", "js", "pages", "runs.js");
        Assert.True(File.Exists(runsJsPath), $"找不到檔案: {runsJsPath}");
        var jsContent = File.ReadAllText(runsJsPath);

        Assert.Contains("pausedReason", jsContent);

        var cshtmlPath = Path.Combine(root, "LogForesight.Web", "Views", "Pages", "Runs.cshtml");
        Assert.True(File.Exists(cshtmlPath), $"找不到檔案: {cshtmlPath}");
        var cshtmlContent = File.ReadAllText(cshtmlPath);

        Assert.Contains("schedule-paused-badge", cshtmlContent);
    }

    /// <summary>
    /// 異常彙總那一欄的資料來源是 BatchRun.HostName＝**跑批次的站台**，不是被分析的主機。
    /// 標成「影響主機」會讓管理者把站台名誤讀成出問題的主機——本輪回饋 2.5
    /// 「本機執行一直有錯誤」的誤判成因之一就是這個標題。這條釘住它不被改回去。
    /// </summary>
    [Fact]
    public void 異常彙總欄位標題為執行站台而非影響主機()
    {
        var root = FindRepoRoot();
        var jsPath = Path.Combine(root, "LogForesight.Web", "wwwroot", "js", "pages", "runs.js");
        Assert.True(File.Exists(jsPath), $"找不到檔案: {jsPath}");
        var js = File.ReadAllText(jsPath);

        Assert.Contains("title: '執行站台', sortKey: 'affectedHosts'", js);
        Assert.DoesNotContain("title: '影響主機'", js);
    }
    [Fact]
    public void 時間軸不寫inline樣式_詳情狀態讀後端不自算()
    {
        var timeline = File.ReadAllText(Path.Combine(FindRepoRoot(), "LogForesight.Web", "wwwroot", "js", "core", "run-timeline.js"));
        Assert.DoesNotContain("style=", timeline);
        Assert.Contains("--lf-phase-start", timeline);

        var runs = File.ReadAllText(Path.Combine(FindRepoRoot(), "LogForesight.Web", "wwwroot", "js", "pages", "runs.js"));
        Assert.Contains("detail.status === 'stopped'", runs);
        Assert.DoesNotContain("detail.exitCode === 0", runs);
    }

    [Fact]
    public void 階段計時鍵都有前端文案且不混進進度軌()
    {
        var js = File.ReadAllText(Path.Combine(FindRepoRoot(), "LogForesight.Web", "wwwroot", "js", "core", "run-phases.js"));
        var block = js[js.IndexOf("TIMING_PHASE_LABEL", StringComparison.Ordinal)..];
        block = block[..block.IndexOf("};", StringComparison.Ordinal)];
        foreach (var (key, label) in LogForesight.Core.Service.RunTimingPhases.Labels)
        {
            Assert.Matches($"'?{System.Text.RegularExpressions.Regex.Escape(key)}'?: '{System.Text.RegularExpressions.Regex.Escape(label)}'", block);
        }

        // 計時專用鍵不得進進度軌：SchedulerRunState 依 prtg- 前綴分派，混入會蓋掉進度顯示
        foreach (var key in new[] { "permission-check", "retention", "prtg", "dispatch", "checkup", "prtg-value-fill", "ai" })
        {
            Assert.DoesNotContain(key, LogForesight.Core.Service.RunPhases.All);
        }
    }

    /// <summary>
    /// 批次G1：phase 字面值集中在 RunPhases 之後，前端標籤表的完整性由這條測試守住。
    /// 過去 Core／Web／JS 三層各寫裸字串，新增一個 phase 只要漏改前端，
    /// 畫面就直接把裸 phase 字串印給使用者——沒有任何訊號會提醒你。
    /// </summary>
    [Fact]
    public void 每個進度phase在前端都有標籤與單位()
    {
        var root = FindRepoRoot();
        // 對照表在 core/run-phases.js（排程作業頁與 PRTG 維護頁共用同一份）
        var js = File.ReadAllText(Path.Combine(root, "LogForesight.Web", "wwwroot", "js", "core", "run-phases.js"));

        var labelTable = ExtractObjectLiteral(js, "PROGRESS_PHASE_LABEL");
        var unitTable = ExtractObjectLiteral(js, "PROGRESS_PHASE_UNIT");

        foreach (var phase in LogForesight.Core.Service.RunPhases.ProgressTracks)
        {
            // 比對**鍵本身**而非子字串：`Contains("prtg-sync")` 在對照表只有
            // 'prtg-sync-devices' 時仍為真，那正好繞過這條測試要擋的漏改。
            Assert.True(ContainsKey(labelTable, phase),
                $"phase「{phase}」在 core/run-phases.js 的 PROGRESS_PHASE_LABEL 沒有對應文案，畫面會印出裸字串");

            // 單位的 fallback 是「主機日」，對本機／NetIQ 正確、對 PRTG 是錯的
            // （PRTG 的粒度是 sensor／device／筆），所以只對 PRTG 類要求。
            if (phase.StartsWith("prtg-", StringComparison.Ordinal))
            {
                Assert.True(ContainsKey(unitTable, phase),
                    $"phase「{phase}」在 core/run-phases.js 的 PROGRESS_PHASE_UNIT 沒有對應單位，會 fallback 成錯誤的「主機日」");
            }
        }
    }

    /// <summary>批次G1：訊號類 phase 不是進度，不得混進進度軌清單。</summary>
    [Fact]
    public void 訊號類phase不列為進度軌()
    {
        var tracks = LogForesight.Core.Service.RunPhases.ProgressTracks;

        Assert.DoesNotContain(LogForesight.Core.Service.RunPhases.LocalDone, tracks);
        Assert.DoesNotContain(LogForesight.Core.Service.RunPhases.NetiqDone, tracks);
        Assert.DoesNotContain(LogForesight.Core.Service.RunPhases.PrtgDone, tracks);
        Assert.DoesNotContain(LogForesight.Core.Service.RunPhases.GuardPaused, tracks);
        Assert.DoesNotContain(LogForesight.Core.Service.RunPhases.GuardResumed, tracks);
        Assert.DoesNotContain(LogForesight.Core.Service.RunPhases.PrtgFindingsReady, tracks);
        Assert.DoesNotContain(LogForesight.Core.Service.RunPhases.PrtgDateRange, tracks);

        // 但它們都要在 All 裡（All 是「全部字面值」的單一清單）
        foreach (var phase in tracks)
        {
            Assert.Contains(phase, LogForesight.Core.Service.RunPhases.All);
        }
    }

    /// <summary>
    /// 物件字面值裡有沒有這個**鍵**。JS 的鍵可能加引號也可能不加（`local: '…'` 與
    /// `'prtg-sync': '…'` 兩種寫法本檔都有），兩種都要認。
    /// </summary>
    private static bool ContainsKey(string objectLiteral, string key) =>
        objectLiteral.Contains($"'{key}':", StringComparison.Ordinal)
        || objectLiteral.Contains($"\"{key}\":", StringComparison.Ordinal)
        || System.Text.RegularExpressions.Regex.IsMatch(
            objectLiteral, $@"(^|[,{{\s]){System.Text.RegularExpressions.Regex.Escape(key)}\s*:");

    /// <summary>取出 `const NAME = { ... };` 的物件字面值內容。</summary>
    private static string ExtractObjectLiteral(string js, string name)
    {
        var start = js.IndexOf($"const {name} = {{", StringComparison.Ordinal);
        Assert.True(start >= 0, $"core/run-phases.js 找不到 {name}");

        var open = js.IndexOf('{', start);
        var close = js.IndexOf("};", open, StringComparison.Ordinal);
        Assert.True(close > open, $"{name} 的物件字面值沒有正確結束");

        return js[open..close];
    }
    /// <summary>
    /// 批次F：頁籤置頂、四個面板同層手足、三張狀態卡平行。
    /// **`#runs-tabs` 與 `[data-panel]` 必須是同一層手足**——bindTabs 用 tabsEl.parentElement
    /// 找面板，中間插入包裝層會讓面板在容器外找不到（瀏覽器實測踩過的坑）。
    /// </summary>
    [Fact]
    public void Runs頁面骨架為頁籤置頂與平行狀態卡()
    {
        var root = FindRepoRoot();
        var cshtml = File.ReadAllText(Path.Combine(root, "LogForesight.Web", "Views", "Pages", "Runs.cshtml"));

        // 四個面板（多了「排程設定」）
        foreach (var panel in new[] { "summary", "errors", "list", "settings" })
        {
            Assert.Contains($"data-panel=\"{panel}\"", cshtml);
        }
        Assert.Contains("data-tab=\"settings\"", cshtml);

        // 三張平行狀態卡
        Assert.Contains("lf-run-status-grid", cshtml);
        Assert.Contains("id=\"schedule-run-card\"", cshtml);
        Assert.Contains("id=\"schedule-ai-card\"", cshtml);
        Assert.Contains("id=\"prtg-status-card\"", cshtml);

        // 卡中卡與 inline style 都不該再出現
        Assert.DoesNotContain("style=\"background: var(--lf-gray-50);\"", cshtml);
        Assert.DoesNotContain("style=\"height: 6px;\"", cshtml);
        Assert.DoesNotContain("style=\"max-width: 120px;\"", cshtml);

        // 回填輸出容器已隨啟動按鈕移除
        Assert.DoesNotContain("id=\"prtg-backfill-output-wrap\"", cshtml);
        Assert.DoesNotContain("data-bs-target=\"#prtg-backfill-output-wrap\"", cshtml);

        // 頁籤與面板同層：頁籤結束標籤之後、第一個 data-panel 之前不得出現新的容器 div
        var tabsEnd = cshtml.IndexOf("</ul>", cshtml.IndexOf("id=\"runs-tabs\"", StringComparison.Ordinal), StringComparison.Ordinal);
        var firstPanel = cshtml.IndexOf("data-panel=\"summary\"", StringComparison.Ordinal);
        Assert.True(tabsEnd > 0 && firstPanel > tabsEnd);
    }

    /// <summary>批次F：新版狀態卡用到的樣式都要在樣式表定義，否則版面直接散掉。</summary>
    [Fact]
    public void Runs頁面樣式在site中已定義()
    {
        var root = FindRepoRoot();
        var css = SiteCss.Read();

        foreach (var cls in new[] { ".lf-run-status-grid", ".lf-kv", ".lf-run-progress", ".lf-run-tracks", ".lf-input-narrow" })
        {
            Assert.Contains(cls, css);
        }
    }

    /// <summary>
    /// 批次F：DevMonitor 只能看不能改——但要**看得到設定值**。
    /// 整塊隱藏會讓「目前設定是什麼」也看不到，而那正是 dev 需要的資訊。
    /// </summary>
    [Fact]
    public void 無維護權限時設定改為唯讀而非整塊隱藏()
    {
        var root = FindRepoRoot();
        var js = File.ReadAllText(Path.Combine(root, "LogForesight.Web", "wwwroot", "js", "pages", "runs.js"));
        var cshtml = File.ReadAllText(Path.Combine(root, "LogForesight.Web", "Views", "Pages", "Runs.cshtml"));

        Assert.Contains("schedule-readonly-hint", cshtml);
        Assert.Contains("schedule-readonly-hint", js);
        Assert.Contains("el.disabled = true", js);
    }

    /// <summary>
    /// 三張狀態卡等高（grid 用 stretch），按鈕列跟在內容後面、不貼卡底：
    /// 貼底會在內容少的取數卡中段空出一大段（2K 下約 190px），動作離它作用的資訊太遠。
    /// 實際距離由 ui-shots 的「版面-排程作業-狀態卡按鈕跟在內容後」情境量測。
    /// </summary>
    [Fact]
    public void 狀態卡等高且按鈕列跟在內容後()
    {
        var root = FindRepoRoot();
        var css = SiteCss.Read();

        Assert.Contains("align-items: stretch", css);
        Assert.DoesNotContain("align-items: start", css.Split(".lf-run-status-grid")[1].Split('}')[0]);
        var actions = System.Text.RegularExpressions.Regex.Matches(css, @"\.lf-run-actions\s*\{(?<body>[^}]*)\}");
        Assert.NotEmpty(actions);
        foreach (System.Text.RegularExpressions.Match m in actions)
            Assert.DoesNotContain("margin-top: auto", m.Groups["body"].Value);

        var cshtml = File.ReadAllText(Path.Combine(root, "LogForesight.Web", "Views", "Pages", "Runs.cshtml"));
        Assert.Equal(3, CountOccurrences(cshtml, "lf-run-actions"));
    }

    /// <summary>
    /// PRTG 的進度軌搬到自己的卡（回饋第 40 輪批次A）：那條軌的內容全是 PRTG 的事，
    /// 與總開關、結構同步狀態、歷史回填放在一起才讀得出因果。
    /// </summary>
    [Fact]
    public void PRTG卡承載每日擷取軌與同步狀態()
    {
        var root = FindRepoRoot();
        var cshtml = File.ReadAllText(Path.Combine(root, "LogForesight.Web", "Views", "Pages", "Runs.cshtml"));

        var prtgCardStart = cshtml.IndexOf("id=\"prtg-status-card\"", StringComparison.Ordinal);
        Assert.True(prtgCardStart > 0, "找不到 PRTG 狀態卡");
        var prtgCard = cshtml[prtgCardStart..];

        // PRTG 軌與狀態都在這張卡裡，啟動按鈕已移除
        Assert.Contains("schedule-prtg-progress-wrap", prtgCard);
        Assert.DoesNotContain("prtg-sync-start", prtgCard);
        Assert.Contains("prtg-sync-summary", prtgCard);
        Assert.Contains("prtg-module-state", prtgCard);
        Assert.DoesNotContain("prtg-backfill-start", prtgCard);
        Assert.Contains("prtg-sync-cancel", prtgCard);

        // 取數卡裡不該再有 PRTG 軌
        var runCardStart = cshtml.IndexOf("id=\"schedule-run-card\"", StringComparison.Ordinal);
        var runCard = cshtml[runCardStart..prtgCardStart];
        Assert.DoesNotContain("schedule-prtg-progress", runCard);

        var js = File.ReadAllText(Path.Combine(root, "LogForesight.Web", "wwwroot", "js", "pages", "runs.js"));
        Assert.Contains("renderPrtgSyncSummary", js);
        Assert.Contains("prtg-structure-sync/cancel", js);
        // 停止鈕的顯示切換走 d-none，與 data-maintain-only 的隱藏同一個 class——
        // 輪詢必須看權限旗標，否則會把唯讀使用者不該看到的停止鈕露出來
        Assert.Contains("cancelBtn && canMaintainSchedule", js);
        Assert.Contains("renderPrtgModuleState", js);
        // 「尚未同步」與「同步到 0 筆」要分得出來
        Assert.Contains("尚未同步", js);
    }

    /// <summary>
    /// 三張卡的動作鈕互斥（回饋第 41 輪批次G）：執行中只留「停止」，閒置只留啟動類。
    /// 兩顆並排時使用者得自己判斷哪顆有效；灰掉的鈕仍佔位、讀起來像「壞了」，所以一律用 d-none 切換。
    /// </summary>
    [Fact]
    public void 排程頁三張卡的動作鈕以顯示隱藏互斥而非灰掉()
    {
        var root = FindRepoRoot();
        var js = File.ReadAllText(Path.Combine(root, "LogForesight.Web", "wwwroot", "js", "pages", "runs.js"));

        // 取數卡：立即執行在執行中要藏起來（原本永遠可見）
        Assert.Contains("runNowButton?.classList.toggle('d-none', status.isRunning)", js);
        Assert.Contains("stopButton?.classList.toggle('d-none', !status.canStop)", js);

        // AI 卡：兩顆啟動鈕改為隱藏，不再只是 disabled。
        // 回饋四十五輪 A2/C1、C2 後隱藏條件擴充成三因子的 OR（`hideAiStart`），條件本身的斷言
        // 在 AI卡啟動鈕隱藏條件含三個因子；這裡守的是「用 d-none 而非 disabled」。
        Assert.Contains("document.getElementById('schedule-ai-run-now')?.classList.toggle('d-none', hideAiStart)", js);
        Assert.Contains("document.getElementById('schedule-ai-force-rerun')?.classList.toggle('d-none', hideAiStart)", js);
        Assert.Contains("hideAiStart = status.isRunning ||", js);
        Assert.DoesNotContain("runNowBtn.disabled = status.isRunning", js);
        Assert.DoesNotContain("forceBtn.disabled = status.isRunning", js);
    }

    /// <summary>
    /// PRTG 卡在模組未啟用時要把同步與回填灰掉並指路（回饋第 41 輪批次F5）。
    /// 兩處輪詢（同步狀態、回填狀態）都會重設同一顆按鈕的 disabled，
    /// 少接一處就會在下一次輪詢把閘打開——所以兩處都要看得到模組開關。
    /// </summary>
    [Fact]
    public void PRTG未啟用時同步與回填按鈕在所有寫入點都被閘住()
    {
        var root = FindRepoRoot();
        var js = File.ReadAllText(Path.Combine(root, "LogForesight.Web", "wwwroot", "js", "pages", "runs.js"));

        // renderPrtgModuleState 不再設定啟動按鈕（已移除）
        Assert.DoesNotContain("'prtg-sync-start', 'prtg-backfill-start'", js);
        Assert.Contains("prtg-disabled-hint", js);

        // 啟動按鈕已自 runs.js 移除
        Assert.DoesNotContain("startButton.disabled = prtgModuleEnabled !== true", js);

        // 立即執行前的提醒：只在「連線已設定但未啟用」時問，沒設定 PRTG 的站台不該每次被問
        Assert.Contains("prtgModuleEnabled !== true && prtgConnectionConfigured", js);
        // 「連線已設定」只讀後端單一出口的憑證狀態，前端不再自己用 prtgHas* 布林湊第二份判定
        Assert.DoesNotContain("hasPrtgConnection", js);
        Assert.Contains("settings.prtgCredentialState === 'ok'", js);
    }

    [Fact]
    public void 排程頁PRTG同步摘要包含來源標示()
    {
        var root = FindRepoRoot();
        var js = File.ReadAllText(Path.Combine(root, "LogForesight.Web", "wwwroot", "js", "pages", "runs.js"));
        Assert.Contains("lastSource", js);
        Assert.Contains("夜間取數", js);
        Assert.Contains("尚未同步", js);
    }

    [Fact]
    public void RunsJs包含PRTG回望提示與進度天數標示()
    {
        var root = FindRepoRoot();
        var js = File.ReadAllText(Path.Combine(root, "LogForesight.Web", "wwwroot", "js", "pages", "runs.js"));

        Assert.Contains("prtgFetchStrategy", js);
        Assert.Contains("PRTG 將逐日查詢歷史值", js);
        Assert.Contains("PRTG 回望範圍", js);
        Assert.Contains("prtgDayIndex", js);
        Assert.Contains("第 ${", js);
    }

    /// <summary>
    /// 歷史回填可停止、翻狀態變更期間有進度、停止後狀態文字說得出「已停止」（docs/WEB-SPEC.md §9.10）。
    /// 停止鈕照結構同步停止鈕的寫法：輪詢切 d-none 時必須看權限旗標。
    /// </summary>
    [Fact]
    public void 歷史回填有停止鈕_狀態變更讀取進度與已停止文字()
    {
        var root = FindRepoRoot();
        var cshtmlPath = Path.Combine(root, "LogForesight.Web", "Views", "Pages", "Runs.cshtml");
        var cshtml = File.ReadAllText(cshtmlPath);
        Assert.Contains("class=\"btn btn-sm btn-outline-danger d-none\" id=\"prtg-backfill-cancel\" data-maintain-only", cshtml);

        // Runs.cshtml 在 dev 就帶 UTF-8 BOM，改檔不得把它弄掉
        var head = File.ReadAllBytes(cshtmlPath).Take(3).ToArray();
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, head);

        var js = File.ReadAllText(Path.Combine(root, "LogForesight.Web", "wwwroot", "js", "pages", "runs.js"));
        Assert.Contains("prtg-backfill/cancel", js);
        Assert.Contains("readingStateChanges", js);
        Assert.Contains("已停止", js);
        Assert.Contains("讀取狀態變更：${formatNumber(done)} / ${formatNumber(total)} 台", js);
        Assert.Contains("已送出停止，回填會在目前這一步結束後停下", js);
        // 權限守門：同步與回填兩顆停止鈕的輪詢切換都要看 canMaintainSchedule
        Assert.Equal(2, CountOccurrences(js, "cancelBtn && canMaintainSchedule"));
    }

    // ── 回饋四十五輪 A2：排程作業頁按鈕顯示規則與防護 ───────────────────────────
    // 以下測試一律「先擷取目標函式／容器主體再斷言」：全檔 Assert.Contains 只要檔案任一角落
    // 出現過就通過，偵測不到「條件寫在錯的函式裡」。

    /// <summary>
    /// 從 `宣告token` 起，以大括號配對擷取該函式（或事件處理）的主體。
    /// 字串／樣板字面值裡的大括號會干擾配對，這裡只需粗略範圍，故忽略字串內容但排除註解行不必要。
    /// </summary>
    private static string ExtractBlock(string js, string declToken)
    {
        var start = js.IndexOf(declToken, StringComparison.Ordinal);
        if (start < 0) return string.Empty;

        var open = js.IndexOf('{', start);
        if (open < 0) return string.Empty;

        var depth = 0;
        for (var i = open; i < js.Length; i++)
        {
            if (js[i] == '{') depth++;
            else if (js[i] == '}')
            {
                depth--;
                if (depth == 0) return js[start..(i + 1)];
            }
        }
        return string.Empty;
    }

    /// <summary>擷取包住 <paramref name="innerMarker"/> 的最內層 &lt;div ...&gt;…&lt;/div&gt; 容器片段。</summary>
    private static string ExtractDivContaining(string html, string innerMarker, string openMarker)
    {
        var inner = html.IndexOf(innerMarker, StringComparison.Ordinal);
        if (inner < 0) return string.Empty;

        var start = html.LastIndexOf(openMarker, inner, StringComparison.Ordinal);
        if (start < 0) return string.Empty;

        var depth = 0;
        var i = start;
        while (i < html.Length)
        {
            var nextOpen = html.IndexOf("<div", i, StringComparison.Ordinal);
            var nextClose = html.IndexOf("</div>", i, StringComparison.Ordinal);
            if (nextClose < 0) return string.Empty;

            if (nextOpen >= 0 && nextOpen < nextClose)
            {
                depth++;
                i = nextOpen + 4;
            }
            else
            {
                depth--;
                if (depth == 0) return html[start..(nextClose + 6)];
                i = nextClose + 6;
            }
        }
        return string.Empty;
    }

    /// <summary>常駐輪詢：任一 apply 擲例外，下一輪也必須照排，否則整條輪詢靜默死亡。</summary>
    [Fact]
    public void 排程狀態輪詢的排下一輪放在finally內()
    {
        var refresh = ExtractBlock(ReadRunsJs(), "async function refreshScheduleStatus(");
        Assert.False(string.IsNullOrWhiteSpace(refresh), "擷取不到 refreshScheduleStatus 主體");
        var finallyIndex = refresh.IndexOf("finally", StringComparison.Ordinal);
        Assert.True(finallyIndex >= 0, "refreshScheduleStatus 必須用 try/finally 確保排下一輪");
        // 常駐輪詢那一輪要標成背景請求：不帶的話開著執行紀錄頁就永遠不會閒置登出（WEB-SPEC §6.1）
        var scheduleIndex = refresh.IndexOf("pollWhile(() => refreshScheduleStatus({ background: true })", StringComparison.Ordinal);
        Assert.True(scheduleIndex > finallyIndex, "確保常駐輪詢存在的 pollWhile 必須在 finally 區塊內，且以背景請求輪詢");
        // 背景旗標要一路帶到每一個請求
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(refresh, @"\{ silent: true, background \}").Count);
        Assert.Contains("refreshPrtgSyncStatus({ background })", refresh);
        Assert.Contains("refreshPrtgBackfillStatus({ background })", refresh);
    }

    /// <summary>執行總表換頁：序號守門避免舊回應蓋掉新頁，失敗要有失敗態而不是骨架列永留。</summary>
    [Fact]
    public void 執行總表換頁載入有序號守門與失敗態()
    {
        var js = ReadRunsJs();
        var load = ExtractBlock(js, "async function loadSummary(");
        Assert.False(string.IsNullOrWhiteSpace(load), "擷取不到 loadSummary 主體");
        Assert.Contains("createSeqGuard()", js);
        Assert.Contains("isCurrent(", load);
        Assert.Contains("renderError(", load);
    }

    /// <summary>三處 PRTG 輪詢改走 pollWhile：停止路徑一律呼叫 stop()，不再留 clearInterval。</summary>
    [Fact]
    public void PRTG狀態輪詢走pollWhile且不留clearInterval()
    {
        var js = ReadRunsJs();
        Assert.Contains("pollWhile(", js);
        Assert.DoesNotContain("setInterval(async", js);
        Assert.DoesNotContain("setInterval(refreshPrtg", js);
        Assert.DoesNotContain("clearInterval(prtgSyncTimer", js);
        Assert.DoesNotContain("clearInterval(prtgBackfillPollTimer", js);
    }

    private static string ReadRunsJs() =>
        File.ReadAllText(Path.Combine(FindRepoRoot(), "LogForesight.Web", "wwwroot", "js", "pages", "runs.js"));

    private static string ReadRunsCshtml() =>
        File.ReadAllText(Path.Combine(FindRepoRoot(), "LogForesight.Web", "Views", "Pages", "Runs.cshtml"));

    /// <summary>C1＋C2：AI 卡兩顆啟動鈕的隱藏條件＝AI 自己執行中 ∪ 取數執行中 ∪ AI 未設定。</summary>
    [Fact]
    public void AI卡啟動鈕隱藏條件含三個因子()
    {
        var js = ReadRunsJs();
        var body = ExtractBlock(js, "function applyAiScheduleStatus(");
        Assert.False(string.IsNullOrWhiteSpace(body), "擷取不到 applyAiScheduleStatus 主體");

        // 三個因子都要在同一個 OR 運算式裡。AI 可用性是三態：null＝還沒問到，
        // 此時**不得**隱藏（把「還不知道」畫成「已知是關的」），所以比對的是明確的 false。
        Assert.Contains("status.isRunning || fetchRunning || aiAvailable === false", body);
        Assert.DoesNotContain("|| !aiAvailable", body);
        // 取數狀態未知（null）時不算執行中——只認明確 true
        Assert.Contains("fetchScheduleRunning === true", body);
        // 兩顆啟動鈕都吃這個結果
        Assert.Contains("getElementById('schedule-ai-run-now')?.classList.toggle('d-none', hideAiStart)", body);
        Assert.Contains("getElementById('schedule-ai-force-rerun')?.classList.toggle('d-none', hideAiStart)", body);

        // 取數狀態由取數卡的渲染寫入，不另打 API
        var fetchBody = ExtractBlock(js, "function applyScheduleStatus(");
        Assert.False(string.IsNullOrWhiteSpace(fetchBody), "擷取不到 applyScheduleStatus 主體");
        Assert.Contains("fetchScheduleRunning = status.isRunning;", fetchBody);
    }

    /// <summary>C3：說明元素在 AI 卡按鈕列容器內，且由 runs.js 的說明渲染函式負責。</summary>
    [Fact]
    public void AI卡按鈕列內有說明元素且由渲染函式驅動()
    {
        var cshtml = ReadRunsCshtml();
        var actions = ExtractDivContaining(
            cshtml, "id=\"schedule-ai-force-rerun\"",
            "<div class=\"d-flex flex-wrap align-items-center gap-2 lf-run-actions d-none\" data-maintain-only data-maintain-action>");
        Assert.False(string.IsNullOrWhiteSpace(actions), "擷取不到 AI 卡的 .lf-run-actions 容器");
        Assert.Contains("data-maintain-action", actions);
        Assert.Contains("id=\"schedule-ai-run-now\"", actions);
        Assert.Contains("id=\"schedule-ai-actions-hint\"", actions);
        // 連結不得寫死 / 開頭
        Assert.Contains("@Url.Content(\"~/admin/settings\")", actions);
        Assert.DoesNotContain("href=\"/", actions);
        Assert.DoesNotContain("style=", actions);

        var js = ReadRunsJs();
        var hintBody = ExtractBlock(js, "function renderAiActionsHint(");
        Assert.False(string.IsNullOrWhiteSpace(hintBody), "擷取不到 renderAiActionsHint 主體");
        Assert.Contains("schedule-ai-actions-hint", hintBody);
        // 說明列同樣只在「明確知道未設定」時出現，未知時不顯示
        Assert.Contains("aiAvailable === false", hintBody);
        Assert.DoesNotContain("if (!aiAvailable)", hintBody);
        Assert.Contains("fetchRunning", hintBody);
        Assert.Contains("AI 服務未設定", hintBody);
        Assert.Contains("取數執行中", hintBody);

        // 說明由 AI 卡渲染時一起套用
        var aiBody = ExtractBlock(js, "function applyAiScheduleStatus(");
        Assert.Contains("renderAiActionsHint(fetchRunning)", aiBody);
    }

    /// <summary>維護權限尚未解析時，初始 HTML 不得短暫暴露可變更設定的動作。</summary>
    [Fact]
    public void 權限未知時初始動作隱藏且設定仍以唯讀方式顯示()
    {
        var html = ReadRunsCshtml();
        foreach (var id in new[]
        {
            "schedule-run-now", "schedule-ai-run-now", "schedule-ai-force-rerun",
            "schedule-add-window", "schedule-ai-add-window", "schedule-save"
        })
        {
            var marker = $"id=\"{id}\"";
            var index = html.IndexOf(marker, StringComparison.Ordinal);
            Assert.True(index >= 0, $"找不到 {id}");
            var element = FindOpeningTagContaining(html, index);
            if (element.Contains("data-maintain-action", StringComparison.Ordinal))
            {
                Assert.Contains("d-none", element);
            }
            else
            {
                var actionMarker = html.LastIndexOf("data-maintain-action", index, StringComparison.Ordinal);
                Assert.True(actionMarker >= 0, $"{id} 沒有受 data-maintain-action 保護");
                var start = html.LastIndexOf("<div", actionMarker, StringComparison.Ordinal);
                var end = html.IndexOf('>', actionMarker);
                Assert.True(start >= 0 && end > start, $"找不到 {id} 的權限動作容器");
                var openMarker = html[start..(end + 1)];
                var actionContainer = ExtractDivContaining(html, marker, openMarker);
                Assert.False(string.IsNullOrWhiteSpace(actionContainer), $"找不到 {id} 的權限動作容器");
                Assert.Contains("d-none", openMarker);
            }
        }

        // 設定值仍留在頁面供 DevMonitor 閱讀；鎖定輸入控制項，直到 JS 確認 Maintain。
        foreach (var id in new[] { "schedule-enabled", "schedule-local-analysis", "schedule-auto-catchup", "schedule-ai-concurrency" })
        {
            var element = FindElementById(html, id);
            Assert.False(string.IsNullOrWhiteSpace(element), $"找不到唯讀設定 {id}");
            Assert.Contains("disabled", element);
            Assert.Contains("data-maintain-only", element);
        }
    }

    /// <summary>設定讀到之後才由 runs.js 顯示表單：起始就看得到的話，讀取失敗時會露出一張全部未勾、仍可送出的表單。</summary>
    [Fact]
    public void 排程設定表單起始隱藏_載入狀態另有位置()
    {
        var html = ReadRunsCshtml();
        Assert.Contains("d-none", FindElementById(html, "schedule-form"));
        Assert.Contains("id=\"schedule-load-state\"", html);
    }

    private static string FindOpeningTagContaining(string html, int contentIndex)
    {
        var start = html.LastIndexOf('<', contentIndex);
        var end = html.IndexOf('>', contentIndex);
        return start >= 0 && end > start ? html[start..(end + 1)] : string.Empty;
    }

    private static string FindElementById(string html, string id)
    {
        var index = html.IndexOf($"id=\"{id}\"", StringComparison.Ordinal);
        return index >= 0 ? FindOpeningTagContaining(html, index) : string.Empty;
    }

    /// <summary>實際執行 runs.js 的運作摘要更新函式，確保輪詢可更新唯讀狀態與回填天數。</summary>
    [NodeTheory]
    [InlineData("安全運作摘要輪詢更新啟用狀態與回填天數")]
    public void 運作摘要輪詢會套用最新PRTG狀態(string _)
    {
        var js = ReadRunsJs();
        var helper = ExtractBlock(js, "function applyPrtgOperationalStatus(");
        Assert.False(string.IsNullOrWhiteSpace(helper), "擷取不到 applyPrtgOperationalStatus 主體");
        var refresh = ExtractBlock(js, "async function refreshScheduleStatus(");
        Assert.Contains("applyPrtgOperationalStatus(status)", refresh);

        const string nodeScript = @"
const vm = require('node:vm');
const assert = require('node:assert/strict');
const helper = process.argv[1];
const calls = [];
const hint = { textContent: '' };
const context = {
  prtgFetchStrategy: null,
  renderPrtgModuleState: (...args) => calls.push(args),
  document: { getElementById: id => id === 'prtg-backfill-days-hint' ? hint : null }
};
vm.runInNewContext(`${helper}; applyPrtgOperationalStatus({ prtgEnabled: false, prtgCredentialState: 'undecryptable', prtgValueFetchScope: 'Triggered', prtgFetchStrategy: 'Conservative', prtgBackfillDays: 7 });`, context);
vm.runInNewContext(`applyPrtgOperationalStatus({ prtgEnabled: true, prtgCredentialState: 'ok', prtgValueFetchScope: 'All', prtgFetchStrategy: 'Aggressive', prtgBackfillDays: 30 });`, context);
assert.deepEqual(calls, [[false, 'Triggered', 'Conservative', 'undecryptable'], [true, 'All', 'Aggressive', 'ok']]);
assert.equal(context.prtgFetchStrategy, 'Aggressive');
assert.equal(hint.textContent, '往前 30 天');
console.log('PASS operational status refresh');
";
        var r = NodeRuntime.RunOrFail(
            new[] { "--eval", nodeScript, helper },
            timeout: TimeSpan.FromSeconds(15), label: "運作摘要 Node 行為測試");
        var stdout = r.Stdout;
        var stderr = r.Stderr;
        Assert.True(r.ExitCode == 0, $"運作摘要行為測試失敗：{stdout}{stderr}");
        Assert.Contains("PASS operational status refresh", stdout);
    }


    /// <summary>C5：兩顆停止鈕的 click 處理各自有 withBusy 防連點。</summary>
    [Fact]
    public void 兩顆停止鈕的click處理都有withBusy()
    {
        var js = ReadRunsJs();

        var stopBody = ExtractBlock(js, "document.getElementById('schedule-stop')?.addEventListener('click'");
        Assert.False(string.IsNullOrWhiteSpace(stopBody), "擷取不到 schedule-stop 的 click 處理");
        Assert.Contains("withBusy(", stopBody);
        Assert.Contains("restore()", stopBody);

        var aiStopBody = ExtractBlock(js, "document.getElementById('schedule-ai-stop')?.addEventListener('click'");
        Assert.False(string.IsNullOrWhiteSpace(aiStopBody), "擷取不到 schedule-ai-stop 的 click 處理");
        Assert.Contains("withBusy(", aiStopBody);
        Assert.Contains("restore()", aiStopBody);
    }

    /// <summary>
    /// C4：PRTG 啟用旗標三態收緊——只認明確 true。
    /// 改動前有 7 個判斷點（6 個 `=== false` ＋ 1 個 `=== true`），本輪把那 6 個改成 `!== true`，
    /// 判斷點總數維持 7。
    /// </summary>
    [Fact]
    public void PRTG啟用旗標判斷只認true()
    {
        var js = ReadRunsJs();

        Assert.Equal(0, CountOccurrences(js, "prtgModuleEnabled === false"));
        Assert.Equal(2, CountOccurrences(js, "prtgModuleEnabled !== true"));
        Assert.Equal(1, CountOccurrences(js, "prtgModuleEnabled === true"));

        // 判斷點總數（不含宣告與 renderPrtgModuleState 的指派）
        var judgements = System.Text.RegularExpressions.Regex.Matches(
            js, @"prtgModuleEnabled\s*(===|!==)\s*(true|false)").Count;
        Assert.Equal(3, judgements);

        // 輪詢寫入點與點擊時的第二道檢查都要改到
        var syncPoll = ExtractBlock(js, "async function refreshPrtgSyncStatus(");
        Assert.False(string.IsNullOrWhiteSpace(syncPoll), "擷取不到 refreshPrtgSyncStatus 主體");
        // 啟動已移往維護頁；正在執行的工作即使模組停用仍須能停止。
        Assert.Contains("cancelBtn && canMaintainSchedule", syncPoll);
        Assert.DoesNotContain("prtg-sync-start", syncPoll);

        var syncBind = ExtractBlock(js, "function bindPrtgSync(");
        Assert.False(string.IsNullOrWhiteSpace(syncBind), "擷取不到 bindPrtgSync 主體");
        Assert.DoesNotContain("prtg-sync-start", syncBind);

        var backfillBind = ExtractBlock(js, "function bindPrtgBackfill(");
        Assert.False(string.IsNullOrWhiteSpace(backfillBind), "擷取不到 bindPrtgBackfill 主體");
        Assert.DoesNotContain("prtg-backfill-start", backfillBind);
    }

    /// <summary>C6：強制重跑 modal 在窗口內有新執行開始時停用確認鈕，且文案帶出觸發者。</summary>
    [Fact]
    public void 強制重跑modal有防護與觸發者文案()
    {
        var js = ReadRunsJs();
        var body = ExtractBlock(js, "function renderAiRerunModal(");
        Assert.False(string.IsNullOrWhiteSpace(body), "擷取不到 renderAiRerunModal 主體");

        // 「非執行中 → 執行中」的轉折才封鎖，且只在 modal 開著時
        Assert.Contains("aiRerunModalOpen", body);
        Assert.Contains("!wasAiScheduleRunning", body);
        Assert.Contains("confirmBtn.disabled = blocked", body);
        Assert.Contains("schedule-ai-rerun-blocked", body);
        // 帶出觸發者，AI 沒在跑時不顯示
        Assert.Contains("triggerText", body);
        Assert.Contains("status.isRunning", body);

        // 關閉 modal 後恢復可用
        var hidden = ExtractBlock(js, "aiRerunModalEl?.addEventListener('hidden.bs.modal'");
        Assert.False(string.IsNullOrWhiteSpace(hidden), "擷取不到 modal 關閉處理");
        Assert.Contains("confirmBtn.disabled = false", hidden);

        // AI 狀態輪詢每一輪都要套用
        var aiBody = ExtractBlock(js, "function applyAiScheduleStatus(");
        Assert.Contains("renderAiRerunModal(status)", aiBody);

        var cshtml = ReadRunsCshtml();
        Assert.Contains("id=\"schedule-ai-rerun-current\"", cshtml);
        Assert.Contains("id=\"schedule-ai-rerun-blocked\"", cshtml);
    }

    /// <summary>本輪新增的頂層函式各只定義一次（同名重複定義會無聲覆蓋前者）。</summary>
    [Fact]
    public void 本輪新增的頂層函式各只定義一次()
    {
        var js = ReadRunsJs();
        foreach (var name in new[] { "renderAiActionsHint", "renderAiRerunModal" })
        {
            var count = System.Text.RegularExpressions.Regex.Matches(
                js, $@"^function {name}\s*\(", System.Text.RegularExpressions.RegexOptions.Multiline).Count;
            Assert.True(count == 1, $"{name} 應只定義一次，實得 {count}");
        }
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var idx = 0;
        while ((idx = haystack.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += needle.Length;
        }
        return count;
    }
    [Fact]
    public void RunsPage_PRTG待補評估與上一趟異常欄位存在()
    {
        var cshtml = ReadRunsCshtml();
        Assert.Contains("prtg-pending-reeval-row", cshtml);
        Assert.Contains("prtg-last-issue-row", cshtml);

        var js = ReadRunsJs();
        Assert.Contains("prtgPendingDays", js);
        Assert.Contains("prtgLastIssueOutcome", js);
    }

    [Fact]
    public void RunsJs狀態色與charts_js不寫死色值_改讀token()
    {
        var root = FindRepoRoot();
        var js = Path.Combine(root, "LogForesight.Web", "wwwroot", "js");
        var runs = File.ReadAllText(Path.Combine(js, "pages", "runs.js"));
        var charts = File.ReadAllText(Path.Combine(js, "core", "charts.js"));
        var css = SiteCss.Read();

        Assert.Empty(System.Text.RegularExpressions.Regex.Matches(runs, "#[0-9a-fA-F]{6}"));
        Assert.Equal(0, CountOccurrences(charts, "rgba("));
        foreach (var token in new[] { "--lf-success-muted", "--lf-chart-tooltip-bg", "--lf-chart-grid" })
        {
            Assert.Contains(token, css);
        }

        Assert.Contains("--lf-success-muted", runs);
        Assert.Contains("--lf-chart-tooltip-bg", charts);
        Assert.Contains("--lf-chart-grid", charts);
    }

    /// <summary>PRTG 卡「回填狀態」從未回填過時寫「尚未回填」，初值「載入中…」（第 57 輪批次C-3）。</summary>
    [Fact]
    public void PRTG卡回填狀態_從未回填顯示尚未回填_初值載入中()
    {
        var root = FindRepoRoot();
        var js = File.ReadAllText(Path.Combine(root, "LogForesight.Web", "wwwroot", "js", "pages", "runs.js"));
        var cshtml = File.ReadAllText(Path.Combine(root, "LogForesight.Web", "Views", "Pages", "Runs.cshtml"));
        var render = js[js.IndexOf("function renderPrtgBackfillStatus(status)", StringComparison.Ordinal)..];
        render = render[..render.IndexOf("\nasync function ", StringComparison.Ordinal)];
        Assert.Contains("statusEl.textContent = '尚未回填';", render);
        Assert.DoesNotContain("statusEl.textContent = '';", render);
        Assert.Contains("class=\"lf-kv__value lf-pending\" id=\"prtg-backfill-status\"></span>", cshtml);
    }

    /// <summary>
    /// AI 卡：待補 0 件時，AI 未設定或資料校正中不得寫成「已全部完成」，且這兩種原因要顯示說明（第 57 輪批次C-2）。
    /// </summary>
    [Fact]
    public void AI卡待補0件時依閒置原因說明_不把未設定或校正中寫成已完成()
    {
        var js = File.ReadAllText(Path.Combine(FindRepoRoot(), "LogForesight.Web", "wwwroot", "js", "pages", "runs.js"));
        Assert.Contains(": status.idleReason === 'disabled' ? '0 件（AI 服務未設定）'", js);
        Assert.Contains(": status.idleReason === 'backfill-pending' ? '0 件（資料校正中，稍後再看）'", js);
        Assert.Contains("if (!status.isRunning && (status.pendingTotal > 0 || ['disabled', 'backfill-pending', 'no-window'].includes(status.idleReason))) {", js);
        Assert.DoesNotContain("存量校正回填尚未完成", js);
    }

    /// <summary>
    /// 立即執行 modal：手動回填執行中時說明這趟 PRTG 會先等它（docs/PRTG-SPEC.md §5a）。
    /// 不另開確認框；提示跟著回填狀態輪詢切換，接續回填（tail）不提示，開 modal 時重查一次。
    /// </summary>
    [Fact]
    public void 立即執行Modal在手動回填執行中顯示等待提示()
    {
        var root = FindRepoRoot();
        var cshtml = File.ReadAllText(Path.Combine(root, "LogForesight.Web", "Views", "Pages", "Runs.cshtml"));
        var js = File.ReadAllText(Path.Combine(root, "LogForesight.Web", "wwwroot", "js", "pages", "runs.js"));
        var phases = File.ReadAllText(Path.Combine(root, "LogForesight.Web", "wwwroot", "js", "core", "run-phases.js"));

        var modalStart = cshtml.IndexOf("id=\"run-now-modal\"", StringComparison.Ordinal);
        var hintAt = cshtml.IndexOf("id=\"run-now-prtg-backfill-hint\"", StringComparison.Ordinal);
        Assert.True(modalStart >= 0 && hintAt > modalStart, "提示必須在立即執行 modal 內");
        Assert.Contains("最多等 30 分鐘", cshtml[hintAt..cshtml.IndexOf("</div>", hintAt, StringComparison.Ordinal)]);

        // 提示看排程狀態的布林（體檢輪）：回填狀態端點對權限只及部分主機的維護者回 403，用它當依據提示永遠不出現
        Assert.Contains("backfillHint.hidden = !status.prtgBackfillWaiting", js);
        Assert.DoesNotContain("status.runKind !== 'tail'", js);
        var openHandler = js[js.IndexOf("getElementById('schedule-run-now')", StringComparison.Ordinal)..];
        Assert.True(openHandler.IndexOf("refreshScheduleStatus()", StringComparison.Ordinal) <
                    openHandler.IndexOf("runNowModal.show()", StringComparison.Ordinal));
        Assert.Contains("'prtg-wait-sync': '等待 PRTG 手動作業（同步／回填）結束", phases);

        var dto = File.ReadAllText(Path.Combine(root, "LogForesight.Web", "Models", "Dto", "ScheduleDtos.cs"));
        Assert.Contains("public bool PrtgBackfillWaiting", dto);
    }

    /// <summary>批次D：匯出分析資料鈕預設隱藏、異常彙總等級下拉有可見 label、不含 inline style。</summary>
    [Fact]
    public void 匯出鈕預設隱藏且等級下拉有label且無inlineStyle()
    {
        var root = FindRepoRoot();
        var view = File.ReadAllText(Path.Combine(root, "LogForesight.Web", "Views", "Pages", "Runs.cshtml"));
        var js = File.ReadAllText(Path.Combine(root, "LogForesight.Web", "wwwroot", "js", "pages", "runs.js"));

        Assert.Matches("id=\"runs-export-wrap\"", view);
        Assert.Matches("class=\"[^\"]*\\bd-none\\b[^\"]*\" id=\"runs-export-wrap\"", view);
        Assert.Contains("匯出分析資料", view);
        // 體檢輪：等級變數的初值要讀下拉目前的值（重新整理後瀏覽器可能還原表單狀態）
        Assert.Contains("normalizeMinLevel(document.getElementById('run-errors-level')?.value)", js);
        Assert.Contains("自由文字無法保證完全遮除", view);
        Assert.Contains("<label class=\"lf-text-label mb-0\" for=\"run-errors-level\">顯示等級</label>", view);
        Assert.Contains("id=\"run-errors-level\"", view);
        Assert.Matches("class=\"[^\"]*\\bd-none\\b[^\"]*\" id=\"run-errors-notice\"", view);
        Assert.DoesNotContain("style=", view);

        Assert.Contains("hasCapability(user, 'ViewAll')", js);
        Assert.Contains("timeoutMs: 300000, silent: true", js);
        Assert.Contains("run-diagnostics-${days}d.json", js);
        Assert.Contains("minLevel=${errorsMinLevel}", js);
        Assert.Contains("title: '影響趟數'", js);
        Assert.DoesNotContain("style=", js);
    }

    /// <summary>PRTG 維護頁「檢視該趟執行」以 ?run=id 直接開執行詳情；AI 設定狀態跟著 ai-status 即時更新。</summary>
    [Fact]
    public void 執行詳情深連結與AI設定狀態即時同步()
    {
        var root = FindRepoRoot();
        var js = File.ReadAllText(Path.Combine(root, "LogForesight.Web", "wwwroot", "js", "pages", "runs.js"));

        Assert.Contains("new URLSearchParams(location.search).get('run')", js);
        Assert.Contains("showDetail(Number(linkedRunId))", js);
        Assert.Contains("aiAvailable = status.idleReason !== 'disabled';", js);
    }

    [Fact]
    public void PRTG停用提示的影響說明收進問號()
    {
        var cshtml = ReadRunsCshtml();
        var start = cshtml.IndexOf("id=\"prtg-disabled-hint\"", StringComparison.Ordinal);
        var end = cshtml.IndexOf("id=\"prtg-credential-hint\"", start, StringComparison.Ordinal);
        var hint = cshtml[start..end];
        var help = System.Text.RegularExpressions.Regex.Match(hint, "<button[^>]*class=\"lf-help\"[\\s\\S]*?</button>");
        Assert.True(help.Success, "停用提示裡要有 ?");
        Assert.Contains("停用時排程擷取與回填不執行", help.Value);
        Assert.DoesNotContain("停用時排程擷取", hint.Replace(help.Value, ""));
    }

    [Fact]
    public void AI閒置原因backoff有文案_只在仍有待補時顯示並可帶重試時間()
    {
        var js = ReadRunsJs();
        Assert.Contains("'backoff': '上一輪沒有進度，暫停自動重試中（可按「立即補跑 AI」）'", js);

        // 待補已是 0 件時沒有東西可以補跑，退避提示不出現（不放進「待補 0 件也顯示」的例外清單）
        var aiBody = ExtractBlock(js, "function applyAiScheduleStatus(");
        Assert.Contains("['disabled', 'backfill-pending', 'no-window'].includes(status.idleReason)", aiBody);
        Assert.DoesNotContain("'backfill-pending', 'backoff']", aiBody);
        Assert.Contains("aiIdleHintText(status)", aiBody);

        var hintBody = ExtractBlock(js, "function aiIdleHintText(");
        Assert.Contains("status.nextRetryAt", hintBody);
        Assert.Contains("再試", hintBody);
    }
}
