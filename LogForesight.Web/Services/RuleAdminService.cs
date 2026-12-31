using LogForesight.Web.Auth;
using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;
using LogForesight.Core.Service;
using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Core.Analysis;
using System.Diagnostics;

namespace LogForesight.Web.Services;

/// <summary>
/// 規則維護（docs/WEB-SPEC.md §9.7）。
///
/// **四層保護**（2026-07-21 定案）：
/// | 操作 | builtin | custom |
/// |---|---|---|
/// | 停用/啟用 | ✅ | ✅ |
/// | 修改內容 | ✅（標示「已修改」） | ✅ |
/// | 刪除 | ❌ | ✅ |
/// | 回復預設 | ✅（自原廠種子還原） | — |
///
/// **儲存前一律跑 <see cref="RuleValidator"/>**——把規則驗證內建進儲存路徑，
/// 而不是指望使用者改完記得另外去驗證。驗證不過就拒絕寫入，rules.json 永遠是合格的。
/// </summary>
public class RuleAdminService
{
    private readonly IKnownIssueRuleStore _rules;
    private readonly IRuleSeedStore _seeds;
    private readonly ISuppressionStore _suppressions;
    private readonly IUserStore _users;
    private readonly ICurrentUser _currentUser;
    private readonly IAuditService _audit;
    private readonly IHostGroupStore _hostGroups;
    private readonly IHostStore _hosts;
    private readonly bool _hostStoreConfigured;
    private readonly IIssueAggregateQuery _issueAggregateQuery;
    private readonly PrtgValueAssessment? _valueAssessment;
    private readonly ISystemSettingsStore? _systemSettings;
    private readonly IVisibilityService? _visibility;
    private readonly TimeProvider _clock;

    /// <summary>規則試算（F19-2）回看的天數</summary>
    public const int TrialWindowDays = 30;

    /// <summary>抑制影響面預覽（回饋十四輪 C1）的比對窗口天數，與規則清單頁「近 N 日」等處的既有慣例一致</summary>
    private const int SuppressionPreviewWindowDays = 14;

    public RuleAdminService(
        IKnownIssueRuleStore rules,
        IRuleSeedStore seeds,
        ISuppressionStore suppressions,
        IUserStore users,
        ICurrentUser currentUser,
        IAuditService audit,
        IHostGroupStore hostGroups,
        IHostStore? hosts,
        IIssueAggregateQuery issueAggregateQuery,
        PrtgValueAssessment? valueAssessment = null,
        ISystemSettingsStore? systemSettings = null,
        IVisibilityService? visibility = null,
        TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _rules = rules;
        _seeds = seeds;
        _suppressions = suppressions;
        _users = users;
        _currentUser = currentUser;
        _audit = audit;
        _hostGroups = hostGroups;
        _hosts = hosts!;
        _hostStoreConfigured = hosts is not null;
        _issueAggregateQuery = issueAggregateQuery;
        _valueAssessment = valueAssessment;
        _systemSettings = systemSettings;
        _visibility = visibility;
    }

    public List<RuleDto> GetRules()
    {
        var content = LoadContent();
        var seeds = _seeds.GetAll().ToDictionary(s => s.RuleId, StringComparer.OrdinalIgnoreCase);
        var suppressions = _suppressions.LoadAll();
        var groupNames = LoadGroupNames();
        var matchOrderByRuleId = ComputeMatchOrders(content.Rules);

        return content.Rules.Select(rule =>
            ToDto(rule, seeds, suppressions, content.SeedVersion, groupNames, matchOrderByRuleId[rule.Id])).ToList();
    }

