using System.Text;
using LogForesight.Core.Analysis;
using LogForesight.Core.Models;
using LogForesight.Core.Service;
using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;
using Microsoft.AspNetCore.WebUtilities;

namespace LogForesight.Web.Services;

/// <summary>
/// 交辦單的備料：範圍是這張單。授權、成員可見範圍與數字全部沿用詳情頁的 <see cref="WorkOrderQueryService"/>，
/// 過去的結案說明沿用每日分析的 <see cref="RecordDetailQueryService.GetIssueHistory"/>。
/// 成員多時只帶幾台主機的細節，成員數與各狀態件數一律是整張單的完整數字。
/// </summary>
public sealed class WorkOrderAiBriefer : IAiQuestionBriefer
{
    /// <summary>一次帶幾台主機的細節（暫定）：預設取最嚴重的，使用者提到主機名時取提到的</summary>
    internal const int MaxHosts = 3;

    /// <summary>同一台主機最多帶幾個成員（新舊案件、不同感測器各是一個）；較新的優先</summary>
    private const int MaxMembersPerHost = 3;

    /// <summary>每個成員最多帶幾筆過去的處理紀錄；較新的優先</summary>
    private const int MaxPastPerMember = 5;

    /// <summary>單一說明欄位的字數上限：一則很長的說明不能把其他主機擠出提示</summary>
    private const int FieldMaxChars = 500;

    private const string TruncatedNote = "（資料過長，以上為節錄，已從尾端截斷）";

    private const string SystemPrompt =
        "你是維運分析助手，正在協助使用者處理一張交辦單（同一個問題、一批主機、一位處理人）。只能依據提供的資料回答；" +
        PromptDataFence.SystemNotice +
        "資料裡沒有的，直接說「這張單沒有這項資料」，不編造。" +
        "數字照抄資料裡寫的，不自行計算或推估；成員多時只提供其中幾台主機的細節，不要把這幾台說成全部。" +
        "你不能代替使用者回覆、結案或改派，也不要要求使用者呼叫 API 或改程式。" +
        PromptGuidelines.Narrative + AiPromptParts.PlainFormatRule;

    private readonly WorkOrderQueryService _orders;
    private readonly RecordDetailQueryService _records;
    private readonly IVisibilityService _visibility;

    public WorkOrderAiBriefer(WorkOrderQueryService orders, RecordDetailQueryService records, IVisibilityService visibility)
    {
        _orders = orders;
        _records = records;
        _visibility = visibility;
    }

    public string Mode => AiQuestionModes.Page;
    public string? Page => "work-order-detail";

    /// <summary>Query 為 <c>id=交辦單編號</c></summary>
    public Task<AiBrief> BriefAsync(AskAiRequest request, CancellationToken ct)
    {
        if (!QueryHelpers.ParseQuery(request.Query).TryGetValue("id", out var idText) || !long.TryParse(idText, out var id))
            throw DomainException.Validation("沒有指定要詢問哪一張交辦單。");

        var detail = _orders.Get(id);
        var (hosts, byName) = PickHosts(_orders.MemberHostNamesBySeverity(id), request.Messages);
        var items = hosts.Count == 0
            ? new List<WorkOrderMemberDto>()
            : _orders.Members(id, WorkOrderQueries.StatusAll, 1, WorkOrderQueries.MaxMemberPageSize, hosts).Items;
        var groups = hosts.Select(host =>
        {
            var members = items.Where(m => HostNameKey.Of(m.HostName) == HostNameKey.Of(host))
                .OrderBy(m => m.ClosedAt != null).ToList();
            return new HostMembers(host, members.Count > MaxMembersPerHost,
                members.Take(MaxMembersPerHost).Select(m => new MemberContext(m, PastOf(m))).ToList());
        }).ToList();

        return Task.FromResult(Compose(detail, groups, byName, request.Messages));
    }

    /// <summary>
    /// 要帶哪幾台：從最新一則使用者訊息往回找，第一則提到成員主機名的就用它提到的（追問「那台呢」時延續）；
    /// 都沒提到時取清單最前面的（最嚴重的）。<paramref name="hostNames"/> 已依檢視者的可見範圍過濾。
    /// </summary>
    internal static (List<string> Hosts, bool ByName) PickHosts(IReadOnlyList<string> hostNames, IReadOnlyList<ChatMessageDto> messages)
    {
        foreach (var message in messages.Where(m => m.Role == "user").Reverse())
        {
            var mentioned = hostNames
                .Select(host => (Host: host, At: MentionedAt(message.Content, host)))
                .Where(x => x.At >= 0)
                .OrderBy(x => x.At)
                .Select(x => x.Host)
                .Take(MaxHosts)
                .ToList();
            if (mentioned.Count > 0) return (mentioned, true);
        }
        return (hostNames.Take(MaxHosts).ToList(), false);
    }

