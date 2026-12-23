using System.Text;
using System.Text.Json;
using LogForesight.Web.Auth;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Services;
using Xunit;
using Xunit.Abstractions;

namespace LogForesight.Tests;

/// <summary>測試句集一句話的結果；<see cref="Correct"/>＝換算後的完整條件與標準答案相同</summary>
internal sealed record FindSentenceResult(string Text, string Expected, string Actual)
{
    public bool Correct => Expected == Actual;
}

/// <summary>
/// 「找資料」的測試句集（<c>Fixtures/find-sentences.json</c>）：逐句問 AI，以正式的備料與檢查換算成條件，與標準答案比對。
/// 句子裡的主機、群組、帳號與「今天」都由檔案固定，換一天跑結果也相同。
/// </summary>
internal sealed class FindSentenceSet
{
    public static string FilePath => Path.Combine(ConvergenceScan.FindRepoRoot(), "LogForesight.Tests", "Fixtures", "find-sentences.json");

    public sealed record Sentence(string Page, string Text, string Expect);

    private readonly FindQuestionBriefer _briefer;
    public IReadOnlyList<Sentence> Sentences { get; }

    public FindSentenceSet()
    {
        using var file = JsonDocument.Parse(File.ReadAllText(FilePath));
        var root = file.RootElement;
        Sentences = root.GetProperty("sentences").EnumerateArray()
            .Select(s => new Sentence(s.GetProperty("page").GetString()!, s.GetProperty("text").GetString()!, s.GetProperty("expect").GetRawText())).ToList();

        var hosts = new FakeHostStore();
        var groups = new FakeHostGroupStore();
        foreach (var host in root.GetProperty("hosts").EnumerateArray())
        {
            var group = groups.FindByName(host.GetProperty("group").GetString()!) ?? groups.Upsert(new HostGroup { GroupName = host.GetProperty("group").GetString()! });
            hosts.Upsert(new WebHost { HostName = host.GetProperty("name").GetString()!, GroupIds = new List<long> { group.GroupId } });
        }
        var users = new FakeUserStore();
        foreach (var account in root.GetProperty("accounts").EnumerateArray())
            users.Upsert(new WebUser { Account = account.GetProperty("account").GetString()!, DisplayName = account.GetProperty("name").GetString()! });
        var asker = users.FindByAccount(root.GetProperty("asker").GetString()!)!;

        _briefer = new FindQuestionBriefer(FakeCurrentUser.ForUser(asker.UserId, Capability.ViewAudit), new AlwaysVisibleService(hosts), groups, users,
            new UserDisplayNameService(new FakeSystemSettingsStore()), new FakeSystemSettingsService(),
            new FixedLocalClock(DateTime.ParseExact(root.GetProperty("today").GetString()!, "yyyy-MM-dd", null).AddHours(9)));
    }

    public AiBrief Brief(Sentence sentence) => _briefer.BriefAsync(new AskAiRequest
    {
        Mode = AiQuestionModes.Find, Page = sentence.Page, Messages = { new ChatMessageDto { Role = "user", Content = sentence.Text } }
    }, default).GetAwaiter().GetResult();

    /// <summary>逐句詢問；<paramref name="ask"/> 回 null 代表 AI 沒有回應，算答錯</summary>
    public async Task<IReadOnlyList<FindSentenceResult>> RunAsync(Func<string, string, Task<string?>> ask)
    {
        var results = new List<FindSentenceResult>();
        foreach (var sentence in Sentences)
        {
            var brief = Brief(sentence);
            var reply = await ask(brief.SystemPrompt, brief.UserPrompt);
            results.Add(new FindSentenceResult(sentence.Text, Describe(brief.ToAnswer(sentence.Expect)), reply is null ? "AI 沒有回應" : Describe(brief.ToAnswer(reply))));
        }
        return results;
    }

    private static string Describe(AiAnswerDto answer)
    {
        var find = answer.Find!;
        var query = find.Query ?? (find.Choices.Count > 0 ? string.Join(" 或 ", find.Choices.Select(c => c.Query)) : "不套用");
        return Uri.UnescapeDataString(query.Replace('+', ' '));
    }

    public static string Report(IReadOnlyList<FindSentenceResult> results)
    {
        var wrong = results.Where(r => !r.Correct).ToList();
        var correct = results.Count - wrong.Count;
        var text = new StringBuilder().AppendLine($"答對 {correct}／{results.Count}（{100.0 * correct / results.Count:0.#}%）");
        if (wrong.Count > 0) text.AppendLine($"答錯 {wrong.Count} 句：");
        foreach (var (result, index) in wrong.Select((r, i) => (r, i)))
            text.AppendLine($"{index + 1}. {result.Text}").AppendLine($"   應為：{result.Expected}").AppendLine($"   得到：{result.Actual}");
        return text.ToString();
    }
}

