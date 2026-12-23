using LogForesight.Core.Models;
using System.Reflection;
using System.Text.Json;
using LogForesight.Web.Auth;
using LogForesight.Web.Models.Dto;

namespace LogForesight.Web.Services;

/// <summary>操作說明書單一章節的完整內容（回饋十五輪批次E）。Keywords 只供 AI 選節計分使用，
/// 不外洩到 <see cref="HelpChapterDto"/>——前端不需要知道計分用的關鍵字清單。
/// <paramref name="Type"/>／<paramref name="Href"/>（回饋十八輪批次H）：type=link 的章節
/// （目前只有啟動精靈）沒有 Markdown 內容，Content 恆為空字串。
/// <paramref name="AiContent"/>（回饋二十七輪作業 G）：AI 問答專用的詳細版原文，
/// manifest 有填 aiFile 時才有值；要餵給 AI 的內容一律走 <see cref="ContentForAi"/>，
/// 不要直接讀這個欄位。
/// <paramref name="Requires"/>（第 76-2 輪批次 F）：章節可見所需的能力清單，**任一**命中即可見
/// （與頁面 <c>[Permission]</c> 多個能力的 OR 語意相同）；null 表示公開章節。
/// 能力名稱在載入時就驗證過必為 <see cref="Capability"/> 成員。
/// <paramref name="Pages"/>：說明這一章的頁面代號（<c>wwwroot/js/pages</c> 的檔名），第一項是主要頁面；
/// 章節條件與該頁的存取條件相同。null＝不對應特定頁面。</summary>
public record HelpChapter(string Id, string Title, string Content, List<string> Keywords, List<string> Related, string Icon,
    string Type = "markdown", string? Href = null, string AiContent = "", IReadOnlyList<string>? Requires = null,
    IReadOnlyList<string>? Pages = null)
{
    /// <summary>實際餵給 AI 的內容：沒有 AI 版時 fallback 成使用者版。
    /// **fallback 只寫在這裡一處**——寫在載入端的話，任何直接建構 HelpChapter 的地方
    /// （測試、未來的其他來源）都會拿到空內容，而且空得無聲無息。</summary>
    public string ContentForAi => string.IsNullOrEmpty(AiContent) ? Content : AiContent;
}

/// <summary>
/// 操作說明書內容載入（docs/archive/FEEDBACK-15-PLAN.md 批次E-1）：manifest.json＋各章節 Markdown
/// 皆以內嵌資源編進組件（見 csproj 的 EmbeddedResource），部署零額外檔案。Singleton 生命週期——
/// 內容編譯進組件，執行期間不會變，只需要載入一次；用 <see cref="Lazy{T}"/> 延後到第一次真的用到
/// 才載入，一般請求（不進手冊頁的人）不必付這個成本。
/// </summary>
public class HelpContentService
{
    private const string ResourceSuffixPrefix = "HelpContent.";
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly Lazy<List<HelpChapter>> _chapters = new(Load);

    public IReadOnlyList<HelpChapter> Chapters => _chapters.Value;

    // 以章節 id 為鍵：內容編在組件裡、執行期間不變，切一次即可（筆數＝章節數）
    private readonly Lazy<Dictionary<string, IReadOnlyList<HelpSection>>> _sections;

    public HelpContentService()
    {
        _sections = new Lazy<Dictionary<string, IReadOnlyList<HelpSection>>>(
            () => Chapters.ToDictionary(c => c.Id, HelpSectionSelector.Split));
    }

    /// <summary>章節 AI 版依標題切出的小節</summary>
    public IReadOnlyList<HelpSection> SectionsOf(HelpChapter chapter) => _sections.Value[chapter.Id];

    /// <summary>依檢視者的 Capabilities 過濾出可見章節清單。</summary>
    public IReadOnlyList<HelpChapter> GetVisibleChapters(IReadOnlySet<Capability> capabilities, bool hideSetupWizard = false)
    {
        return Chapters
            .Where(c => !(hideSetupWizard && c.Id == "setup-wizard"))
            .Where(c => c.Requires == null || c.Requires.Any(name => InputParsing.TryParseDefinedEnum<Capability>(name, out var required) && capabilities.Contains(required)))
            .ToList();
    }

