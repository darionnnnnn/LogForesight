using System.Globalization;
using System.Net;
using System.Text.Json;
using LogForesight.Web.Models.Dto;

namespace LogForesight.Web.Services;

/// <summary>一個可以比對的名稱：主機（名稱、顯示名、IP）、群組或帳號（姓名、帳號）</summary>
internal sealed record FindName(long Id, string Label, IReadOnlyList<string> Names)
{
    /// <summary>主機所屬的群組；群組與帳號沒有</summary>
    public IReadOnlyCollection<long> GroupIds { get; init; } = Array.Empty<long>();
}

/// <summary>檢查回覆要用的純資料，備料當下以提問者的權限取好；不在裡面的主機、群組、帳號一律比對不到</summary>
internal sealed record FindScope(
    DateTime Today, IReadOnlyList<FindName> Hosts, IReadOnlyList<FindName> Groups, IReadOnlyList<FindName> Accounts, long SelfUserId)
{
    /// <summary>站台設定要顯示的日風險等級；null＝全部</summary>
    public IReadOnlySet<string>? DayRiskLevels { get; init; }
}

/// <summary>
/// AI 的回覆 → 一組完整的查詢條件。AI 只負責理解句子；這裡逐項對照條件清單與可見範圍，
/// 不在清單上的丟掉並說明，沒提到的用該頁預設。AI 寫的文字不會原樣出現在回答裡，
/// 只有句子裡真的出現過的字才會被引用。
/// </summary>
internal sealed class FindAnswerBuilder
{
    /// <summary>符合多個時最多列幾個選項</summary>
    internal const int MaxChoices = 8;

    /// <summary>一個名稱最多帶入幾個符合的項目；再多就請使用者寫清楚，網址也才不會過長</summary>
    internal const int MaxMatches = 50;

    /// <summary>已帶入清單裡一個條件最多列幾個名稱</summary>
    private const int MaxNamesShown = 5;

    private readonly FindCatalog _catalog;
    private readonly FindScope _scope;
    private readonly string _sentence;
    private readonly IReadOnlyDictionary<string, JsonElement> _reply;
    private readonly List<string> _notes = new();
    private readonly List<AiFindConditionDto> _applied = new();
    private readonly List<AiFindChoiceDto> _choices = new();
    private string? _choiceLabel;
    private string? _choiceNote;

    private FindAnswerBuilder(FindCatalog catalog, FindScope scope, string sentence, IReadOnlyDictionary<string, JsonElement> reply)
    {
        _catalog = catalog;
        _scope = scope;
        _sentence = Compact(sentence);
        _reply = reply;
    }

    public static AiAnswerDto Build(FindCatalog catalog, FindScope scope, string sentence, string reply)
    {
        var known = catalog.Fields.Select(f => f.Name).Append(FindCatalog.UnderstoodField).ToHashSet(StringComparer.Ordinal);
        var parsed = AiJson.TryParseDetailed<Dictionary<string, JsonElement>>(reply, r => r.Keys.Any(known.Contains)).Value;
        // 空物件是「沒有提到任何條件」，但只在它就是整份回覆時採信；夾在其他文字裡的 {} 不是答案
        if (parsed is null || (parsed.Count == 0 && reply.Trim() != "{}"))
            return Reject(catalog, "AI 這次的回覆不是篩選條件，沒有套用。請換個說法再試一次。");
        if (parsed.TryGetValue(FindCatalog.UnderstoodField, out var understood) && Bool(understood) == false)
            return Reject(catalog, $"這句話看不出要找什麼資料，沒有套用。可以寫出日期、對象或狀態，例如「{catalog.Examples[0].Sentence}」。");

        var builder = new FindAnswerBuilder(catalog, scope, sentence, parsed);
        if (parsed.Keys.Any(k => !known.Contains(k))) builder.Note("AI 填了這一頁沒有的條件，已略過。");
        return builder.Build();
    }