    /// <summary>
    /// 比對順序（回饋十五輪 B-1）：FindRule／FindLinuxRule 依清單順序取第一個命中的規則，
    /// 這是規則系統最重要的語意，過去畫面上完全看不到、也無從調整——使用者無法判斷自己
    /// 有沒有踩到遮蔽問題。這裡算出「同平台規則在儲存清單中的序位」（1-based，含停用規則，
    /// 順序是清單事實，停用只是不參與比對）供清單頁顯示為唯讀欄，Windows／Linux 分開計數
    /// （FindRule／FindLinuxRule 是兩套獨立比對邏輯，順序互不影響）。GroupBy 保留原始清單內的
    /// 相對順序（LINQ 的既有保證），這裡不需要額外排序。
    /// </summary>
    private static Dictionary<string, int> ComputeMatchOrders(List<KnownIssueRule> rules)
    {
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var platformGroup in rules.GroupBy(r => r.Platform, StringComparer.OrdinalIgnoreCase))
        {
            int order = 1;
            foreach (var rule in platformGroup)
            {
                result[rule.Id] = order++;
            }
        }
        return result;
    }

    /// <summary>群組 Id → 名稱，供抑制 DTO 帶出可讀名稱用。一次整份撈出避免每筆抑制各查一次 store。</summary>
    private Dictionary<long, string> LoadGroupNames() =>
        _hostGroups.GetAll().ToDictionary(g => g.GroupId, g => g.GroupName);

    /// <summary>內建規則升級橫幅（docs/archive/WEB-SCHEDULER-PLAN.md §1.4.9）：庫內版本 &lt; 程式目前的種子版本時顯示</summary>
    public RuleImportStatusDto GetImportStatus()
    {
        var current = LoadContent().SeedVersion;
        var latest = KnownIssueSeed.Version;
        return new RuleImportStatusDto { CurrentSeedVersion = current, LatestSeedVersion = latest, HasUpdate = current < latest };
    }

    public RuleImportPreviewDto PreviewImport(bool overwriteBuiltin) =>
        ToImportPreviewDto(RuleImportPlanner.BuildPlan(LoadContent().Rules, KnownIssueSeed.CreateRules(), overwriteBuiltin));

    public RuleImportApplyResultDto ApplyImport(bool overwriteBuiltin)
    {
        var existingRules = LoadContent().Rules;
        var plan = RuleImportPlanner.BuildPlan(existingRules, KnownIssueSeed.CreateRules(), overwriteBuiltin);
        var importedRuleIds = plan.Items
            .Where(i => i.Action is RuleImportAction.Added or RuleImportAction.UpdatedBuiltin)
            .Select(i => i.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var diskRule in plan.ResultingRules.Where(IsEnabledDiskTrendRule).Where(r => importedRuleIds.Contains(r.Id)))
        {
            ValidateDiskTrendThresholds(diskRule.PrtgDiskTrendThresholds);
            EnsureDiskTrendCanBeEnabled(diskRule);
        }
        foreach (var trendRule in plan.ResultingRules.Where(IsEnabledTrendRule).Where(r => importedRuleIds.Contains(r.Id)))
        {
            ValidateTrendThresholds(trendRule.PrtgTrendThresholds);
            EnsureTrendCanBeEnabled(trendRule);
        }
        if (plan.Added == 0 && plan.Updated == 0)
            throw DomainException.Validation("沒有需要套用的變更（可能已經是最新版本，或未修改的 builtin 規則需要勾選「連同已修改的內建規則一併覆蓋」）。");

        // 以臨界區內的最新規則重算計畫再寫入，與 SaveRule 並發時不互相覆蓋
        RuleValidationOutcome validation = null!;
        plan = _rules.Update(fresh =>
        {
            var freshPlan = RuleImportPlanner.BuildPlan(fresh.Rules, KnownIssueSeed.CreateRules(), overwriteBuiltin);
            fresh.SchemaVersion = RuleFileContent.CurrentSchemaVersion;
            fresh.SeedVersion = KnownIssueSeed.Version;
            fresh.Rules = freshPlan.ResultingRules;
            validation = RuleValidator.Validate(fresh.Rules);
            return freshPlan;
        });

        _audit.Record(
            action: AuditActions.RuleSeedImport,
            summary: $"匯入內建規則更新至 v{KnownIssueSeed.Version}：新增 {plan.Added} 條、更新 {plan.Updated} 條" +
                     (overwriteBuiltin ? "（含覆蓋已修改的內建規則）" : ""),
            targetKind: "rule",
            detail: new { plan.Added, plan.Updated, OverwriteBuiltin = overwriteBuiltin, SeedVersion = KnownIssueSeed.Version });

        var warnings = validation.ShadowWarnings
            .Concat(validation.SkippedRules.Select(s => $"規則 {s.Rule.Id} 不合格：{s.Reason}（下次啟動時會被跳過，不影響其餘規則）"))
            .ToList();

        return new RuleImportApplyResultDto { Added = plan.Added, Updated = plan.Updated, Warnings = warnings };
    }

    private static RuleImportPreviewDto ToImportPreviewDto(RuleImportPlan plan) => new()
    {
        Added = plan.Added,
        Updated = plan.Updated,
        Skipped = plan.Skipped,
        Conflicts = plan.Conflicts,
        Items = plan.Items.Select(i => new RuleImportItemDto
        {
            Id = i.Id,
            Action = i.Action switch
            {
                RuleImportAction.Added => "added",
                RuleImportAction.UpdatedBuiltin => "updated",
                RuleImportAction.SkippedUnchanged => "skipped_unchanged",
                RuleImportAction.SkippedModifiedBuiltin => "skipped_modified",
                RuleImportAction.Conflict => "conflict",
                _ => "unknown"
            },
            ActionText = i.Action switch
            {
                RuleImportAction.Added => "新增",
                RuleImportAction.UpdatedBuiltin => "更新",
                RuleImportAction.SkippedUnchanged => "略過（未變更）",
                RuleImportAction.SkippedModifiedBuiltin => "略過（已修改）",
                RuleImportAction.Conflict => "衝突",
                _ => i.Action.ToString()
            },
            Detail = i.Detail
        }).ToList()
    };

    public RuleValidationDto ValidateRule(SaveRuleRequest request)
    {
        // 編號一律先去空白再比對：比對與儲存若一邊去、一邊沒去，「custom-x 」會繞過重複檢查存出兩條同編號規則
        request.Id = request.Id?.Trim() ?? string.Empty;
        var content = LoadContent();
        var candidate = BuildRule(request, content.Rules
            .FirstOrDefault(r => string.Equals(r.Id, request.Id, StringComparison.OrdinalIgnoreCase)));

        // 把候選規則放回完整清單一起驗證：單條合格不代表放進整份規則表就合格
        // （Id 重複、被前面的規則遮蔽，都要看整體才知道）
        var candidateList = content.Rules
            .Select(r => string.Equals(r.Id, candidate.Id, StringComparison.OrdinalIgnoreCase) ? candidate : r)
            .ToList();

        if (!candidateList.Any(r => string.Equals(r.Id, candidate.Id, StringComparison.OrdinalIgnoreCase)))
            candidateList.Add(candidate);

        var outcome = RuleValidator.Validate(candidateList);

        var errors = outcome.SkippedRules
            .Where(s => string.Equals(s.Rule.Id, candidate.Id, StringComparison.OrdinalIgnoreCase))
            .Select(s => s.Reason)
            .ToList();

        var warnings = outcome.ShadowWarnings
            .Where(w => w.Contains(candidate.Id, StringComparison.OrdinalIgnoreCase))
            .ToList();

        return new RuleValidationDto
        {
            IsValid = errors.Count == 0,
            Errors = errors,
            Warnings = warnings
        };
    }

    public RuleDto SaveRule(SaveRuleRequest request)
    {
        request.Id = request.Id?.Trim() ?? string.Empty;
        var content = LoadContent();
        var existing = content.Rules
            .FirstOrDefault(r => string.Equals(r.Id, request.Id, StringComparison.OrdinalIgnoreCase));

        var isNew = existing == null;

        // 畫面送的是「新增」、編號卻已存在：這是撞號，不是別人同時改過它——回驗證錯誤（編輯既有規則沒帶版本仍是 409，見下）
        if (request.IsNew && existing != null)
            throw DomainException.Validation($"規則編號「{existing.Id}」已存在，請改用其他編號；要修改既有規則請從清單開啟它。");

        if (isNew && !request.Id.StartsWith("custom-", StringComparison.OrdinalIgnoreCase))
        {
            // 新規則一律 custom- 前綴：builtin 的命名空間屬於程式內建種子，
            // 讓使用者能造出 builtin- 開頭的規則，日後內建規則升級比對時會產生無解的衝突
            throw DomainException.Validation("新增的規則 Id 必須以「custom-」開頭，以區別於程式內建規則。");
        }

        var rule = BuildRule(request, existing);
        if (IsDiskTrendRule(rule)) ValidateDiskTrendThresholds(rule.PrtgDiskTrendThresholds);
        if (IsEnabledDiskTrendRule(rule)) EnsureDiskTrendCanBeEnabled(rule);
        if (IsTrendRule(rule)) ValidateTrendThresholds(rule.PrtgTrendThresholds);
        if (IsEnabledTrendRule(rule)) EnsureTrendCanBeEnabled(rule);

        // 儲存前驗證：把規則驗證內建進儲存路徑（§9.7）
        var validation = ValidateRule(request);
        if (!validation.IsValid)
            throw DomainException.Validation("規則不合格，未儲存：" + string.Join("；", validation.Errors));

        // 版本比對與寫入在同一個臨界區：上面的驗證用的是開始時讀到的快照，真正寫入前要以
        // 「此刻最新的內容」再比一次版本（讀與寫之間不得被另一個儲存插入），不同就整筆不寫、不記稽核。
        _rules.Update<object?>(fresh =>
        {
            var current = fresh.Rules
                .FirstOrDefault(r => string.Equals(r.Id, request.Id, StringComparison.OrdinalIgnoreCase));
            if (isNew)
            {
                // 新增沒有舊版本；但同編號剛被別人建立就是衝突（否則會產生兩條同編號規則）
                if (current != null) throw ConcurrentUpdateException.StaleVersion();
                fresh.Rules.Add(rule);
            }
            else
            {
                if (current == null ||
                    !string.Equals(request.Version, KnownIssueRuleVersion.Of(current), StringComparison.Ordinal))
                    throw ConcurrentUpdateException.StaleVersion();
                fresh.Rules[fresh.Rules.IndexOf(current)] = rule;
            }
            return null;
        });

        _audit.Record(
            action: isNew ? AuditActions.RuleCreate : AuditActions.RuleUpdate,
            summary: isNew
                ? $"新增規則 {rule.Id}（{rule.SourcePattern}／{rule.Category}／{rule.Severity}）"
                : $"修改規則 {rule.Id}：{rule.Description}",
            targetKind: "rule",
            targetId: rule.Id,
            detail: new { rule.SourcePattern, rule.EventIds, Category = rule.Category.ToString(), Severity = rule.Severity.ToString(), rule.CountThreshold });

        return GetRules().First(r => string.Equals(r.Id, rule.Id, StringComparison.OrdinalIgnoreCase));
    }

    public void SetEnabled(string ruleId, bool enabled)
    {
        var content = LoadContent();
        var index = content.Rules.FindIndex(r => string.Equals(r.Id, ruleId, StringComparison.OrdinalIgnoreCase));
        if (index < 0) throw DomainException.NotFound("找不到這條規則。");

        var rule = content.Rules[index];
        if (enabled && PrtgRuleCatalog.IsRetired(rule.PrtgRuleCode))
            throw DomainException.Validation(PrtgRuleCatalog.RetiredRuleNote);
        if (enabled && IsDiskTrendRule(rule))
        {
            ValidateDiskTrendThresholds(rule.PrtgDiskTrendThresholds);
            EnsureDiskTrendCanBeEnabled(rule);
        }
        if (enabled && IsTrendRule(rule))
        {
            ValidateTrendThresholds(rule.PrtgTrendThresholds);
            EnsureTrendCanBeEnabled(rule);
        }
        // stampModified: false——「已修改」徽章指的是**內容**被改過（決定程式改版時
        // 要不要跟進新種子），啟用/停用是獨立的營運狀態（--overwrite-builtin 本來就會保留它）。
        // 只停用就掛上「已修改」會讓人誤以為內容動過，該查的差異其實不存在。
        // 寫入在臨界區內以最新內容套用，與 SaveRule 並發時不互相覆蓋（不需版本比對）
        _rules.Update<object?>(fresh =>
        {
            var freshIndex = fresh.Rules.FindIndex(r => string.Equals(r.Id, ruleId, StringComparison.OrdinalIgnoreCase));
            if (freshIndex < 0) throw DomainException.NotFound("找不到這條規則。");
            fresh.Rules[freshIndex] = CloneWith(fresh.Rules[freshIndex], enabled: enabled, stampModified: false);
            return null;
        });

        _audit.Record(
            action: enabled ? AuditActions.RuleEnable : AuditActions.RuleDisable,
            summary: $"{(enabled ? "啟用" : "停用")}規則 {ruleId}（{rule.Description}）" +
                     (enabled ? "" : "。停用只影響規則命中的分類與知識庫，趨勢層與關聯層對同一事件的偵測不受影響"),
            targetKind: "rule",
            targetId: ruleId);
    }

    /// <summary>草稿試算只讀已落地資料；每頁最多 100 列（日 × sensor），日期最多 730 個已完成日。</summary>
    public DiskTrendRulePreviewDto PreviewDiskTrend(DiskTrendRulePreviewRequest request, CancellationToken cancellationToken = default)
    {
        if (request is null) throw DomainException.Validation("磁碟趨勢預覽要求不可為空。");
        if (request.Rule is null) throw DomainException.Validation("磁碟趨勢預覽必須包含規則草稿。");
        if (_visibility is null || !_hostStoreConfigured)
            throw DomainException.Forbidden("無法確認全站 PRTG 主機可見範圍，拒絕進行磁碟趨勢預覽。");
        var hostSnapshot = _hosts.CapturePrtgSnapshot();
        RequireFullPrtgHostVisibility(hostSnapshot);
        if (_valueAssessment is null) throw DomainException.Validation("磁碟趨勢評估服務尚未就緒。");
        var today = DateOnly.FromDateTime(DateTime.Today);
        var from = request.FromDate;
        var through = request.ThroughDate;
        if (from > through || through >= today || through.DayNumber - from.DayNumber >= 730)
            throw DomainException.Validation("預覽日期必須為 1 至 730 個已完成日期，且不可包含今天。");
        var validation = ValidateRule(request.Rule);
        if (!validation.IsValid)
            throw DomainException.Validation("草稿規則不合格，無法預覽：" + string.Join("；", validation.Errors));
        var draft = BuildRule(request.Rule, LoadContent().Rules.FirstOrDefault(r => r.Id.Equals(request.Rule.Id, StringComparison.OrdinalIgnoreCase)));
        var isDisk = IsDiskTrendRule(draft);
        var isTrend = IsTrendRule(draft);
        if (!isDisk && !isTrend) throw DomainException.Validation("草稿必須是 disk_free_trend 或數值趨勢規則。");

        int windowDays;
        int minValidDays;
        string? category;
        Func<PrtgValueAssessmentRow, DateOnly, string, DiskTrendPreviewSensorDto> evaluateRow;

        if (isDisk)
        {
            ValidateDiskTrendThresholds(draft.PrtgDiskTrendThresholds);
            var thresholds = draft.PrtgDiskTrendThresholds!;
            windowDays = thresholds.RecentWindowDays;
            minValidDays = thresholds.MinimumValidDays;
            category = PrtgSensorCategories.Disk;
            evaluateRow = (row, day, deviceName) =>
            {
                var dataReady = row.Reason == PrtgValueReason.Ready;
                var semanticReady = row.Semantic == PrtgValueSemantic.DiskPercentFree;
                var trend = dataReady && semanticReady
                    ? PrtgDiskTrendEvaluator.Evaluate(row.Daily.Select(d => new PrtgDiskTrendDay(d.Day, d.Value)).ToArray(), thresholds)
                    : null;
                var wouldHit = PrtgValueAssessment.DiskTrendFinding(row, draft, deviceName, day, out var explanation) is not null;
                return new DiskTrendPreviewSensorDto
                {
                    SensorObjid = row.Sensor.SensorObjid, DeviceObjid = row.Sensor.DeviceObjid, HostId = row.Sensor.HostId,
                    CompletedDate = day, VerifiedCandidate = row.Reason != PrtgValueReason.MappingInvalid,
                    DataReady = dataReady, SemanticReady = semanticReady, Applicable = dataReady && semanticReady,
                    Eligible = trend is not null && trend.Outcome != PrtgDiskTrendOutcome.InsufficientData,
                    WouldHit = wouldHit,
                    ExclusionReason = !dataReady ? row.Reason.ToString() : !semanticReady ? nameof(PrtgValueReason.UnknownUnit) : null,
                    Reason = explanation,
                    CurrentAvailablePercent = trend?.CurrentAvailablePercent,
                    ValidDayCount = row.ValidDays,
                    UsableHours = row.Daily.Sum(d => d.UsableHours),
                    EstimatedDaysToDepletion = trend?.EstimatedDaysToDepletion,
                    EstimatedDaysToLowWater = trend?.EstimatedDaysToLowWater,
                    Reasons = trend?.Reasons ?? []
                };
            };
        }
        else
        {
            ValidateTrendThresholds(draft.PrtgTrendThresholds);
            var thresholds = draft.PrtgTrendThresholds!;
            windowDays = thresholds.WindowDays;
            minValidDays = thresholds.MinimumValidDays;
            category = PrtgRuleCatalog.TrendSensorCategory(draft.PrtgRuleCode);
            var expectedSemantic = PrtgValueAssessment.TrendSemantic(draft.PrtgRuleCode);
            var valueUnit = draft.PrtgRuleCode == PrtgRuleEvaluator.RulePingLatencyTrend ? "ms" : "%";

            evaluateRow = (row, day, deviceName) =>
            {
                var dataReady = row.Reason == PrtgValueReason.Ready;
                var semanticReady = expectedSemantic.HasValue && row.Semantic == expectedSemantic.Value;
                var result = PrtgValueAssessment.EvaluateTrend(row, draft);
                var wouldHit = PrtgValueAssessment.TrendFinding(row, draft, deviceName, day, out var explanation) is not null;
                return new DiskTrendPreviewSensorDto
                {
                    SensorObjid = row.Sensor.SensorObjid, DeviceObjid = row.Sensor.DeviceObjid, HostId = row.Sensor.HostId,
                    CompletedDate = day, VerifiedCandidate = row.Reason != PrtgValueReason.MappingInvalid,
                    DataReady = dataReady, SemanticReady = semanticReady, Applicable = dataReady && semanticReady,
                    Eligible = dataReady && semanticReady,
                    WouldHit = wouldHit,
                    ExclusionReason = !dataReady ? row.Reason.ToString() : !semanticReady ? nameof(PrtgValueReason.UnknownUnit) : null,
                    Reason = explanation,
                    CurrentValue = result?.CurrentValue,
                    ValueUnit = valueUnit,
                    ValidDayCount = row.ValidDays,
                    UsableHours = row.Daily.Sum(d => d.UsableHours),
                    Reasons = []
                };
            };
        }

        var limit = Math.Clamp(request.Limit, 1, PrtgValueAssessment.PageSize);
        var offset = Math.Max(0, request.Offset);
        var result = new DiskTrendRulePreviewDto { FromDate = from, ThroughDate = through, Offset = offset, Limit = limit };

        // 候選母體與每日管線相同：評估日的 ok／人工對應、啟用且未合併的主機、對應分類 sensor。
        var evaluationHostIds = hostSnapshot.Hosts.Where(h => h.Active && h.MergedInto == null)
            .Select(h => h.HostId).ToHashSet();
        var mirror = _valueAssessment.SensorMirror();
        var noPolicy = new HashSet<long>();
        var latestCompletedDay = DateOnly.FromDateTime(DateTime.Today.AddDays(-1));
        var page = new List<(DateOnly Day, PrtgValueSensor Sensor)>();
        var total = 0;
        for (var day = from; day <= through; day = day.AddDays(1))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidates = PrtgValueAssessment.Candidates(mirror, _valueAssessment.DeviceToHostOn(day, latestCompletedDay, evaluationHostIds),
                evaluationHostIds, noPolicy, category);
            foreach (var sensor in candidates)
            {
                if (total >= offset && page.Count < limit) page.Add((day, sensor));
                total++;
            }
        }
        result.DateSensorAssessmentRowCount = total;

        var suppressions = _suppressions.LoadAll();
        var hostsById = new Dictionary<long, WebHost?>();
        var suppressionEstimateAvailable = true;
        foreach (var group in page.GroupBy(item => item.Day))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var day = group.Key;
            var groupSensors = group.Select(item => item.Sensor).ToList();
            var deviceNames = _valueAssessment!.GetDeviceNamesByObjids(groupSensors.Select(s => s.DeviceObjid).Distinct().ToList());
            foreach (var row in _valueAssessment.AssessPage(groupSensors, day,
                         windowDays, minValidDays, latestCompletedDay))
            {
                var deviceName = PrtgValueAssessment.DeviceDisplayName(deviceNames, row.Sensor.DeviceObjid);
                var previewRow = evaluateRow(row, day, deviceName);
                if (previewRow.WouldHit)
                {
                    if (!hostsById.TryGetValue(row.Sensor.HostId, out var host))
                        hostsById[row.Sensor.HostId] = host = hostSnapshot.Find(row.Sensor.HostId)?.ToWebHost();
                    if (host is not null)
                    {
                        var active = SuppressionFilter.ActiveForHost(suppressions, host.HostName, host.GroupIds, DateTime.Now);
                        var signature = new LogIssueSignature
                        {
                            LogName = PrtgFindingMapper.PrtgLogName,
                            Source = $"PRTG:{draft.PrtgRuleCode}",
                            EventId = 0,
                            EntryType = LogEntryType.Warning,
                            EventKey = $"prtg:{draft.PrtgRuleCode}:{row.Sensor.SensorObjid}",
                            RuleId = draft.Id
                        };
                        previewRow.SuppressedByCurrentSettings = SuppressionFilter.MarkSuppressed(
                            new[] { signature }, active, new List<RuleSuppression>(), day.ToDateTime(TimeOnly.MinValue)) > 0;
                    }
                    else
                    {
                        suppressionEstimateAvailable = false;
                    }
                }
                result.Rows.Add(previewRow);
            }
        }
        result.HasMore = (long)offset + result.Rows.Count < result.DateSensorAssessmentRowCount;
        result.AssessedCount = result.Rows.Count;
        result.UniqueSensorCount = result.Rows.Select(r => r.SensorObjid).Distinct().Count();
        result.VerifiedCandidateCount = result.Rows.Count(r => r.VerifiedCandidate);
        result.DataReadyCount = result.Rows.Count(r => r.DataReady);
        result.SemanticReadyCount = result.Rows.Count(r => r.SemanticReady);
        result.ApplicableCount = result.Rows.Count(r => r.Applicable);
        result.EligibleCount = result.Rows.Count(r => r.Eligible);
        result.HitCount = result.Rows.Count(r => r.WouldHit);
        result.UniqueHitHostCount = result.Rows.Where(r => r.WouldHit).Select(r => r.HostId).Distinct().Count();
        result.UnsuppressedHitRowCount = result.Rows.Count(r => r.WouldHit && !r.SuppressedByCurrentSettings);
        result.SuppressionEstimateAvailable = suppressionEstimateAvailable;
        result.SuppressedCount = suppressionEstimateAvailable
            ? result.Rows.Count(r => r.WouldHit && r.SuppressedByCurrentSettings)
            : null;
        result.ExclusionCounts = result.Rows.Where(r => r.ExclusionReason is not null)
            .GroupBy(r => r.ExclusionReason!).ToDictionary(g => g.Key, g => g.Count());
        result.SampleHits = result.Rows.Where(r => r.WouldHit).Take(10).ToList();
        result.LatestPreviewAt = DateTime.UtcNow;
        cancellationToken.ThrowIfCancellationRequested();
        ValidatePrtgHostSnapshot(hostSnapshot);
        return result;
    }

    private void RequireFullPrtgHostVisibility(PrtgHostSnapshot snapshot)
    {
        var visibility = _visibility;
        if (visibility is null || !_hostStoreConfigured)
            throw DomainException.Forbidden("無法確認全站 PRTG 主機可見範圍，拒絕進行磁碟趨勢預覽。");

        var visible = visibility.GetVisibleHostIds(snapshot);
        if (snapshot.Hosts.Count == 0)
            throw DomainException.Forbidden("磁碟趨勢預覽依賴全站候選母體，僅可由具備全站主機可見權限的使用者查詢。");

        // ViewAll 是全站業務資料能力；維運型 ServerAdmin 不具此能力，仍由上面的可見範圍檢查拒絕。
        // ViewAll 可讀取停用／合併墓碑，因而不要求 VisibilityService 的 active-only ID 集合包含它們。
        if (_currentUser.Has(Capability.ViewAll))
            return;

        if (visible.Count == 0 || snapshot.Hosts.Any(h =>
                !visible.Contains(h.HostId) || visibility.IsCaseGrantOnly(h.HostId)))
            throw DomainException.Forbidden("磁碟趨勢預覽依賴全站候選母體，僅可由具備全站主機可見權限的使用者查詢。");
    }

    private void ValidatePrtgHostSnapshot(PrtgHostSnapshot snapshot)
    {
        // 群組、負責人或問題負責人授權可在同一份主機 blob 期間變更；
        // 使用相同不可變主機快照重算 ACL，避免沿用請求開始時的授權快取。
        RequireFullPrtgHostVisibility(snapshot);
        if (_hosts.DataVersion != snapshot.Version)
            throw DomainException.Validation("主機資料於磁碟趨勢預覽期間改變；已拒絕回傳混合版本結果，請重新預覽。");
    }

    /// <summary>
    /// 啟用條件（docs/PRTG-SPEC.md §9b）：昨天這個已完成日，至少一顆對應有效、單位可判為磁碟剩餘 %
    /// 且達最少有效日的磁碟 sensor。全站 sensor 一次只評估一頁，找到就停。
    /// </summary>
    private void EnsureDiskTrendCanBeEnabled(KnownIssueRule? candidateRule)
    {
        const string message = "目前沒有任何一顆磁碟 sensor 同時具備有效主機對應、可判的剩餘 % 單位與足夠的有效日，無法啟用規則。請至 PRTG 探測頁確認。";
        if (_valueAssessment is null || !_hostStoreConfigured) throw DomainException.Validation(message);
        var rule = candidateRule ?? LoadContent().Rules.FirstOrDefault(IsDiskTrendRule);
        var thresholds = rule?.PrtgDiskTrendThresholds ?? PrtgDiskTrendThresholds.Provisional;
        var day = DateOnly.FromDateTime(DateTime.Today.AddDays(-1));
        var evaluationHostIds = _hosts.CapturePrtgSnapshot().Hosts.Where(h => h.Active && h.MergedInto == null)
            .Select(h => h.HostId).ToHashSet();
        var candidates = _valueAssessment.Candidates(_valueAssessment.DeviceToHostOn(day, day, evaluationHostIds),
            evaluationHostIds, new HashSet<long>(), PrtgSensorCategories.Disk);
        // 有效對應日期與頁無關，迴圈外只查一次
        var okHostMapDates = candidates.Count > 0 ? _valueAssessment.ResolveOkHostMapDates(day, thresholds.RecentWindowDays) : null;
        foreach (var page in candidates.Chunk(PrtgValueAssessment.PageSize))
        {
            if (_valueAssessment.AssessPage(page, day, thresholds.RecentWindowDays, thresholds.MinimumValidDays, okHostMapDates: okHostMapDates)
                .Any(row => row.Reason == PrtgValueReason.Ready && row.Semantic == PrtgValueSemantic.DiskPercentFree))
                return;
        }
        throw DomainException.Validation(message);
    }

    private void ValidateDiskTrendThresholds(PrtgDiskTrendThresholds? thresholds)
    {
        if (thresholds is null) throw DomainException.Validation("磁碟趨勢規則缺少趨勢門檻。");
        var settings = _systemSettings?.Get();
        var effectiveRetention = settings is null ? SystemSettings.DefaultPrtgRetentionDays :
            Math.Min(settings.PrtgRetentionDays, settings.RetentionDays);
        if (thresholds.MinimumValidDays > thresholds.RecentWindowDays)
            throw DomainException.Validation($"最低有效日數 {thresholds.MinimumValidDays} 超過近期趨勢窗口 {thresholds.RecentWindowDays} 日，規則無法命中。");
        if (thresholds.RecentWindowDays > effectiveRetention)
            throw DomainException.Validation($"近期趨勢窗口 {thresholds.RecentWindowDays} 日超過目前 PRTG 有效保留期 {effectiveRetention} 日，請調低門檻或調整保留期。");
    }

    private static bool IsEnabledDiskTrendRule(KnownIssueRule r) => r.Enabled && IsDiskTrendRule(r);
    private static bool IsDiskTrendRule(KnownIssueRule r) => r.Platform.Equals("prtg", StringComparison.OrdinalIgnoreCase)
        && string.Equals(r.PrtgRuleCode, PrtgRuleEvaluator.RuleDiskFreeTrend, StringComparison.OrdinalIgnoreCase);

    private static bool IsEnabledTrendRule(KnownIssueRule r) => r.Enabled && IsTrendRule(r);
    private static bool IsTrendRule(KnownIssueRule r) => r.Platform.Equals("prtg", StringComparison.OrdinalIgnoreCase)
        && (string.Equals(r.PrtgRuleCode, PrtgRuleEvaluator.RuleMemoryUsedTrend, StringComparison.OrdinalIgnoreCase)
            || string.Equals(r.PrtgRuleCode, PrtgRuleEvaluator.RuleCpuLoadTrend, StringComparison.OrdinalIgnoreCase)
            || string.Equals(r.PrtgRuleCode, PrtgRuleEvaluator.RulePingLatencyTrend, StringComparison.OrdinalIgnoreCase));

    /// <summary>呼叫前必須已通過 <see cref="ValidateTrendThresholds"/>（門檻非 null 且合法）。</summary>
    private void EnsureTrendCanBeEnabled(KnownIssueRule rule)
    {
        const string message = "目前沒有任何一顆 sensor 同時具備有效主機對應、可判的單位與足夠的有效日，無法啟用規則。需要至少一顆對應有效、單位可判且達最少有效日的 sensor。請至系統管理 > PRTG 維護 > 環境探測的數值資料就緒度確認。";
        if (_valueAssessment is null || !_hostStoreConfigured) throw DomainException.Validation(message);
        var thresholds = rule.PrtgTrendThresholds!;
        var expectedSemantic = PrtgValueAssessment.TrendSemantic(rule.PrtgRuleCode);
        if (!expectedSemantic.HasValue) throw DomainException.Validation(message);
        var category = PrtgRuleCatalog.TrendSensorCategory(rule.PrtgRuleCode);
        var day = DateOnly.FromDateTime(DateTime.Today.AddDays(-1));
        var evaluationHostIds = _hosts.CapturePrtgSnapshot().Hosts.Where(h => h.Active && h.MergedInto == null)
            .Select(h => h.HostId).ToHashSet();
        var candidates = _valueAssessment.Candidates(_valueAssessment.DeviceToHostOn(day, day, evaluationHostIds),
            evaluationHostIds, new HashSet<long>(), category);
        // 有效對應日期與頁無關，迴圈外只查一次
        var okHostMapDates = candidates.Count > 0 ? _valueAssessment.ResolveOkHostMapDates(day, thresholds.WindowDays) : null;
        foreach (var page in candidates.Chunk(PrtgValueAssessment.PageSize))
        {
            if (_valueAssessment.AssessPage(page, day, thresholds.WindowDays, thresholds.MinimumValidDays, okHostMapDates: okHostMapDates)
                .Any(row => row.Reason == PrtgValueReason.Ready && row.Semantic == expectedSemantic.Value))
                return;
        }
        throw DomainException.Validation(message);
    }

    private void ValidateTrendThresholds(PrtgTrendThresholds? thresholds)
    {
        if (thresholds is null || !thresholds.IsValid())
            throw DomainException.Validation("趨勢規則門檻無效：觀察窗需大於等於最少有效日（≥2）且不超過 400 日、最小穩健斜率 ≥0、惡化日比例需介於 0 至 1、目標值 ≥0、預測期需在 1–365 日、近期天數需在 1 至最少有效日之間、基準倍數 ≥1。");
    }

    public void DeleteRule(string ruleId)
    {
        var content = LoadContent();
        var rule = content.Rules.FirstOrDefault(r => string.Equals(r.Id, ruleId, StringComparison.OrdinalIgnoreCase))
                   ?? throw DomainException.NotFound("找不到這條規則。");

        if (!string.Equals(rule.Origin, "custom", StringComparison.OrdinalIgnoreCase))
        {
            throw DomainException.Validation(
                $"「{ruleId}」是程式內建規則，不可刪除。若不需要它，請改為停用（可隨時恢復）。");
        }

        _rules.Update<object?>(fresh =>
        {
            var current = fresh.Rules.FirstOrDefault(r => string.Equals(r.Id, ruleId, StringComparison.OrdinalIgnoreCase))
                          ?? throw DomainException.NotFound("找不到這條規則。");
            if (!string.Equals(current.Origin, "custom", StringComparison.OrdinalIgnoreCase))
                throw DomainException.Validation(
                    $"「{ruleId}」是程式內建規則，不可刪除。若不需要它，請改為停用（可隨時恢復）。");
            fresh.Rules.Remove(current);
            return null;
        });

        // 連同該規則的抑制設定一併清除，否則會留下指向不存在規則的孤兒設定
        var removedSuppressions = _suppressions.Update(all =>
            all.RemoveAll(s => string.Equals(s.RuleId, ruleId, StringComparison.OrdinalIgnoreCase)));

        _audit.Record(
            action: AuditActions.RuleDelete,
            summary: $"刪除自訂規則 {ruleId}（{rule.Description}）" +
                     (removedSuppressions > 0 ? $"，連同 {removedSuppressions} 筆抑制設定" : ""),
            targetKind: "rule",
            targetId: ruleId,
            detail: new { rule.SourcePattern, rule.EventIds, Category = rule.Category.ToString() });
    }

    public RuleRestorePreviewDto PreviewRestore(string ruleId)
    {
        var (current, seedRule) = LoadForRestore(ruleId);
        var content = LoadContent();
        var seeds = _seeds.GetAll().ToDictionary(s => s.RuleId, StringComparer.OrdinalIgnoreCase);
        var suppressions = _suppressions.LoadAll();
        var groupNames = LoadGroupNames();
        // 回復預設只換內容不換位置，Current／Seed 兩側是同一條規則的順序
        var matchOrder = ComputeMatchOrders(content.Rules).GetValueOrDefault(current.Id);

        return new RuleRestorePreviewDto
        {
            Current = ToDto(current, seeds, suppressions, content.SeedVersion, groupNames, matchOrder),
            Seed = ToDto(seedRule, seeds, suppressions, content.SeedVersion, groupNames, matchOrder),
            Differences = Diff(current, seedRule)
        };
    }

    public RuleDto RestoreSeed(string ruleId)
    {
        var (current, seedRule) = LoadForRestore(ruleId);

        // 回復內容但**保留使用者的 Enabled 設定**——回復內容不等於重新啟用，
        // 沿用 --overwrite-builtin 的既有語意（停用不會被悄悄打開）。
        // 在臨界區內以最新內容套用，與 SaveRule 並發時不互相覆蓋
        _rules.Update<object?>(fresh =>
        {
            var index = fresh.Rules.FindIndex(r => string.Equals(r.Id, ruleId, StringComparison.OrdinalIgnoreCase));
            if (index < 0) throw DomainException.NotFound("找不到這條規則。");
            fresh.Rules[index] = CloneWith(seedRule, enabled: fresh.Rules[index].Enabled, clearModified: true);
            return null;
        });

        _audit.Record(
            action: AuditActions.RuleRestoreSeed,
            summary: $"將規則 {ruleId} 回復為程式內建預設內容（保留目前的{(current.Enabled ? "啟用" : "停用")}狀態）",
            targetKind: "rule",
            targetId: ruleId,
            detail: new { Differences = Diff(current, seedRule) });

        return GetRules().First(r => string.Equals(r.Id, ruleId, StringComparison.OrdinalIgnoreCase));
    }

    // ── 抑制設定 ─────────────────────────────────────────────────────────────
    // 回饋十三輪 F：抑制粒度從「主機×規則」擴為 Host／Group／Site 三種範圍（體檢批 3 #13）——
    // 2000 台環境下同一條規則在同類主機上逐台設定的維護成本會讓人乾脆停用整條規則，
    // 反而失去分類與知識庫。實際生效範圍判定在 SuppressionFilter（Core 層純函數）。

    public List<RuleSuppressionDto> GetSuppressions()
    {
        var platformByRuleId = LoadContent().Rules
            .ToDictionary(r => r.Id, r => r.Platform, StringComparer.OrdinalIgnoreCase);
        var groupNames = LoadGroupNames();

        return _suppressions.LoadAll()
            .Select(s => ToSuppressionDto(s, platformByRuleId.GetValueOrDefault(s.RuleId, "windows"), groupNames))
            .ToList();
    }

    /// <summary>
    /// Group／Site 抑制的送出前影響面預覽（回饋十四輪 C1）：一鍵讓一條規則在大量主機上噤聲，
    /// 畫面上原本沒有任何規模提示——送出前先算出「會影響幾台主機、過去這條規則在這些主機上
    /// 命中過幾次」，讓維護者在確認前就看得到規模。Host 範圍本來就只影響單台主機，不需要
    /// 這道關卡（呼叫端不該送 Host，這裡直接拒絕以免誤用）。
    ///
    /// M 值走 <c>lf_top_issues</c>（<see cref="IIssueAggregateQuery"/>）而非
    /// <see cref="IRiskyEventStore"/>：前者的次數是精準加總（不受風險 log 暫存的每簽章
    /// 50／每主機日 500 筆上限與保留期限制），後者才是原始 log 佐證的來源。
    /// Windows 規則靠 SourcePattern＋EventIds 精準對應 <see cref="KnownIssueCatalog.FindRule"/>
    /// 同一套比對邏輯；Linux 規則的比對鍵（EventKey）沒有隨紀錄存進 lf_top_issues，
    /// 只能退而以 ProgramPattern 對 Source 做子字串比對，涵蓋面因此略寬於這條規則實際命中的
    /// 次數（同一 program 底下如果還有其他規則，會被一併算進來）——<see cref="SuppressionPreviewDto.ApproximateForLinux"/>
    /// 讓前端誠實標註這個數字是「同來源程式合計」而非精準值。
    /// </summary>
    public SuppressionPreviewDto PreviewSuppression(string ruleId, string scope, long? hostGroupId)
    {
        if (!SuppressionScopes.IsValid(scope))
            throw DomainException.Validation($"不合法的抑制範圍「{scope}」。");
        if (scope == SuppressionScopes.Host)
            throw DomainException.Validation("Host 範圍只影響單台主機，不需要影響面預覽。");

        var content = LoadContent();
        var rule = content.Rules.FirstOrDefault(r => string.Equals(r.Id, ruleId, StringComparison.OrdinalIgnoreCase))
                   ?? throw DomainException.NotFound("找不到這條規則。");

        List<WebHost> targetHosts;
        if (scope == SuppressionScopes.Group)
        {
            if (!hostGroupId.HasValue)
                throw DomainException.Validation("請選擇要預覽的主機群組。");
            if (_hostGroups.Get(hostGroupId.Value) == null)
                throw DomainException.NotFound("找不到這個主機群組。");

            targetHosts = _hosts.GetAll()
                .Where(h => h.Active && h.MergedInto == null && h.GroupIds.Contains(hostGroupId.Value))
                .ToList();
        }
        else // Site：全站存活主機
        {
            targetHosts = _hosts.GetAll().Where(h => h.Active && h.MergedInto == null).ToList();
        }

        var hostIds = targetHosts.Select(h => h.HostId).ToList();
        var isLinux = string.Equals(rule.Platform, "linux", StringComparison.OrdinalIgnoreCase);
        var isPrtg = string.Equals(rule.Platform, "prtg", StringComparison.OrdinalIgnoreCase);
        var windowFrom = DateTime.Today.AddDays(-SuppressionPreviewWindowDays);
        long hitCount;

        if (isPrtg)
        {
            // PRTG 規則沒有 SourcePattern／ProgramPattern，改依 EventKey 的 prtg:{代碼}: 前綴計數
            // （每筆 finding 一列 lf_top_issues，Count 恆為 1，筆數即命中數）；主機篩選在 SQL 端做。
            // 靜音不排除：抑制影響面預覽要估的是規則實際會吃掉多少命中，與讀取側的靜音無關
            hitCount = _issueAggregateQuery.AggregatePrtgRuleHits(IssueExclusion.None, windowFrom, DateTime.Today, hostIds)
                .Where(h => string.Equals(h.RuleCode, rule.PrtgRuleCode, StringComparison.OrdinalIgnoreCase))
                .Sum(h => (long)h.HitCount);
        }
        else if (isLinux)
        {
            // 靜音不排除：抑制影響面預覽要估的是規則實際會吃掉多少命中，與讀取側的靜音無關
            hitCount = _issueAggregateQuery.Aggregate(IssueExclusion.None, windowFrom, DateTime.Today, hostIds)
                .Where(a => KnownIssueCatalog.RuleMayHit(rule, a.Source, a.EventId))
                .Sum(a => a.TotalCount);
        }
        else
        {
            // 靜音不排除：抑制影響面預覽要估的是規則實際會吃掉多少命中，與讀取側的靜音無關
            hitCount = _issueAggregateQuery.Aggregate(IssueExclusion.None, windowFrom, DateTime.Today, hostIds)
                .Where(a => KnownIssueCatalog.RuleMayHit(rule, a.Source, a.EventId))
                .Sum(a => a.TotalCount);
        }

        return new SuppressionPreviewDto
        {
            AffectedHostCount = hostIds.Count,
            RecentHitCount = hitCount,
            WindowDays = SuppressionPreviewWindowDays,
            ApproximateForLinux = isLinux,
            ApproximateForPrtg = isPrtg
        };
    }

    /// <summary>
    /// 規則試算（F19-2）：把草稿規則套在近 <see cref="TrialWindowDays"/> 天既有的問題子列上，回「命中主機日」與
    /// 「會被派工的（主機, 問題）」現在→試算的對照。不寫入任何資料（連稽核都不寫——它不是修改）。
    /// 規則判定重用正式分析的同一段：規則比對 <see cref="KnownIssueCatalog.FindRule(IReadOnlyList{KnownIssueRule}, string, int)"/>、
    /// 次數門檻與嚴重度 <see cref="KnownIssueCatalog.OutcomeFor"/>，派工嚴重度關卡用系統設定的未處理嚴重度集合
    /// （<see cref="SystemSettings.ParseUnhandledSeverities"/>，與 <c>DispatchContext</c> 同一份）。
    /// </summary>
    public RuleTrialDto TrialRule(SaveRuleRequest request)
    {
        request.Id = request.Id?.Trim() ?? string.Empty;
        var content = LoadContent();
        var existing = content.Rules.FirstOrDefault(r => string.Equals(r.Id, request.Id, StringComparison.OrdinalIgnoreCase));
        var draft = BuildRule(request, existing);

        var result = new RuleTrialDto { WindowDays = TrialWindowDays, IsNewRule = existing == null };
        var isPrtg = string.Equals(draft.Platform, "prtg", StringComparison.OrdinalIgnoreCase)
                     || (existing != null && string.Equals(existing.Platform, "prtg", StringComparison.OrdinalIgnoreCase));
        if (isPrtg)
        {
            result.Supported = false;
            result.UnsupportedReason = "PRTG 規則的門檻是分鐘或往返次數，不是問題子列的發生次數，無法用既有資料試算。";
            return result;
        }

        // 現行規則表與「換上草稿」的規則表：新規則接在最後（與儲存同一個位置），既有規則原位替換——先後順序決定誰先命中
        var before = content.Rules.ToList();
        var after = existing == null
            ? before.Append(draft).ToList()
            : before.Select(r => ReferenceEquals(r, existing) ? draft : r).ToList();
        var isLinux = string.Equals(draft.Platform, "linux", StringComparison.OrdinalIgnoreCase);

        var today = _clock.LocalToday();
        var to = today;
        var from = today.AddDays(-(TrialWindowDays - 1));
        List<long> hostIds = _visibility != null
            ? _visibility.GetVisibleHostIds().ToList()
            : _hosts.GetAll().Where(h => h.Active && h.MergedInto == null).Select(h => h.HostId).ToList();
        // 可見主機是空集合：沒有任何母體可算，回「無法試算」並寫明原因，不回一排 0 → 0 讓人以為規則沒有影響
        if (hostIds.Count == 0)
        {
            result.Supported = false;
            result.UnsupportedReason = "目前帳號沒有可見主機，無法試算。";
            return result;
        }

        // 候選問題：先以聚合層看得到的（來源, 事件 ID）縮小到「現行或草稿可能命中」的少數幾種，再只讀這幾種的子列
        var candidates = _issueAggregateQuery.Aggregate(IssueExclusion.None, from, to, hostIds)
            .Where(a => KnownIssueCatalog.RuleMayHit(existing ?? draft, a.Source, a.EventId) || KnownIssueCatalog.RuleMayHit(draft, a.Source, a.EventId))
            .Select(a => (a.Source, a.EventId))
            .Distinct()
            .ToList();
        var rows = candidates.Count == 0
            ? new List<RuleTrialRow>()
            : _issueAggregateQuery.RuleTrialRows(IssueExclusion.None, candidates, from, to, hostIds);

        var dispatchable = (_systemSettings?.Get() ?? new SystemSettings()).ParseUnhandledSeverities();

        var b = TrialTally(rows, before, existing, isLinux, dispatchable);
        var a2 = TrialTally(rows, after, draft, isLinux, dispatchable);
        result.HitHostDaysBefore = b.HitHostDays;
        result.HitHostDaysAfter = a2.HitHostDays;
        result.ElevatedHostDaysBefore = b.ElevatedHostDays;
        result.ElevatedHostDaysAfter = a2.ElevatedHostDays;
        result.DispatchPairsBefore = b.DispatchPairs;
        result.DispatchPairsAfter = a2.DispatchPairs;

        // 比現行更寬：看不到的是「低於舊門檻／舊嚴重度而沒被記錄」的事件，真實數字只會更多
        result.IsLowerBound = existing == null
            || draft.CountThreshold < existing.CountThreshold
            || (draft.Enabled && !existing.Enabled)
            || draft.Severity > existing.Severity
            || (draft.ElevatesDayRisk && !existing.ElevatesDayRisk)
            || a2.MatchedRows > b.MatchedRows;
        result.MessageConditionNotRecomputed = isLinux && existing != null
            && (!draft.MessagePatterns.SequenceEqual(existing.MessagePatterns)
                || !string.Equals(draft.ProgramPattern, existing.ProgramPattern, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(draft.EventNamePattern, existing.EventNamePattern, StringComparison.OrdinalIgnoreCase));
        return result;
    }

    private readonly record struct TrialCounts(int HitHostDays, int ElevatedHostDays, int DispatchPairs, int MatchedRows);

    /// <summary>以指定規則表把子列逐列判定：比對（Windows 走正式的 FindRule，Linux 認子列記下的命中規則 Id）、門檻與嚴重度（OutcomeFor）、派工嚴重度關卡</summary>
    private static TrialCounts TrialTally(
        IReadOnlyList<RuleTrialRow> rows, IReadOnlyList<KnownIssueRule> rules, KnownIssueRule? rule, bool isLinux,
        IReadOnlySet<IssueSeverity> dispatchable)
    {
        if (rule == null) return new TrialCounts(0, 0, 0, 0);
        var hitDays = new HashSet<(long, DateTime)>();
        var elevatedDays = new HashSet<(long, DateTime)>();
        var pairs = new HashSet<(long, string, int, string)>();
        var matched = 0;
        foreach (var row in rows)
        {
            var hits = isLinux
                ? rule.Enabled && string.Equals(row.EventKey, rule.Id, StringComparison.OrdinalIgnoreCase)
                : KnownIssueCatalog.FindRule(rules, row.Source, row.EventId) is { } found
                  && string.Equals(found.Id, rule.Id, StringComparison.OrdinalIgnoreCase);
            if (!hits) continue;
            matched++;
            var outcome = KnownIssueCatalog.OutcomeFor(rule, row.Count);
            if (outcome.ThresholdMet) hitDays.Add((row.HostId, row.Date));
            if (outcome.ElevatesDayRisk) elevatedDays.Add((row.HostId, row.Date));
            if (dispatchable.Contains(outcome.Severity)) pairs.Add((row.HostId, row.Source.ToUpperInvariant(), row.EventId, row.EventKey));
        }
        return new TrialCounts(hitDays.Count, elevatedDays.Count, pairs.Count, matched);
    }

    /// <summary>既有進入點（POST /api/rules/{ruleId}/suppressions）：RuleId 來自路由，內部委派到
    /// 統一的 <see cref="AddSuppression(AddSuppressionRequest)"/>（回饋十五輪 A-6），行為與改版前逐位相同。</summary>
    public void AddSuppression(string ruleId, AddSuppressionRequest request)
    {
        request.TargetType = SuppressionTargetTypes.Rule;
        request.RuleId = ruleId;
        AddSuppression(request);
    }

    /// <summary>
    /// 統一的抑制建立入口（回饋十五輪 A-6）：四型（Rule／Signature／Correlation／Volume，見
    /// <see cref="SuppressionTargetTypes"/>）共用同一套 Scope 處理與到期語意，差別只在
    /// 「比對什麼」與各自的必填驗證——Rule 沿用既有規則存在檢查；Signature／Correlation 需要
    /// 呼叫端帶入人話標籤（伺服器端沒有現成的簽章/模式→人話對照表，前端當下手上有問題描述文字）；
    /// Volume 的標籤固定二選一，留空由伺服器補上。
    /// </summary>
    public void AddSuppression(AddSuppressionRequest request)
    {
        // 天數範圍與問題靜音一致：0 或負數會建出立即過期的抑制（稽核卻寫「N 天後到期」），過大的值讓 AddDays 擲例外變 500
        if (request.Days is { } days && (days < 1 || days > IssueOwnerAdminService.MaxMuteDays))
            throw DomainException.Validation($"抑制天數須介於 1～{IssueOwnerAdminService.MaxMuteDays} 天，或留空表示永久。");
        if (!SuppressionTargetTypes.IsValid(request.TargetType))
            throw DomainException.Validation($"不合法的抑制目標型別「{request.TargetType}」。");
        if (string.IsNullOrWhiteSpace(request.Reason))
            throw DomainException.Validation("請說明抑制原因——沒有原因的抑制日後沒人知道能不能解除。");
        if (!SuppressionScopes.IsValid(request.Scope))
            throw DomainException.Validation($"不合法的抑制範圍「{request.Scope}」。");

        // 新三型（Signature／Correlation／Volume）目前一律限 Host 範圍（回饋十六輪批次C-1）：
        // 只有 Rule 型有 PreviewSuppression 的影響面預覽——Group/Site 範圍讓維護者在送出前
        // 看得到「會影響幾台主機、過去命中幾次」。新三型完全沒有這道護欄，UI 三個入口
        // （詳情頁的簽章／關聯抑制）本來就硬編 Scope=Host，這裡把同樣的限制下沉到服務層，
        // 堵住繞過 UI 直接呼叫 API 建 Group/Site 抑制的路徑——那等於無預覽地讓一類訊號
        // 在大量主機上噤聲（回饋十六輪體檢發現5，例如 Site 範圍的 Volume 抑制＝全站關掉
        // 「整體錯誤量突增」，而那正是未命中規則事件爆量時的最後一道網）。未來若要開放
        // 大範圍，須先把 PreviewSuppression 泛型化支援新三型。
        if (request.TargetType != SuppressionTargetTypes.Rule && request.Scope != SuppressionScopes.Host)
            throw DomainException.Validation("簽章／關聯／總量抑制目前僅支援單台主機範圍。");

        var ruleId = "";
        string? signatureKey = null;
        string? correlationPatternId = null;
        string? volumeKind = null;
        string? targetLabel = null;
        string? platform = null;

        switch (request.TargetType)
        {
            case SuppressionTargetTypes.Rule:
                if (string.IsNullOrWhiteSpace(request.RuleId))
                    throw DomainException.Validation("請指定要抑制的規則。");
                var content = LoadContent();
                var rule = content.Rules.FirstOrDefault(r => string.Equals(r.Id, request.RuleId, StringComparison.OrdinalIgnoreCase))
                           ?? throw DomainException.NotFound("找不到這條規則。");
                ruleId = request.RuleId.Trim();
                platform = rule.Platform;
                break;

            case SuppressionTargetTypes.Signature:
                if (string.IsNullOrWhiteSpace(request.SignatureKey))
                    throw DomainException.Validation("缺少要抑制的問題簽章。");
                if (string.IsNullOrWhiteSpace(request.TargetLabel))
                    throw DomainException.Validation("缺少抑制目標的顯示名稱。");
                signatureKey = request.SignatureKey.Trim();
                targetLabel = request.TargetLabel.Trim();
                platform = string.IsNullOrWhiteSpace(request.Platform) ? WebHost.OsWindows : request.Platform;
                break;

            case SuppressionTargetTypes.Correlation:
                if (string.IsNullOrWhiteSpace(request.CorrelationPatternId) || !CorrelationPatternIds.IsValid(request.CorrelationPatternId))
                    throw DomainException.Validation("不合法的關聯模式。");
                if (string.IsNullOrWhiteSpace(request.TargetLabel))
                    throw DomainException.Validation("缺少抑制目標的顯示名稱。");
                correlationPatternId = request.CorrelationPatternId;
                targetLabel = request.TargetLabel.Trim();
                // Linux 模式 Id 統一 "linux-" 前綴（見 CorrelationPatternIds），其餘皆 Windows——
                // 平台只影響清單頁篩選，比對本身不看這個欄位
                platform = correlationPatternId.StartsWith("linux-", StringComparison.OrdinalIgnoreCase)
                    ? WebHost.OsLinux : WebHost.OsWindows;
                break;

            default: // Volume
                if (string.IsNullOrWhiteSpace(request.VolumeKind) || !VolumeKinds.IsValid(request.VolumeKind))
                    throw DomainException.Validation("不合法的總量類別。");
                volumeKind = request.VolumeKind;
                targetLabel = string.IsNullOrWhiteSpace(request.TargetLabel)
                    ? (request.VolumeKind == VolumeKinds.Audit ? "安全稽核事件量突增" : "整體錯誤量突增")
                    : request.TargetLabel.Trim();
                break;
        }

        var host = "";
        long? hostGroupId = null;
        string scopeText;

        switch (request.Scope)
        {
            case SuppressionScopes.Host:
                if (string.IsNullOrWhiteSpace(request.Host))
                    throw DomainException.Validation("請選擇要抑制的主機。");
                host = request.Host.Trim();
                scopeText = $"主機 {host}";
                break;

            case SuppressionScopes.Group:
                if (!request.HostGroupId.HasValue)
                    throw DomainException.Validation("請選擇要抑制的主機群組。");
                var group = _hostGroups.Get(request.HostGroupId.Value)
                            ?? throw DomainException.NotFound("找不到這個主機群組。");
                hostGroupId = group.GroupId;
                scopeText = $"主機群組「{group.GroupName}」";
                break;

            default: // Site：不需要額外目標，全站只可能有一筆
                scopeText = "全站";
                break;
        }

        // (TargetType, 目標欄位, Scope, 範圍目標) 是天然的複合鍵，同一組覆寫而不是累積多筆——
        // Site 範圍沒有「目標」可比對，同目標同 Scope=Site 已經是唯一鍵。
        // 比對舊筆與寫入在同一個臨界區內：分兩步會讓別人剛建立或剛解除的那一筆被整份蓋回去。
        var now = _clock.LocalNow();
        var previous = _suppressions.Update(all =>
        {
            var sameKey = all.Where(s =>
                s.TargetType == request.TargetType &&
                TargetMatches(s, request.TargetType, ruleId, signatureKey, correlationPatternId, volumeKind) &&
                string.Equals(s.Scope, request.Scope, StringComparison.OrdinalIgnoreCase) &&
                (request.Scope switch
                {
                    SuppressionScopes.Host => string.Equals(s.Host, host, StringComparison.OrdinalIgnoreCase),
                    SuppressionScopes.Group => s.HostGroupId == hostGroupId,
                    _ => true
                })).ToList();

            // 已到期的舊筆直接換掉；未到期的要帶對它的建立時間才取代
            var active = sameKey.FirstOrDefault(s => !s.IsExpiredAt(now));
            if (active != null && active.CreatedAt != request.ReplacesCreatedAt)
                throw DomainException.Conflict($"這個範圍已經有一筆抑制：{SuppressionSummary(active)}。");

            all.RemoveAll(sameKey.Contains);
            all.Add(new RuleSuppression
            {
                TargetType = request.TargetType,
                RuleId = ruleId,
                SignatureKey = signatureKey,
                CorrelationPatternId = correlationPatternId,
                VolumeKind = volumeKind,
                TargetLabel = targetLabel,
                Platform = platform,
                Scope = request.Scope,
                Host = host,
                HostGroupId = hostGroupId,
                Reason = request.Reason.Trim(),
                SuppressedBy = _currentUser.Account,
                CreatedAt = now,
                ExpiresAt = request.Days.HasValue ? now.Date.AddDays(request.Days.Value) : null
            });
            return active ?? sameKey.FirstOrDefault();
        });
        var replaced = previous != null && !previous.IsExpiredAt(now);

        var targetDescription = request.TargetType switch
        {
            SuppressionTargetTypes.Rule => $"規則 {ruleId}",
            SuppressionTargetTypes.Signature => $"問題簽章「{targetLabel}」",
            SuppressionTargetTypes.Correlation => $"關聯模式「{targetLabel}」",
            _ => $"總量告警「{targetLabel}」"
        };
        _audit.Record(
            action: AuditActions.SuppressAdd,
            summary: $"{(replaced ? "取代" : "")}抑制{targetDescription}於{scopeText}的告警" +
                     (request.Days.HasValue ? $"（{request.Days} 天後到期）" : "（永久，直到手動解除）") +
                     $"：{request.Reason}。抑制只關掉通知與風險升級，事件仍照常聚合與紀錄",
            targetKind: request.TargetType.ToLowerInvariant(),
            targetId: ruleId.Length > 0 ? ruleId : (signatureKey ?? correlationPatternId ?? volumeKind ?? ""),
            detail: new
            {
                request.TargetType, ruleId, signatureKey, correlationPatternId, volumeKind, request.Scope, host, hostGroupId, request.Reason, request.Days,
                Previous = previous == null ? null : new
                {
                    previous.Reason,
                    LastValidDay = previous.LastValidDay()?.ToString("yyyy-MM-dd"),
                    previous.SuppressedBy
                }
            });
    }

    /// <summary>既有進入點（DELETE /api/rules/{ruleId}/suppressions）：內部委派到統一的
    /// <see cref="RemoveSuppression(string,string?,string?,string?,string?,string,string?,long?)"/>，
    /// 行為與改版前逐位相同。</summary>
    public void RemoveSuppression(string ruleId, string scope, string? host, long? hostGroupId) =>
        RemoveSuppression(SuppressionTargetTypes.Rule, ruleId, null, null, null, scope, host, hostGroupId);

    /// <summary>統一的抑制解除入口（回饋十五輪 A-6）：四型共用，目標欄位依 targetType 只認對應的一個。</summary>
    public void RemoveSuppression(string targetType, string? ruleId, string? signatureKey,
        string? correlationPatternId, string? volumeKind, string scope, string? host, long? hostGroupId)
    {
        if (!SuppressionTargetTypes.IsValid(targetType))
            throw DomainException.Validation($"不合法的抑制目標型別「{targetType}」。");
        if (!SuppressionScopes.IsValid(scope))
            throw DomainException.Validation($"不合法的抑制範圍「{scope}」。");

        _suppressions.Update(all =>
        {
            var removed = all.RemoveAll(s =>
                s.TargetType == targetType &&
                TargetMatches(s, targetType, ruleId ?? "", signatureKey, correlationPatternId, volumeKind) &&
                string.Equals(s.Scope, scope, StringComparison.OrdinalIgnoreCase) &&
                (scope switch
                {
                    SuppressionScopes.Host => string.Equals(s.Host, host, StringComparison.OrdinalIgnoreCase),
                    SuppressionScopes.Group => s.HostGroupId == hostGroupId,
                    _ => true
                }));

            if (removed == 0) throw DomainException.NotFound("找不到這筆抑制設定。");
            return removed;
        });

        var scopeText = scope switch
        {
            SuppressionScopes.Host => $"主機 {host}",
            SuppressionScopes.Group => $"主機群組（Id={hostGroupId}）",
            _ => "全站"
        };
        var targetDescription = targetType switch
        {
            SuppressionTargetTypes.Rule => $"規則 {ruleId}",
            SuppressionTargetTypes.Signature => "問題簽章",
            SuppressionTargetTypes.Correlation => "關聯模式",
            _ => "總量告警"
        };
        _audit.Record(
            action: AuditActions.SuppressRemove,
            summary: $"解除{targetDescription}於{scopeText}的抑制，恢復告警",
            targetKind: targetType.ToLowerInvariant(),
            targetId: ruleId ?? signatureKey ?? correlationPatternId ?? volumeKind ?? "");
    }

    /// <summary>抑制項目的目標欄位是否對得上——四型各自比對不同欄位，Add 的 upsert 去重與
    /// Remove 的定位共用同一套判斷，避免兩處各寫一份日後漂移。</summary>
    private static bool TargetMatches(RuleSuppression s, string targetType, string ruleId,
        string? signatureKey, string? correlationPatternId, string? volumeKind) => targetType switch
    {
        SuppressionTargetTypes.Rule => string.Equals(s.RuleId, ruleId, StringComparison.OrdinalIgnoreCase),
        SuppressionTargetTypes.Signature => string.Equals(s.SignatureKey, signatureKey, StringComparison.OrdinalIgnoreCase),
        SuppressionTargetTypes.Correlation => string.Equals(s.CorrelationPatternId, correlationPatternId, StringComparison.OrdinalIgnoreCase),
        _ => string.Equals(s.VolumeKind, volumeKind, StringComparison.OrdinalIgnoreCase)
    };

    /// <summary>一筆抑制給人看的說明句（<see cref="RuleSuppressionDto.Summary"/>）。</summary>
    private static string SuppressionSummary(RuleSuppression s) =>
        s.Reason + "，" +
        (s.LastValidDay() is { } day ? $"有效到 {day:yyyy-MM-dd}" : "沒有到期日") +
        (s.SuppressedBy.Length > 0 ? $"（{s.SuppressedBy} 建立）" : "");

    /// <summary>範圍寬度排序權重（回饋十五輪 R3）：數字越小越寬——Site 影響全站、Group 影響一批
    /// 主機、Host 只影響單台。規則列的抑制徽章代表筆用這個排序挑「最該讓人注意」的那一筆。</summary>
    private static int ScopeWidthRank(string scope) => scope switch
    {
        SuppressionScopes.Site => 0,
        SuppressionScopes.Group => 1,
        _ => 2 // Host
    };

    // ── 內部 ─────────────────────────────────────────────────────────────────

    private RuleFileContent LoadContent()
    {
        var outcome = _rules.Load();
        if (!outcome.Success || outcome.Content == null)
            throw new InvalidOperationException($"規則庫載入失敗：{outcome.Error}");

        return outcome.Content;
    }

    private (KnownIssueRule Current, KnownIssueRule Seed) LoadForRestore(string ruleId)
    {
        var content = LoadContent();
        var current = content.Rules.FirstOrDefault(r => string.Equals(r.Id, ruleId, StringComparison.OrdinalIgnoreCase))
                      ?? throw DomainException.NotFound("找不到這條規則。");

        if (!string.Equals(current.Origin, "builtin", StringComparison.OrdinalIgnoreCase))
            throw DomainException.Validation("自訂規則沒有原廠預設可回復。");

        var snapshot = _seeds.Get(ruleId)
                       ?? throw DomainException.NotFound(
                           "找不到這條規則的內建版本。重新啟動站台後會自動補上，之後再試一次。");

        var seedRule = RuleSeedStore.Deserialize(snapshot)
                       ?? throw DomainException.Conflict("原廠備份內容損毀，無法回復。");

        return (current, seedRule);
    }

    private KnownIssueRule BuildRule(SaveRuleRequest request, KnownIssueRule? existing)
    {
        if (!InputParsing.TryParseDefinedEnum<IssueCategory>(request.Category, out var category))
            throw DomainException.Validation($"未知的類別「{request.Category}」。");

        if (!InputParsing.TryParseDefinedEnum<IssueSeverity>(request.Severity, out var severity))
            throw DomainException.Validation($"未知的嚴重度「{request.Severity}」。");

        // Platform 一經建立不可變更（哪個分頁新增就是哪個平台）：既有規則沿用原值，
        // 新規則採前端所在分頁送來的值，二者都不看使用者能否事後改動。
        var platform = existing?.Platform ?? (request.Platform switch
        {
            "linux" => "linux",
            "prtg" => "prtg",
            null or "" or "windows" => "windows",
            // 白名單外的值不靜默改成 windows：那會讓 RuleValidator 永遠看不到壞值
            _ => throw DomainException.Validation($"不支援的規則平台「{request.Platform}」，只能是 windows、linux 或 prtg。")
        });

        return new KnownIssueRule
        {
            Id = request.Id.Trim(),
            // Origin 一經建立不可變更：它決定了這條規則會不會被內建規則升級覆寫
            Origin = existing?.Origin ?? "custom",
            Enabled = request.Enabled,
            Scope = existing?.Scope ?? "all",
            Platform = platform,
            MatchAllEventIds = platform == "windows" && request.MatchAllEventIds,
            MatchFilter = existing?.MatchFilter,
            SourcePattern = platform == "windows" ? request.SourcePattern.Trim() : string.Empty,
            EventIds = platform == "windows" && !request.MatchAllEventIds
                ? request.EventIds.Distinct().ToArray() : Array.Empty<int>(),
            ProgramPattern = platform == "linux" ? request.ProgramPattern.Trim() : string.Empty,
            EventNamePattern = platform == "linux" ? request.EventNamePattern.Trim() : string.Empty,
            MessagePatterns = platform == "linux"
                ? request.MessagePatterns.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).ToArray()
                : Array.Empty<string>(),
            PrtgRuleCode = platform == "prtg" ? request.PrtgRuleCode?.Trim() : null,
            PrtgThreshold = platform == "prtg" ? request.PrtgThreshold : 0,
            PrtgDiskTrendThresholds = platform == "prtg" ? request.PrtgDiskTrendThresholds : null,
            PrtgTrendThresholds = platform == "prtg" ? request.PrtgTrendThresholds : null,
            // 去空白後空字串視為不限分類（null）；合法值由 RuleValidator 以 PrtgSensorCategories.IsValid 把關
            PrtgSensorCategory = platform == "prtg" && !string.IsNullOrWhiteSpace(request.PrtgSensorCategory)
                ? request.PrtgSensorCategory.Trim().ToLowerInvariant() : null,
            Category = category,
            Severity = severity,
            ElevatesDayRisk = request.ElevatesDayRisk,
            Description = request.Description.Trim(),
            CountThreshold = request.CountThreshold,
            PlainExplanation = request.PlainExplanation.Trim(),
            Impact = request.Impact.Trim(),
            LikelyCauses = request.LikelyCauses.Where(c => !string.IsNullOrWhiteSpace(c)).ToArray(),
            NextSteps = request.NextSteps.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray(),
            ModifiedBy = _currentUser.UserId > 0 ? _currentUser.UserId : null,
            ModifiedAt = DateTime.Now
        };
    }

    private KnownIssueRule CloneWith(
        KnownIssueRule source, bool? enabled = null, bool stampModified = false, bool clearModified = false)
    {
        return new KnownIssueRule
        {
            Id = source.Id,
            Origin = source.Origin,
            Enabled = enabled ?? source.Enabled,
            Scope = source.Scope,
            Platform = source.Platform,
            MatchAllEventIds = source.MatchAllEventIds,
            MatchFilter = source.MatchFilter,
            SourcePattern = source.SourcePattern,
            EventIds = source.EventIds,
            ProgramPattern = source.ProgramPattern,
            EventNamePattern = source.EventNamePattern,
            MessagePatterns = source.MessagePatterns,
            PrtgRuleCode = source.PrtgRuleCode,
            PrtgThreshold = source.PrtgThreshold,
            PrtgDiskTrendThresholds = source.PrtgDiskTrendThresholds,
            PrtgTrendThresholds = source.PrtgTrendThresholds,
            PrtgSensorCategory = source.PrtgSensorCategory,
            Category = source.Category,
            Severity = source.Severity,
            ElevatesDayRisk = source.ElevatesDayRisk,
            Description = source.Description,
            CountThreshold = source.CountThreshold,
            PlainExplanation = source.PlainExplanation,
            Impact = source.Impact,
            LikelyCauses = source.LikelyCauses,
            NextSteps = source.NextSteps,
            ModifiedBy = clearModified ? null : (stampModified ? _currentUser.UserId : source.ModifiedBy),
            ModifiedAt = clearModified ? null : (stampModified ? DateTime.Now : source.ModifiedAt)
        };
    }

    private static List<RuleFieldDiffDto> Diff(KnownIssueRule current, KnownIssueRule seed)
    {
        var diffs = new List<RuleFieldDiffDto>();

        void Compare(string field, string currentValue, string seedValue)
        {
            if (currentValue != seedValue)
                diffs.Add(new RuleFieldDiffDto { Field = field, Current = currentValue, Seed = seedValue });
        }

        Compare("來源比對", current.SourcePattern, seed.SourcePattern);
        Compare("Event ID", string.Join(", ", current.EventIds), string.Join(", ", seed.EventIds));
        Compare("Program 比對", current.ProgramPattern, seed.ProgramPattern);
        Compare("事件名比對", current.EventNamePattern, seed.EventNamePattern);
        Compare("訊息子字串", string.Join(" / ", current.MessagePatterns), string.Join(" / ", seed.MessagePatterns));
        Compare("PRTG 規則代碼", current.PrtgRuleCode ?? "", seed.PrtgRuleCode ?? "");
        Compare("PRTG 門檻", current.PrtgThreshold.ToString(), seed.PrtgThreshold.ToString());
        Compare("PRTG 磁碟趨勢門檻", current.PrtgDiskTrendThresholds?.ToString() ?? "", seed.PrtgDiskTrendThresholds?.ToString() ?? "");
        Compare("PRTG 趨勢門檻", current.PrtgTrendThresholds?.ToString() ?? "", seed.PrtgTrendThresholds?.ToString() ?? "");
        Compare("PRTG 適用分類", current.PrtgSensorCategory ?? "", seed.PrtgSensorCategory ?? "");
        Compare("類別", current.Category.ToString(), seed.Category.ToString());
        Compare("嚴重度", current.Severity.ToString(), seed.Severity.ToString());
        Compare("命中即列為高風險日", current.ElevatesDayRisk.ToString(), seed.ElevatesDayRisk.ToString());
        Compare("說明", current.Description, seed.Description);
        Compare("次數門檻", current.CountThreshold.ToString(), seed.CountThreshold.ToString());
        Compare("白話說明", current.PlainExplanation, seed.PlainExplanation);
        Compare("影響", current.Impact, seed.Impact);
        Compare("常見原因", string.Join(" / ", current.LikelyCauses), string.Join(" / ", seed.LikelyCauses));
        Compare("處置步驟", string.Join(" / ", current.NextSteps), string.Join(" / ", seed.NextSteps));

        return diffs;
    }

    private RuleDto ToDto(
        KnownIssueRule rule,
        IReadOnlyDictionary<string, RuleSeedSnapshot> seeds,
        List<RuleSuppression> suppressions,
        int currentSeedVersion,
        IReadOnlyDictionary<long, string> groupNames,
        int matchOrder)
    {
        var isBuiltin = string.Equals(rule.Origin, "builtin", StringComparison.OrdinalIgnoreCase);
        seeds.TryGetValue(rule.Id, out var snapshot);

        // 規則清單頁沒有「檢視中的主機」脈絡，代表筆改採「最寬範圍優先」（回饋十五輪 R3）：
        // 同一規則若同時有 Host 級與 Site 級抑制，只顯示 Host 那筆會讓使用者誤以為只抑制了
        // 一台主機，實際上早就全站噤聲——顯示最寬範圍的那筆才不會說謊（同寬度取最早建立的）。
        // TargetType==Rule 是刻意明寫的（回饋十五輪 A）：非 Rule 目標的 RuleId 恆為空字串，
        // 與任何真實規則 Id 都不會相等，本來就不會誤配對——這裡明寫只是不依賴這個巧合。
        var matchingSuppressions = suppressions
            .Where(s => s.TargetType == SuppressionTargetTypes.Rule && string.Equals(s.RuleId, rule.Id, StringComparison.OrdinalIgnoreCase))
            .OrderBy(s => ScopeWidthRank(s.Scope))
            .ThenBy(s => s.CreatedAt)
            .ToList();
        var suppression = matchingSuppressions.FirstOrDefault();

        return new RuleDto
        {
            Id = rule.Id,
            Version = KnownIssueRuleVersion.Of(rule),
            Origin = rule.Origin,
            Enabled = rule.Enabled,
            Platform = rule.Platform,
            MatchOrder = matchOrder,
            SourcePattern = rule.SourcePattern,
            EventIds = rule.EventIds.ToList(),
            MatchAllEventIds = rule.MatchAllEventIds,
            ProgramPattern = rule.ProgramPattern,
            EventNamePattern = rule.EventNamePattern,
            MessagePatterns = rule.MessagePatterns.ToList(),
            PrtgRuleCode = rule.PrtgRuleCode,
            PrtgThreshold = rule.PrtgThreshold,
            PrtgDiskTrendThresholds = rule.PrtgDiskTrendThresholds,
            PrtgTrendThresholds = rule.PrtgTrendThresholds,
            PrtgSensorCategory = rule.PrtgSensorCategory,
            RetiredNote = PrtgRuleCatalog.IsRetired(rule.PrtgRuleCode) ? PrtgRuleCatalog.RetiredRuleNote : null,
            Category = rule.Category.ToString(),
            Severity = rule.Severity.ToString(),
            ElevatesDayRisk = rule.ElevatesDayRisk,
            Description = rule.Description,
            CountThreshold = rule.CountThreshold,
            PlainExplanation = rule.PlainExplanation,
            Impact = rule.Impact,
            LikelyCauses = rule.LikelyCauses.ToList(),
            NextSteps = rule.NextSteps.ToList(),
            IsModified = rule.ModifiedAt.HasValue,
            ModifiedByName = rule.ModifiedBy.HasValue ? _users.Get(rule.ModifiedBy.Value)?.DisplayName : null,
            ModifiedAt = rule.ModifiedAt,
            SeedHasNewerVersion = snapshot != null && snapshot.SeedVersion > currentSeedVersion,
            CanRestore = isBuiltin && snapshot != null,
            CanDelete = !isBuiltin,
            Suppression = suppression == null ? null : ToSuppressionDto(suppression, rule.Platform, groupNames),
            SuppressionCount = matchingSuppressions.Count,
            // 前 3 筆供徽章 tooltip 列出（回饋十五輪 R3）；其餘筆數畫面只顯示「見『告警抑制』分頁」
            SuppressionPreview = matchingSuppressions.Take(3).Select(s => ToSuppressionDto(s, rule.Platform, groupNames)).ToList()
        };
    }

    private RuleSuppressionDto ToSuppressionDto(
        RuleSuppression suppression, string fallbackRulePlatform, IReadOnlyDictionary<long, string> groupNames) => new()
    {
        RuleId = suppression.RuleId,
        TargetType = suppression.TargetType,
        SignatureKey = suppression.SignatureKey,
        CorrelationPatternId = suppression.CorrelationPatternId,
        VolumeKind = suppression.VolumeKind,
        TargetLabel = suppression.TargetLabel,
        Retired = suppression.TargetType == SuppressionTargetTypes.Correlation &&
            !CorrelationPatternIds.IsValid(suppression.CorrelationPatternId ?? string.Empty),
        Scope = suppression.Scope,
        Host = suppression.Host,
        HostGroupId = suppression.HostGroupId,
        HostGroupName = suppression.HostGroupId.HasValue
            ? groupNames.GetValueOrDefault(suppression.HostGroupId.Value, "（群組已刪除）")
            : null,
        Reason = suppression.Reason,
        ExpiresAt = suppression.ExpiresAt,
        LastValidDate = suppression.LastValidDay(),
        SuppressedBy = suppression.SuppressedBy,
        CreatedAt = suppression.CreatedAt,
        Summary = SuppressionSummary(suppression),
        IsExpired = suppression.IsExpiredAt(_clock.LocalNow()),
        // Rule 目標由呼叫端傳入規則反查到的平台；其餘三型的平台在建立時就記錄在 suppression 本身
        // （見 AddSuppression），這裡直接讀，不需要（也讀不到）規則表反查
        Platform = suppression.TargetType == SuppressionTargetTypes.Rule ? fallbackRulePlatform : suppression.Platform
    };
}