/// <summary>
/// 對真實模型量測答對率，預設略過。執行方式：
/// <code>
/// LF_FIND_AI_URL=http://模型主機:埠 LF_FIND_AI_MODEL=模型名稱 \
///   dotnet test --filter FindSentenceTests --logger "console;verbosity=detailed"
/// </code>
/// </summary>
internal sealed class FindSentenceModelFactAttribute : FactAttribute
{
    public const string UrlVariable = "LF_FIND_AI_URL";
    public const string ModelVariable = "LF_FIND_AI_MODEL";

    public FindSentenceModelFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(UrlVariable)))
            Skip = $"沒有指定模型位址，略過（設 {UrlVariable} 與 {ModelVariable} 啟用）";
    }
}

public sealed class FindSentenceTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly string _directory = Directory.CreateTempSubdirectory("lf-find-sentences-").FullName;

    public FindSentenceTests(ITestOutputHelper output) => _out = output;

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch (IOException) { /* SQLite 連線池可能仍占用檔案 */ }
    }

    /// <summary>走正式的 WebAiService，與站台問答同一條路徑（逾時、長度上限都相同）</summary>
    private WebAiService Ai(string url, string model)
    {
        var backend = new StorageBackend(new StorageSettings { Type = "Sqlite" }, _directory);
        var settings = new FakeSystemSettingsStore();
        settings.Update(v =>
        {
            v.AiProvider = AiProviders.Local;
            v.AiBaseUrl = url;
            v.AiModel = model;
        });
        return new WebAiService(new AiCacheStore(backend.Blob("ai_cache")), settings,
            new AiUsageStore(backend.Blob("ai_usage")), new AiRequestGate(() => 1));
    }

    [FindSentenceModelFact]
    public async Task 真實模型的答對率()
    {
        var ai = Ai(Environment.GetEnvironmentVariable(FindSentenceModelFactAttribute.UrlVariable)!,
            Environment.GetEnvironmentVariable(FindSentenceModelFactAttribute.ModelVariable) ?? string.Empty);
        _out.WriteLine(FindSentenceSet.Report(await new FindSentenceSet().RunAsync(ai.ChatOnceAsync)));
    }

    [Fact]
    public void 沒有指定模型位址時略過()
    {
        var before = Environment.GetEnvironmentVariable(FindSentenceModelFactAttribute.UrlVariable);
        if (string.IsNullOrWhiteSpace(before)) Assert.Contains("沒有指定模型位址，略過", new FindSentenceModelFactAttribute().Skip);
        else Assert.Null(new FindSentenceModelFactAttribute().Skip);
    }

    [Fact]
    public async Task 假AI答對34句時輸出85百分比並列出6句()
    {
        var set = new FindSentenceSet();
        Assert.Equal(40, set.Sentences.Count);
        var wrongTexts = new[] { 0, 7, 15, 27, 30, 39 }.Select(i => set.Sentences[i].Text).ToList();
        using var server = new FakeAiServer
        {
            Respond = prompt =>
            {
                var sentence = set.Sentences.Single(s => prompt.User.Contains($"\n{s.Text}"));
                // 答錯的六句：五句回了別的條件，一句（原本不該套用的）回成有條件
                return wrongTexts.Contains(sentence.Text) ? "{\"dates\":\"day_before_yesterday\"}" : sentence.Expect;
            }
        };

        var results = await set.RunAsync(Ai(server.BaseUrl, "test-model").ChatOnceAsync);
        var report = FindSentenceSet.Report(results);
        _out.WriteLine(report);

        Assert.Equal(40, server.Requests);
        Assert.StartsWith("答對 34／40（85%）", report);
        Assert.Contains("答錯 6 句：", report);
        Assert.Equal(wrongTexts, results.Where(r => !r.Correct).Select(r => r.Text));
        Assert.All(wrongTexts, text => Assert.Contains($". {text}", report));
    }

    /// <summary>標準答案本身要站得住：代碼都在清單上、名稱都比對得到，改檔案時寫錯會在這裡紅</summary>
    [Fact]
    public void 標準答案都通過檢查()
    {
        var set = new FindSentenceSet();
        Assert.Equal(set.Sentences.Count, set.Sentences.Select(s => s.Text).Distinct().Count());
        foreach (var sentence in set.Sentences)
        {
            var find = set.Brief(sentence).ToAnswer(sentence.Expect).Find!;
            var refused = sentence.Expect.Contains("understood");
            Assert.True(refused == (find.Query is null), $"{sentence.Text}：{string.Join('、', find.Notes)}");
            Assert.True(refused || !find.Notes.Any(n => n.Contains("略過")), $"{sentence.Text}：{string.Join('、', find.Notes)}");
            Assert.DoesNotContain(FindCatalogs.Records.Examples.Concat(FindCatalogs.Audit(AuditQueryService.ActionNameMap).Examples), e => e.Sentence == sentence.Text);
        }
    }
}