    private AiAnswerDto Build()
    {
        if (!TryDates(out var from, out var to)) return Reject(_catalog, _notes[^1]);

        var query = _catalog.Page == "audit" ? BuildAudit(from, to) : BuildRecords(from, to);
        foreach (var text in Texts("unused")) Note($"這一頁沒有對應「{Quote(text)}」的條件，結果不會照它篩選。");

        // 提到的條件全部不能用：套用預設等於把使用者原本的條件換成一份他沒有要的結果
        if (_notes.Count > 0 && _choices.Count == 0 && _applied.All(a => a.IsDefault))
            return Reject(_catalog, _notes.Append("沒有其他可以用的條件，沒有套用。").ToArray());

        return new AiAnswerDto
        {
            Find = new AiFindDto
            {
                Page = _catalog.Page,
                Query = _choices.Count > 0 ? null : query,
                Applied = _applied,
                Notes = _notes,
                ChoiceLabel = _choiceLabel,
                ChoiceNote = _choiceNote,
                Choices = _choices
            }
        };
    }

    // ── 問題查詢 ─────────────────────────────────────────────

    private string BuildRecords(string from, string to)
    {
        // 該頁的主機與群組是「任一符合就列出」。「業務部的 WEB01」指的是那一台，兩個都帶會把整個業務部列出來：
        // 主機先在提到的群組裡找；指定的主機所在的群組只是在說是哪一台，不再帶，其他群組照帶
        var groupTerms = Texts("groups");
        var mentioned = groupTerms.SelectMany(term => Lookup(_scope.Groups, term)).Select(g => g.Id).ToHashSet();
        var members = _scope.Hosts.Where(h => h.GroupIds.Any(mentioned.Contains)).Select(h => h.Id).ToHashSet();
        var hosts = Match("hosts", Texts("hosts"), _scope.Hosts, "台", members);
        var hostGroups = hosts.All.SelectMany(h => h.GroupIds).ToHashSet();
        var ofHosts = groupTerms.Where(term => Lookup(_scope.Groups, term).Any(g => hostGroups.Contains(g.Id))).ToList();
        var groups = Match("groups", groupTerms.Except(ofHosts).ToList(), _scope.Groups, "個");
        if (ofHosts.Count > 0) Note($"已經指定主機，不另外列出{string.Concat(ofHosts.Select(term => $"「{Quote(term)}」"))}的其他主機。");
        if (hosts.All.Any() && groups.All.Any()) Note("主機和主機群組是任一符合就列出，不是兩個都要符合。");
        var statuses = Options("statuses");
        var overdue = Flag("overdue") == true;
        var unassigned = Flag("unassigned") == true;
        var view = View(new[]
        {
            (RecordQuerySupport.Statuses, statuses.Count > 0),
            (RecordQuerySupport.Overdue, overdue),
            (RecordQuerySupport.Unassigned, unassigned)
        }.Where(c => c.Item2).Select(c => c.Item1).ToList());
        var risks = Risks(view);
        var categories = Options("categories");
        AddOptions("categories", categories);
        AddOptions("statuses", statuses);
        if (overdue) Add("overdue", "是");
        if (unassigned) Add("unassigned", "是");
        var eventId = EventId();
        if (eventId is { } id) Add("eventId", id.ToString());
        var source = Texts("source").FirstOrDefault();
        if (source is not null) Add("source", Quote(source));
        Add("view", ViewLabel(view), isDefault: view == RecordView.ByIssue);

        // 參數名、順序與寫法同 records.js 的 buildQueryString，套用後網址才會逐字相同
        string Query(IEnumerable<long> hostIds, IEnumerable<long> groupIds) => QueryString(
            ("hostIds", Csv(hostIds)),
            ("groupIds", Csv(groupIds)),
            ("riskLevels", string.Join(',', risks.Select(o => o.Code))),
            ("categories", string.Join(',', categories.Select(o => o.Code))),
            ("from", from),
            ("to", to),
            ("eventId", eventId?.ToString() ?? string.Empty),
            ("statuses", string.Join(',', statuses.Select(o => o.Code))),
            ("overdue", overdue ? "true" : string.Empty),
            ("unassigned", unassigned ? "true" : string.Empty),
            ("source", source ?? string.Empty),
            ("view", view == RecordView.Detail ? string.Empty : FindCatalogs.ViewCodes[view]));

        AddChoices(hosts, "台", ids => Query(ids, groups.Ids));
        AddChoices(groups, "個", ids => Query(hosts.Ids, ids));
        return Query(hosts.Ids, groups.Ids);
    }