    /// <summary>完整主機名優先；主機名帶網域時，只打短名也算提到</summary>
    private static int MentionedAt(string message, string host)
    {
        var at = ChatFocusResolver.IndexOfHostName(message, host);
        return at >= 0 ? at : ChatFocusResolver.IndexOfHostName(message, PrtgHostnameCandidates.ShortName(host));
    }

    /// <summary>
    /// 同一台主機、同一個問題過去的結案說明，新到舊。完整歷史只給看得到整台主機的人；只因交辦才看得到（或已看不到）
    /// 這台主機的人，只給交辦單頁本來就顯示的「上一件」——歷史查詢會多出其他日子與其他人的紀錄。
    /// </summary>
    private List<PastHandling> PastOf(WorkOrderMemberDto member)
    {
        if (member.HostId is long hostId && _visibility.GetVisibleHostIds().Contains(hostId))
        {
            try
            {
                var past = PastFrom(_records.GetIssueHistory(hostId, member.LastLinkedDate, member.IssueKey), member);
                if (past.Count > 0) return past;
            }
            catch (DomainException ex) when (ex.Code == ApiErrorCodes.NotFound)
            {
                // 那一天的分析紀錄已超過保留期：歷史查詢沒有依據的日子，退回頁面上的「上一件」
            }
        }

        return member.LastReply is { } last
            ? new List<PastHandling> { new(last.Date.ToString("yyyy-MM-dd"), HandlingTextHelpers.IssueStatusText(last.Status), null, last.Note) }
            : new List<PastHandling>();
    }

    private static List<PastHandling> PastFrom(IssueHistoryDto history, WorkOrderMemberDto member)
    {
        // 成員自己已結案時也在案件歷史裡，它不是「過去」的紀錄
        bool IsSelf(IssueHistoryCaseDto c) => member.ClosedAt != null && c.ClosedAt == member.ClosedAt.Value.ToString("yyyy-MM-dd")
            && c.FirstLinkedDate == member.FirstLinkedDate.ToString("yyyy-MM-dd") && c.Status == member.Status;

        // 取消的交辦也有結案日，但狀態不是結案類：那不是對問題的結論
        var cases = history.Cases.Where(c => IssueHandlingStatuses.IsClosed(c.Status) && !IsSelf(c))
            .Select(c => new PastHandling(c.ClosedAt ?? c.LastLinkedDate, c.StatusText, c.HandlerName, c.Note));
        // 案件同步出來的逐日標記與案件是同一份說明，只補人工逐日標記的
        var marks = history.Entries.Where(e => !e.FromCase && !string.IsNullOrWhiteSpace(e.Note))
            .Select(e => new PastHandling(e.Date, e.StatusText, e.ActorDisplayName ?? e.ActorAccount, e.Note));
        return cases.Concat(marks).OrderByDescending(p => p.Date, StringComparer.Ordinal).ToList();
    }

    /// <summary>資料都備齊後的純組裝；依據與提示裡的數字是同一份文字</summary>
    internal static AiBrief Compose(WorkOrderDetailDto detail, IReadOnlyList<HostMembers> hosts, bool byName,
        IReadOnlyList<ChatMessageDto> messages)
    {
        var basis = BuildBasis(detail, hosts);
        var facts = string.Concat(basis.Select(b => $"{b.Label}：{b.Value}\n"));
        var body = BuildBody(detail, hosts, byName);
        var tail = AiPromptParts.ConversationTail(messages);

        // 數字在截斷範圍之外：再長的說明也不能讓依據列出提示裡沒有的數字
        var budget = AiPromptParts.RemainingDataTokens(SystemPrompt, new PromptDataFence().Wrap(facts + TruncatedNote), tail);
        var kept = AiPromptParts.TruncateToBudget(body, budget);
        if (kept.Length < body.Length)
        {
            kept += "\n" + TruncatedNote;
            basis.Add(new AiBasisItemDto { Label = "資料範圍", Value = "資料過長，只帶入前段" });
        }

        return new AiBrief(SystemPrompt, new PromptDataFence().Wrap(facts + kept) + tail,
            text => new AiAnswerDto { Text = text, Basis = basis.ToList() }) { Label = "ask-work-order" };
    }

