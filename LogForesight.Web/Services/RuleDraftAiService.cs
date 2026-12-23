using System.Text;
using System.Text.Json.Serialization;
using LogForesight.Core.Analysis;
using LogForesight.Core.Models;
using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;

namespace LogForesight.Web.Services;

/// <summary>
/// 規則維護「AI 草擬說明」：依規則的比對條件草擬白話說明、不處理的影響、常見原因、處置步驟，
/// 填回表單讓維護者核對後自行儲存。這裡只組 prompt 與整理回覆，不讀寫規則。
/// </summary>
public class RuleDraftAiService
{
    public const int MaxTextChars = 500;
    public const int MaxItems = 8;
    public const int MaxItemChars = 200;

    /// <summary>單一訊息子字串放進 prompt 的長度上限</summary>
    private const int MaxPatternChars = 200;

    public const string SystemPrompt =
        "你是維運偵測規則的說明撰寫助手。依照提供的規則比對條件，草擬這條規則的說明，給不懂 IT 的人看。" +
        "一律使用台灣繁體中文與白話短句。只回一個 JSON 物件，欄位固定：" +
        "\"plainExplanation\"（字串：發生這種事件代表什麼，100 字以內）、" +
        "\"impact\"（字串：放著不處理會怎樣，100 字以內）、" +
        "\"likelyCauses\"（字串陣列：常見原因，最多 4 項）、" +
        "\"nextSteps\"（字串陣列：處置步驟，依先後順序，最多 5 項）。" +
        "沒有把握的欄位填空字串或空陣列，不可猜測，不可編造事件編號的意義、指令或檔案路徑。" +
        PromptDataFence.SystemNotice;

    private readonly IWebAiService _ai;

    public RuleDraftAiService(IWebAiService ai)
    {
        _ai = ai;
    }

    public bool Available => _ai.Available;

    /// <summary>沒有任何比對條件或說明可依據時不送 AI：只憑類別與嚴重度生得出來的只會是編的</summary>
    public static void EnsureDescribable(RuleDraftRequest request)
    {
        var hasCondition = request.Platform switch
        {
            "prtg" => !string.IsNullOrWhiteSpace(request.PrtgRuleCode),
            "linux" => !string.IsNullOrWhiteSpace(request.ProgramPattern) ||
                       !string.IsNullOrWhiteSpace(request.EventNamePattern) ||
                       request.MessagePatterns.Any(p => !string.IsNullOrWhiteSpace(p)),
            _ => !string.IsNullOrWhiteSpace(request.SourcePattern)
        };
        if (!hasCondition && string.IsNullOrWhiteSpace(request.Description))
            throw DomainException.Validation("請先填寫比對條件或說明，AI 才有依據可以草擬。");
    }

    public async Task<RuleDraftResponseDto> DraftAsync(RuleDraftRequest request)
    {
        // 四個鍵一個都沒有＝回的不是這份格式；鍵在、值是空的則是「沒有把握」，屬於正常回覆
        var output = await _ai.GenerateOnceAsync<RuleDraftAiOutput>(SystemPrompt, BuildUserPrompt(request),
            o => o.PlainExplanation != null || o.Impact != null || o.LikelyCauses != null || o.NextSteps != null);
        if (output == null) return new RuleDraftResponseDto { Failed = true };

        return new RuleDraftResponseDto
        {
            PlainExplanation = Text(output.PlainExplanation),
            Impact = Text(output.Impact),
            LikelyCauses = Items(output.LikelyCauses),
            NextSteps = Items(output.NextSteps)
        };
    }

    private static string Text(string? value) => TextTruncation.SafeCutEllipsis((value ?? "").Trim(), MaxTextChars);

    /// <summary>表單是一行一項：項目內的換行併成空白，空白項目丟掉</summary>
    private static List<string> Items(List<string?>? values) => (values ?? new())
        .Select(v => string.Join(' ', (v ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)).Trim())
        .Where(v => v.Length > 0)
        .Take(MaxItems)
        .Select(v => TextTruncation.SafeCutEllipsis(v, MaxItemChars))
        .ToList();

    /// <summary>規則欄位都是可由使用者輸入的文字：整段放進 <see cref="PromptDataFence"/> 界線</summary>
    internal static string BuildUserPrompt(RuleDraftRequest request)
    {
        var sb = new StringBuilder();
        void Line(string label, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) sb.Append(label).Append('：').Append(value.Trim()).Append('\n');
        }

        switch (request.Platform)
        {
            case "prtg":
                var code = (request.PrtgRuleCode ?? "").Trim();
                Line("平台", "PRTG 監控");
                if (code.Length > 0) Line("監控狀況", $"{IssueNames.PrtgKindText(code)}（{code}）");
                if (request.PrtgThreshold > 0) Line("門檻值（持續分鐘數或往返次數）", request.PrtgThreshold.ToString());
                Line("感測器分類", request.PrtgSensorCategory);
                break;
            case "linux":
                Line("平台", "Linux syslog");
                Line("程式名稱", request.ProgramPattern);
                Line("事件名稱", request.EventNamePattern);
                foreach (var pattern in request.MessagePatterns)
                    Line("訊息包含", TextTruncation.SafeCut((pattern ?? "").Trim(), MaxPatternChars));
                break;
            default:
                Line("平台", "Windows 事件記錄");
                Line("事件來源", request.SourcePattern);
                Line("Event ID", request.MatchAllEventIds ? "此來源的全部事件" : string.Join(", ", request.EventIds));
                break;
        }

        Line("類別", InputParsing.TryParseDefinedEnum<IssueCategory>(request.Category, out var category)
            ? IssueCategoryNames.Zh(category) : request.Category);
        Line("嚴重度", request.Severity switch { "High" => "高", "Medium" => "中", "Low" => "低", _ => request.Severity });
        if (request.ElevatesDayRisk) Line("重大", "命中當天直接列為高風險日");
        if (request.CountThreshold > 1) Line("當天次數門檻", request.CountThreshold.ToString());
        Line("現有的一句話說明", request.Description);

        return "以下是規則的比對條件：\n" + new PromptDataFence().Wrap(sb.ToString());
    }
}

/// <summary>AI 回覆的 JSON 形狀。解析端區分大小寫，鍵名以屬性明寫</summary>
public class RuleDraftAiOutput
{
    [JsonPropertyName("plainExplanation")]
    public string? PlainExplanation { get; set; }
    [JsonPropertyName("impact")]
    public string? Impact { get; set; }
    [JsonPropertyName("likelyCauses")]
    public List<string?>? LikelyCauses { get; set; }
    [JsonPropertyName("nextSteps")]
    public List<string?>? NextSteps { get; set; }
}