    /// <summary>
    /// 依問題檢視篩的是問題的嚴重度；其他檢視篩的是日風險等級，站台設定不顯示的等級在那裡選不到，帶過去會變成不限等級。
    /// </summary>
    private IReadOnlyList<FindOption> Risks(RecordView view)
    {
        var shown = view == RecordView.ByIssue ? null : _scope.DayRiskLevels;
        bool IsShown(FindOption option) => shown is null || shown.Contains(option.Code);

        var asked = Options("riskLevels");
        var hidden = asked.Where(o => !IsShown(o)).Select(o => o.Label).ToList();
        if (hidden.Count > 0) Note($"站台設定不顯示風險「{string.Join('、', hidden)}」的日子，已略過。");

        var risks = asked.Where(IsShown).ToList();
        var isDefault = risks.Count == 0;
        if (isDefault) risks = _catalog.Field("riskLevels").Options.Where(o => RiskLevels.IsActionable(o.Code) && IsShown(o)).ToList();
        AddOptions("riskLevels", risks, isDefault);
        return risks;
    }

    /// <summary>檢視方式：沒指定用該頁預設（依問題）；帶了那個檢視不支援的條件時，換成支援的並說明</summary>
    private RecordView View(IReadOnlyList<string> conditions)
    {
        var requested = Option("view");
        var view = requested is null ? RecordView.ByIssue : FindCatalogs.ViewCodes.First(v => v.Value == requested.Code).Key;
        var blocked = conditions.Where(c => !RecordQuerySupport.Supports(view, c)).ToList();
        if (blocked.Count > 0)
        {
            var old = ViewLabel(view);
            view = new[] { RecordView.ByIssue, RecordView.Detail }.First(v => conditions.All(c => RecordQuerySupport.Supports(v, c)));
            Note($"「{string.Join('、', blocked.Select(c => _catalog.Field(c).Label))}」在「{old}」檢視不能用，已改成「{ViewLabel(view)}」檢視。");
        }
        return view;
    }

    private string ViewLabel(RecordView view) => _catalog.Field("view").Options.First(o => o.Code == FindCatalogs.ViewCodes[view]).Label;

    // ── 稽核 ─────────────────────────────────────────────────

    private string BuildAudit(string from, string to)
    {
        var account = Account();
        var actions = Options("actions");
        AddOptions("actions", actions);
        var result = Option("result");
        if (result is not null) Add("result", result.Label);

        // 指定了動作就照指定的查；沒指定時沿用該頁預設，不讓大量登入登出蓋過其他紀錄
        var hide = actions.Count == 0 && Flag("hideLogins") != false;
        if (actions.Count == 0) _applied.Add(new AiFindConditionDto { Label = "登入成功與登出", Value = hide ? "隱藏" : "顯示", IsDefault = hide });
        if (from.Length == 0 && (hide || actions.Count > 0 || result is not null || account.All.Any()))
            Note($"不限日期又有其他條件時，只查得到近 {AuditLogStore.DefaultRangeDays} 天；要看更早的請寫出日期。");

        // 參數名、順序與寫法同 audit.js 的 conditionParams；不限日期時 from／to 仍以空值寫出
        string Query(IEnumerable<long> userIds) => QueryString(new[] { "from", "to" },
            ("from", from),
            ("to", to),
            ("userId", Csv(userIds)),
            ("actions", string.Join(',', actions.Select(o => o.Code))),
            ("excludeActions", hide ? $"{AuditActions.Login},{AuditActions.Logout}" : string.Empty),
            ("result", result?.Code ?? string.Empty));

        // 帳號條件一次只能一個，沒有「全部」可選
        AddChoices(account, "個", ids => Query(ids), offerAll: false);
        return Query(account.Ids);
    }