    /// <summary>交給 AI 的數字，全部直接取自詳情 DTO。「台」是不重複主機、「件」是成員，與單頭同一種口徑。</summary>
    private static List<AiBasisItemDto> BuildBasis(WorkOrderDetailDto detail, IReadOnlyList<HostMembers> hosts)
    {
        var basis = new List<AiBasisItemDto>();
        void Add(string label, string value) => basis.Add(new AiBasisItemDto { Label = label, Value = value });

        var c = detail.Counts;
        // 台數口徑與畫面一致（format.js 的 hostCountText）：累計台數或件數和進行中台數不同才補那一段
        var history = detail.TotalHosts == detail.ActiveHosts && c.Total == detail.ActiveHosts
            ? "" : $"；累計 {detail.TotalHosts} 台、{c.Total} 件";
        Add("成員", $"進行中 {detail.ActiveHosts} 台{history}");
        Add("各狀態件數", $"處理中 {c.InProgress}、觀察中 {c.Observing}、未處理 {c.Open}、" +
                      $"無法處理（上報管理者） {c.Escalated}、已結案 {c.Closed}");
        Add("逾期", $"{c.Overdue} 件");
        if (c.ActiveOnDisabledHosts > 0) Add("停用主機上未結案", $"{c.ActiveOnDisabledHosts} 件");
        if (detail.RecurrenceHosts > 0) Add("復發", $"{detail.RecurrenceHosts} 台");
        Add("帶給 AI 的主機", (hosts.Count == 0 ? "無" : string.Join("、", hosts.Select(h => h.HostName))) + $"（共 {detail.TotalHosts} 台）");
        return basis;
    }

    /// <summary>順序就是截斷時的保留順序：單頭與成員狀態 → 處置參考 → 過去的處理 → PRTG 佐證 → 訊息樣本</summary>
    private static string BuildBody(WorkOrderDetailDto detail, IReadOnlyList<HostMembers> hosts, bool byName)
    {
        var sb = new StringBuilder();
        void Line(string label, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) sb.AppendLine($"{label}：{Clip(value)}");
        }

        sb.AppendLine();
        sb.AppendLine($"【交辦單 #{detail.WorkOrderId}】{detail.IssueLabel}");
        if (detail.Severity != null) Line("嚴重度", AiPromptParts.SeverityText(detail.Severity) + (detail.Critical ? "（重大）" : ""));
        Line("交辦說明", detail.Note);
        Line("處理人", detail.HandlerName);
        Line("建立日", Day(detail.CreatedAt));
        Line("期限", Day(detail.DueDate));
        Line("最近回覆", detail.LastReplyAt == null ? "尚未回覆" : Day(detail.LastReplyAt));
        Line("結案日", Day(detail.ClosedAt));
        if (detail.Paused) Line("狀態", "暫停（這個問題目前靜音中）");

        sb.AppendLine();
        sb.AppendLine(byName ? "【成員主機的狀態與說明——使用者提到的主機】" : "【成員主機的狀態與說明——最嚴重的幾台】");
        if (hosts.Count == 0) sb.AppendLine("（沒有可以提供的成員）");
        foreach (var host in hosts)
        {
            foreach (var m in host.Members.Select(x => x.Member)) sb.AppendLine($"- {Name(detail, m)}｜{StateText(m)}");
            if (host.HasMore) sb.AppendLine($"- {host.HostName}｜（這台主機在這張單還有其他案件，未列出）");
        }

        if (detail.PlainExplanation != null || detail.Guidance != null)
        {
            sb.AppendLine();
            sb.AppendLine("【處置參考】");
            Line("白話說明", detail.PlainExplanation ?? detail.Guidance?.Explanation);
            Line("影響", detail.Guidance?.Impact);
            Line("可能原因", string.Join("；", detail.Guidance?.LikelyCauses ?? new()));
            Line("處置步驟", string.Join("；", detail.Guidance?.NextSteps ?? new()));
        }