    /// <summary>
    /// 依檢視者的 Capabilities 過濾可見章節，並將指向已被過濾章節的 Related 連結一併剪除（prune）。
    /// <paramref name="hideSetupWizard"/>（回饋十八輪批次H）：精靈全部步驟完成後使用者選擇隱藏時，
    /// 濾掉 id=setup-wizard 的導引卡章節。
    /// </summary>
    public HelpManualDto GetManual(IReadOnlySet<Capability> capabilities, bool hideSetupWizard = false)
    {
        var visibleChapters = GetVisibleChapters(capabilities, hideSetupWizard);
        var visibleIds = visibleChapters.Select(c => c.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        return new HelpManualDto
        {
            Chapters = visibleChapters.Select(c => new HelpChapterDto
            {
                Id = c.Id,
                Title = c.Title,
                Content = c.Content,
                Related = c.Related.Where(id => visibleIds.Contains(id)).ToList(),
                Icon = c.Icon,
                Type = c.Type,
                Href = c.Href
            }).ToList()
        };
    }

    private static List<HelpChapter> Load()
    {
        var assembly = typeof(HelpContentService).Assembly;

        using var manifestStream = OpenResource(assembly, "manifest.json");
        using var manifestReader = new StreamReader(manifestStream);
        var manifest = JsonSerializer.Deserialize<ManifestRoot>(manifestReader.ReadToEnd(), JsonOptions)
            ?? throw new InvalidOperationException("操作說明書 manifest 解析失敗（內嵌資源格式不正確）。");

        var chapters = new List<HelpChapter>();
        foreach (var entry in manifest.Chapters)
        {
            // type=link 章節（回饋十八輪批次H，目前只有啟動精靈）沒有對應的 Markdown 檔——
            // File 欄位在 manifest 裡就沒填，載入時直接跳過開檔，Content 留空；
            // AiContent 同 Content 維持空字串（沒有可塞進 prompt 的說明文字）。
            if (entry.Type == "link")
            {
                chapters.Add(new HelpChapter(entry.Id, entry.Title, "", entry.Keywords, entry.Related, entry.Icon,
                    entry.Type, entry.Href, AiContent: "", Requires: ParseRequires(entry.Id, entry.Requires), Pages: entry.Pages));
                continue;
            }

            using var contentStream = OpenResource(assembly, entry.File);
            using var contentReader = new StreamReader(contentStream);
            var content = contentReader.ReadToEnd().TrimEnd();

            // aiFile（回饋二十七輪作業 G）：有填且對應內嵌資源存在時讀 AI 版；讀不到就留空字串，
            // 由 HelpChapter.ContentForAi 統一 fallback 回使用者版（fallback 不在這裡重寫一份）
            var aiContent = string.Empty;
            if (!string.IsNullOrEmpty(entry.AiFile))
            {
                var aiSuffix = ResourceSuffixPrefix + entry.AiFile;
                var aiName = assembly.GetManifestResourceNames()
                    .FirstOrDefault(n => n.EndsWith(aiSuffix, StringComparison.Ordinal));
                if (aiName != null)
                {
                    using var aiStream = assembly.GetManifestResourceStream(aiName)!;
                    using var aiReader = new StreamReader(aiStream);
                    aiContent = aiReader.ReadToEnd().TrimEnd();
                }
            }

            chapters.Add(new HelpChapter(entry.Id, entry.Title, content,
                entry.Keywords, entry.Related, entry.Icon, entry.Type, entry.Href, AiContent: aiContent, Requires: ParseRequires(entry.Id, entry.Requires), Pages: entry.Pages));
        }
        return chapters;
    }

    /// <summary>
    /// 解析 manifest 的 requires：接受單一字串（既有寫法）或字串陣列（任一能力即可見）。
    /// **能力名稱不存在就丟例外**，不是靜默當成「誰都看不到」——打錯字的章節會從手冊無聲消失，
    /// 沒有人會發現；載入失敗則由守門測試立刻轉紅。
    /// </summary>
    internal static IReadOnlyList<string>? ParseRequires(string chapterId, JsonElement? element)
    {
        if (element is not { } value || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;

        var names = new List<string>();
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                names.Add(value.GetString() ?? "");
                break;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String)
                        throw new InvalidOperationException($"操作說明書章節 {chapterId} 的 requires 陣列只能放能力名稱字串。");
                    names.Add(item.GetString() ?? "");
                }
                break;
            default:
                throw new InvalidOperationException($"操作說明書章節 {chapterId} 的 requires 只能是能力名稱或能力名稱陣列。");
        }

        if (names.Count == 0)
            throw new InvalidOperationException($"操作說明書章節 {chapterId} 的 requires 是空陣列（要公開請直接省略 requires）。");
        foreach (var name in names)
        {
            if (!Enum.GetNames<Capability>().Contains(name, StringComparer.Ordinal))
                throw new InvalidOperationException($"操作說明書章節 {chapterId} 的 requires 寫了不存在的能力名稱「{name}」。");
        }
        return names;
    }

    /// <summary>用尾碼比對找內嵌資源，不寫死組件的根命名空間前綴——MSBuild 產生的資源名稱
    /// 前綴取決於 RootNamespace，尾碼（HelpContent.檔名）才是穩定不受組態影響的部分。</summary>
    private static Stream OpenResource(Assembly assembly, string fileName)
    {
        var suffix = ResourceSuffixPrefix + fileName;
        var name = assembly.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith(suffix, StringComparison.Ordinal));
        if (name == null)
            throw new InvalidOperationException($"找不到操作說明書內嵌資源：{fileName}（預期尾碼 {suffix}）。");
        return assembly.GetManifestResourceStream(name)!;
    }

    private class ManifestChapter
    {
        public string Id { get; set; } = "";
        public string Title { get; set; } = "";
        public string File { get; set; } = "";
        public List<string> Keywords { get; set; } = new();
        public List<string> Related { get; set; } = new();
        public string Icon { get; set; } = "";

        /// <summary>"markdown"（省略時的預設值，既有章節不用改）｜"link"（回饋十八輪批次H）</summary>
        public string Type { get; set; } = "markdown";

        public string? Href { get; set; }

        /// <summary>選填：AI 問答用的詳細版內容檔（回饋二十七輪作業 G）。沒填就沿用
        /// <see cref="File"/> 的內容——使用者版與 AI 版分離是加值，不是每章的必要條件。</summary>
        public string? AiFile { get; set; }

        /// <summary>選填：章節所需的 Capability 名稱，單一字串（"Maintain"）或字串陣列（["DevMonitor","Maintain"]，
        /// 任一能力即可見，與頁面 [Permission] 的 OR 語意相同）。未指定表示公開章節，登入者皆可見。</summary>
        public JsonElement? Requires { get; set; }

        /// <summary>選填：對應的頁面代號，見 <see cref="HelpChapter.Pages"/></summary>
        public List<string>? Pages { get; set; }
    }

    private class ManifestRoot
    {
        public List<ManifestChapter> Chapters { get; set; } = new();
    }
}