    private FindMatch Account()
    {
        if (Raw("account") is not [FindCatalogs.Self]) return Match("account", Texts("account"), _scope.Accounts, "個");

        var self = _scope.Accounts.FirstOrDefault(a => a.Id == _scope.SelfUserId);
        if (self is null)
        {
            Note("你目前的帳號不在使用者清單裡，無法只看自己的紀錄。");
            return FindMatch.None;
        }
        Add("account", self.Label);
        return new FindMatch(new List<FindName> { self }, null, Array.Empty<FindName>());
    }

    // ── 日期 ─────────────────────────────────────────────────

    /// <summary>問題查詢只有分析過的日子才有資料，最新到昨天；稽核是即時的，到今天</summary>
    private DateTime Latest => _catalog.Page == "audit" ? _scope.Today : _scope.Today.AddDays(-1);

    /// <summary>決定 from／to。結束早於開始時整句都不套用（回 false，原因在最後一則說明）</summary>
    private bool TryDates(out string from, out string to)
    {
        from = to = string.Empty;
        var code = Option("dates");
        var weekday = Number("weekday", 1, 7);
        var lastDays = Number("lastDays", 1, FindDates.MaxLastDays);
        var byWeekday = weekday is not null && code?.Code is (FindDates.ThisWeek or FindDates.LastWeek);
        if (weekday is not null && !byWeekday) Note("星期幾要搭配本週或上週才算得出日期，已略過。");

        // 沒寫年份的日期取今天以前最近的一次；句子說了去年，就從去年底往前算
        var notAfter = code?.Code == FindDates.LastYear ? new DateTime(_scope.Today.Year - 1, 12, 31) : _scope.Today;
        var useGuess = code is null ? lastDays is null : IsPartOf(code.Code, notAfter);
        var writtenFrom = WrittenDate("from", notAfter, null, useGuess);
        var writtenTo = WrittenDate("to", notAfter, writtenFrom?.From, useGuess);

        FindRange range;
        string? said = null;
        var isDefault = false;
        if (writtenFrom is not null || writtenTo is not null)
        {
            if (writtenFrom is { } start && writtenTo is { } end && end.To < start.From)
            {
                Note($"結束日期（{Day(end.To)}）早於開始日期（{Day(start.From)}），沒有套用。請確認日期後再說一次。");
                return false;
            }
            var last = writtenTo?.To ?? (writtenFrom!.Value.From > Latest ? writtenFrom.Value.To : Latest);
            range = writtenFrom is { } first ? new FindRange(first.From, last) : FindDates.LastDays(DaysWithoutStart, last);
            if (writtenFrom is null) Note($"沒有寫起始日期，先看到結束日期為止的 {DaysWithoutStart} 天。");
        }
        else if (code?.Code == FindDates.Unlimited)
        {
            Add("dates", code.Label);
            return true;
        }
        else if (code is not null)
        {
            range = FindDates.Of(code.Code, weekday, _scope.Today, Latest);
            said = byWeekday ? $"{code.Label}{"一二三四五六日"[weekday!.Value - 1]}" : code.Label;
        }
        else if (lastDays is { } days)
        {
            range = FindDates.LastDays(days, Latest);
            said = $"最近 {days} 天";
        }
        else
        {
            range = FindDates.LastDays(7, Latest);
            said = "最近 7 天";
            isDefault = true;
        }

        from = Day(range.From);
        to = Day(range.To);
        var span = range.From == range.To ? from : $"{from}～{to}";
        Add("dates", said is null ? span : $"{said}（{span}）", isDefault);

        if (range.From > _scope.Today) Note("這段日期還沒到，查不到資料。");
        else if (_catalog.Page != "audit" && range.To >= _scope.Today) Note("今天的資料要等夜間分析後才看得到。");
        return true;
    }