        sb.AppendLine();
        sb.AppendLine("【同一台主機、同一個問題過去的處理紀錄】");
        var anyPast = false;
        foreach (var (m, past) in hosts.SelectMany(h => h.Members).Where(x => x.Past.Count > 0))
        {
            anyPast = true;
            foreach (var p in past.Take(MaxPastPerMember))
                sb.AppendLine($"- {Name(detail, m)}｜{p.Date}｜{p.StatusText}" + (p.By == null ? "" : $"｜{p.By}") +
                              $"｜{(string.IsNullOrWhiteSpace(p.Note) ? "沒有寫說明" : Clip(p.Note))}");
            if (past.Count > MaxPastPerMember) sb.AppendLine($"- {Name(detail, m)}｜（更早的紀錄未列出）");
        }
        if (!anyPast) sb.AppendLine("（以上主機沒有可以提供的過去紀錄）");

        var evidence = hosts.SelectMany(h => h.Members).SelectMany(x => EvidenceLines(detail, x.Member)).ToList();
        if (evidence.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("【PRTG 佐證】");
            foreach (var line in evidence) sb.AppendLine(line);
        }

        if (detail.SampleMessages.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("【訊息樣本——成員中最近一次出現當天的事件原文】");
            sb.AppendLine(string.Join("\n---\n", detail.SampleMessages.Select(Cut)));
        }
        return sb.ToString();
    }

    /// <summary>主機名；多問題單另附問題名稱（單頭沒有單一問題，只寫主機分不出是哪一件）</summary>
    private static string Name(WorkOrderDetailDto detail, WorkOrderMemberDto m) =>
        detail.Source == null && IssueSignatureKey.TryParseFull(m.IssueKey) is { } key
            ? $"{m.HostName}（{IssueNames.For(key.Source, key.EventId)}）"
            : m.HostName;

    private static string StateText(WorkOrderMemberDto m)
    {
        var parts = new List<string> { m.Cancelled ? "已取消交辦" : HandlingTextHelpers.IssueStatusText(m.Status) };
        if (m.ClosedAt != null) parts.Add($"{Day(m.ClosedAt)} 結案");
        else if (m.DueDate != null)
            parts.Add((m.Status == IssueHandlingStatuses.Observing ? "觀察至 " : "期限 ") + Day(m.DueDate) + (m.Overdue ? "（已過）" : ""));
        parts.Add($"發生期間 {Day(m.FirstLinkedDate)}～{Day(m.LastLinkedDate)}");
        if (m.HostDisabled) parts.Add("主機已停用");
        if (m.IsRecurrence) parts.Add("結案後又再發生");
        if (m.PriorDismissal != null) parts.Add($"先前於 {Day(m.PriorDismissal.ClosedAt)} 判定不處理，仍在發生");
        if (m.ObservedRecurDays is int days) parts.Add(days == 0 ? "觀察期間沒有再發生" : $"觀察期間再發生 {days} 天");
        parts.Add(m.Note == null ? "沒有寫說明" : $"說明：{Clip(m.Note)}");
        return string.Join("｜", parts);
    }

    private static IEnumerable<string> EvidenceLines(WorkOrderDetailDto detail, WorkOrderMemberDto m)
    {
        if (m.PrtgEvidence is { } e)
            yield return $"- {Name(detail, m)}｜{Day(e.RecordDate)} 建案時的證據（品質：{e.Quality}）｜{Clip(e.Summary)}";
        if (m.DiskTrend is { } t)
            yield return $"- {Name(detail, m)}｜同感測器磁碟趨勢，資料截至 {Day(t.RecordDate)}" + (t.Detail == null ? "" : $"｜{Clip(t.Detail)}");
    }

    private static string? Day(DateTime? date) => date?.ToString("yyyy-MM-dd");

    /// <summary>說明類欄位：收成一行再截斷，換行才不能冒充另一台主機的紀錄</summary>
    private static string Clip(string text) => Cut(text.ReplaceLineEndings(" "));

    private static string Cut(string text) => TextTruncation.SafeCut(text.Trim(), FieldMaxChars, "…（節錄）");

    /// <summary>一台主機與它在這張單的成員；<paramref name="HasMore"/>＝還有成員沒帶</summary>
    internal sealed record HostMembers(string HostName, bool HasMore, IReadOnlyList<MemberContext> Members);

    internal sealed record MemberContext(WorkOrderMemberDto Member, IReadOnlyList<PastHandling> Past);

    /// <summary>一筆過去的處理紀錄；<paramref name="By"/> 為處理或標記的人，頁面沒有提供時為 null</summary>
    internal sealed record PastHandling(string Date, string StatusText, string? By, string? Note);
}