    /// <summary>只寫了結束日期時往前看幾天。稽核沒有起始日期時只查近 90 天，照樣留空的話，更早的結束日期會一筆都查不到</summary>
    private int DaysWithoutStart => _catalog.Page == "audit" ? AuditLogStore.DefaultRangeDays : 7;

    /// <summary>
    /// 使用者寫的日期。句子裡沒有這幾個字就是 AI 自己算的：句子已經用「上週」「最近 3 天」表示期間時不採用，
    /// <paramref name="useGuess"/>（沒有別的依據，「十月五號」會變成 10/5；或 <see cref="IsPartOf"/>）時才採用，並請使用者確認。
    /// </summary>
    private FindRange? WrittenDate(string name, DateTime notAfter, DateTime? notBefore, bool useGuess)
    {
        if (Raw(name).FirstOrDefault() is not { } text) return null;
        var mentioned = Mentioned(text);
        if (!mentioned && !useGuess) return null;

        var range = FindDates.Parse(text, notAfter, notBefore);
        if (range is null)
            Note(mentioned
                ? $"看不懂日期「{Quote(text)}」，已略過。日期可以寫成 10/5 或 2026/10/5。"
                : $"「{_catalog.Field(name).Label}」的內容不是日期，已略過。");
        else if (!mentioned)
            Note("日期是 AI 推算的，請確認是不是你要的。");
        return range;
    }

    /// <summary>
    /// 「上個月五號」「去年十月以後」：月與年沒有別的欄位可以填到日，AI 只能自己換算成 11/5、10月，落在那段期間裡就是使用者說的。
    /// 剛好是整段、或超出去的，是 AI 替「上個月」算的頭尾，程式算的才準。
    /// </summary>
    private bool IsPartOf(string code, DateTime notAfter)
    {
        if (!FindDates.IsMonthOrYear(code) || Raw("from").FirstOrDefault() is not { } text || FindDates.Parse(text, notAfter) is not { } start) return false;
        var period = FindDates.Of(code, null, _scope.Today, Latest);
        var end = Raw("to").FirstOrDefault() is { } to ? FindDates.Parse(to, notAfter, start.From)?.To : period.To;
        return start.From >= period.From && end <= period.To && (start.From, end) != (period.From, period.To);
    }

    private static string Day(DateTime date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    // ── 主機、群組、帳號比對 ─────────────────────────────────

    /// <summary>比對結果：<see cref="Picked"/> 已確定；<see cref="Term"/> 有值時，<see cref="Candidates"/> 要由使用者選</summary>
    private sealed record FindMatch(IReadOnlyList<FindName> Picked, string? Term, IReadOnlyList<FindName> Candidates)
    {
        public static readonly FindMatch None = new(Array.Empty<FindName>(), null, Array.Empty<FindName>());
        public IEnumerable<long> Ids => Picked.Select(p => p.Id);
        public IEnumerable<FindName> All => Picked.Concat(Candidates);
    }

    private static bool IsNamed(FindName item, string term) => item.Names.Any(x => string.Equals(x, term, StringComparison.OrdinalIgnoreCase));

    /// <summary>完全相同優先，其次是包含。完整的 IP 只認完全相同：10.0.0.1 不是 10.0.0.11</summary>
    private static List<FindName> Lookup(IReadOnlyList<FindName> all, string term)
    {
        var exact = all.Where(n => IsNamed(n, term)).ToList();
        return exact.Count > 0 || IpSyntax.IsStrictIpv4(term)
            ? exact
            : all.Where(n => n.Names.Any(x => x.Contains(term, StringComparison.OrdinalIgnoreCase))).ToList();
    }

    /// <summary>
    /// 逐個名稱在可見範圍內比對。只有一個符合直接帶入；符合多個時讓使用者選，一次只問一個，其他符合多個的名稱全部帶入並說明。
    /// 有 <paramref name="prefer"/> 裡的就只看那些。
    /// </summary>
    private FindMatch Match(string field, IReadOnlyList<string> terms, IReadOnlyList<FindName> all, string unit, IReadOnlySet<long>? prefer = null)
    {
        var label = _catalog.Field(field).Label;
        var single = _catalog.Field(field).Kind == FindFieldKind.Text;
        var picked = new List<FindName>();
        string? askTerm = null;
        IReadOnlyList<FindName> ask = Array.Empty<FindName>();

        foreach (var term in terms)
        {
            var found = Lookup(all, term);
            var preferred = found.Where(n => prefer?.Contains(n.Id) == true).ToList();
            if (preferred.Count > 0) found = preferred;

            if (found.Count == 0)
                Note($"找不到{label}「{Quote(term)}」：可能不存在，或不在你看得到的範圍，已略過。");
            else if (found.Count == 1)
            {
                picked.Add(found[0]);
                if (!IsNamed(found[0], term)) Note($"沒有{label}正好叫「{Quote(term)}」，已帶入名稱包含它的「{found[0].Label}」。");
            }
            else if (found.Count > MaxMatches)
                Note($"符合「{Quote(term)}」的{label}有 {found.Count} {unit}，太多了，已略過。請寫完整一點。");
            else if (_choiceLabel is null)
            {
                _choiceLabel = label;
                (askTerm, ask) = (term, found);
            }
            else if (single)
                Note($"符合「{Quote(term)}」的{label}有 {found.Count} {unit}，已略過。請寫完整一點。");
            else
            {
                picked.AddRange(found);
                Note($"符合「{Quote(term)}」的{label}有 {found.Count} {unit}，已全部帶入。");
            }
        }

        picked = picked.DistinctBy(p => p.Id).ToList();
        if (picked.Count > 0) Add(field, Names(picked));
        return new FindMatch(picked, askTerm, ask);
    }

    private void AddChoices(FindMatch match, string unit, Func<IEnumerable<long>, string> query, bool offerAll = true)
    {
        if (match.Term is null) return;
        var total = match.Candidates.Count;
        _choiceNote = $"符合「{Quote(match.Term)}」的{_choiceLabel}有 {total} {unit}，請選一個"
                      + (total > MaxChoices ? $"（只列出前 {MaxChoices} {unit}，也可以把名稱寫完整一點）。" : "。");
        _choices.AddRange(match.Candidates.Take(MaxChoices).Select(c => new AiFindChoiceDto
        {
            Label = c.Label,
            Query = query(match.Ids.Append(c.Id).Distinct())
        }));
        if (offerAll)
            _choices.Add(new AiFindChoiceDto { Label = $"全部（{total} {unit}）", Query = query(match.Ids.Concat(match.Candidates.Select(c => c.Id)).Distinct()) });
    }

    private static string Names(IReadOnlyList<FindName> picked) =>
        string.Join('、', picked.Take(MaxNamesShown).Select(p => p.Label)) + (picked.Count > MaxNamesShown ? $" 等 {picked.Count} 個" : string.Empty);

    // ── 讀取並檢查一個欄位 ───────────────────────────────────

    /// <summary>欄位的原始文字；單一值與陣列都接受，空值視為沒提到，型別不對的丟掉</summary>
    private IReadOnlyList<string> Raw(string name)
    {
        if (!_reply.TryGetValue(name, out var value) || value.ValueKind == JsonValueKind.Null) return Array.Empty<string>();
        var items = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToList() : new List<JsonElement> { value };
        var texts = new List<string>();
        foreach (var item in items)
        {
            if (item.ValueKind is JsonValueKind.String or JsonValueKind.Number)
            {
                var text = (item.ValueKind == JsonValueKind.String ? item.GetString()! : item.GetRawText()).Trim();
                if (text.Length > 0) texts.Add(text);
            }
            else if (item.ValueKind != JsonValueKind.Null)
                Note($"「{_catalog.Field(name).Label}」的內容不能用，已略過。");
        }
        return texts.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>照抄的文字：句子裡沒有的字是 AI 自己加的，不採用</summary>
    private IReadOnlyList<string> Texts(string name)
    {
        var field = _catalog.Field(name);
        var kept = new List<string>();
        foreach (var text in Raw(name))
        {
            if (field.Kind == FindFieldKind.Text && kept.Count == 1) Note($"「{field.Label}」一次只能查一個，只採用第一個。");
            else if (Mentioned(text)) kept.Add(text);
            else if (field.Params.Count > 0) Note($"AI 填的「{field.Label}」不在你的句子裡，已略過。");
        }
        return kept;
    }

    private IReadOnlyList<FindOption> Options(string name)
    {
        var field = _catalog.Field(name);
        var wanted = Raw(name);
        // 依清單順序，不依 AI 給的順序：同一組條件永遠是同一個網址
        var kept = field.Options.Where(o => wanted.Contains(o.Code, StringComparer.Ordinal)).ToList();
        if (kept.Count < wanted.Count) Note($"AI 填的「{field.Label}」有清單外的選項，已略過。");
        if (field.Kind == FindFieldKind.Option && kept.Count > 1)
        {
            Note($"「{field.Label}」一次只能選一個，只採用「{kept[0].Label}」。");
            kept = kept.Take(1).ToList();
        }
        return kept;
    }

    private FindOption? Option(string name) => Options(name).FirstOrDefault();

    private bool? Flag(string name)
    {
        if (!_reply.TryGetValue(name, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        var flag = Bool(value);
        if (flag is null) Note($"「{_catalog.Field(name).Label}」的內容不能用，已略過。");
        return flag;
    }

    /// <summary>小模型偶爾把 true／false 寫成字串</summary>
    private static bool? Bool(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.String when bool.TryParse(value.GetString(), out var parsed) => parsed,
        _ => null
    };

    private int? Number(string name, int min, int max)
    {
        if (Raw(name).FirstOrDefault() is not { } text) return null;
        if (int.TryParse(text, out var number) && number >= min && number <= max) return number;
        Note($"「{_catalog.Field(name).Label}」要是 {min} 到 {max} 的數字，已略過。");
        return null;
    }

    private int? EventId()
    {
        if (Texts("eventId").FirstOrDefault() is not { } text) return null;
        if (int.TryParse(text, out var id) && id >= 0) return id;
        Note("Event ID 要是數字，已略過。");
        return null;
    }

    // ── 共用 ─────────────────────────────────────────────────

    private void Add(string field, string value, bool isDefault = false) =>
        _applied.Add(new AiFindConditionDto { Label = _catalog.Field(field).Label, Value = value, IsDefault = isDefault });

    private void AddOptions(string field, IReadOnlyList<FindOption> options, bool isDefault = false)
    {
        if (options.Count > 0) Add(field, string.Join('、', options.Select(o => o.Label)), isDefault);
    }

    /// <summary>略過了什麼、自動調整了什麼；同一句只留一次</summary>
    private void Note(string text)
    {
        if (!_notes.Contains(text)) _notes.Add(text);
    }

    private bool Mentioned(string text) => _sentence.Contains(Compact(text), StringComparison.OrdinalIgnoreCase);

    private static string Compact(string text) => string.Concat(text.Where(c => !char.IsWhiteSpace(c)));

    private static string Quote(string text) => TextTruncation.SafeCutEllipsis(text, 40);

    private static string Csv(IEnumerable<long> ids) => string.Join(',', ids);

    private static string QueryString(params (string Name, string Value)[] parts) => QueryString(Array.Empty<string>(), parts);

    /// <summary>編碼與瀏覽器的 URLSearchParams 相同，空值不寫（<paramref name="keepEmpty"/> 列出的除外）</summary>
    private static string QueryString(string[] keepEmpty, params (string Name, string Value)[] parts) =>
        string.Join('&', parts.Where(p => p.Value.Length > 0 || keepEmpty.Contains(p.Name)).Select(p => $"{p.Name}={Encode(p.Value)}"));

    private static string Encode(string value) =>
        WebUtility.UrlEncode(value).Replace("!", "%21").Replace("(", "%28").Replace(")", "%29");

    private static AiAnswerDto Reject(FindCatalog catalog, params string[] reasons) =>
        new() { Find = new AiFindDto { Page = catalog.Page, Notes = reasons.ToList() } };
}
