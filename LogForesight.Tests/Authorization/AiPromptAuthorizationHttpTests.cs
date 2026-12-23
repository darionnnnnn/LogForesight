using System.Net;
using System.Text.Json;
using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Web.Auth;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LogForesight.Tests.Authorization;

/// <summary>
/// 「問這頁」實際送給 AI 的提示：真 JWT＋真路由＋真可見範圍，AI 換成會記下提示的替身。
/// 讀取與寫入矩陣只看得到回應，提示裡多帶了什麼要在這裡看。
/// </summary>
[Collection(AuthorizationHttpCollection.Name)]
public sealed class AiPromptAuthorizationHttpTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string From = AuthorizationHttpFixture.Day.AddDays(-6).ToString("yyyy-MM-dd");
    private static readonly string Period = $"from={From}&to={AuthorizationHttpFixture.DayText}";

    private readonly AuthorizationHttpFixture _fx;
    private readonly FakeAiServer _ai = new("**第一種回答**");
    private readonly string _savedAiBaseUrl;

    public AiPromptAuthorizationHttpTests(AuthorizationHttpFixture fx)
    {
        _fx = fx;
        var settings = fx.Services.GetRequiredService<ISystemSettingsStore>();
        _savedAiBaseUrl = settings.Get().AiBaseUrl;
        settings.Update(s => s.AiBaseUrl = _ai.BaseUrl);
    }

    public void Dispose()
    {
        _fx.Services.GetRequiredService<ISystemSettingsStore>().Update(s => s.AiBaseUrl = _savedAiBaseUrl);
        _ai.Dispose();
    }

    /// <summary>每一頁的條件字串，形狀同前端送的（問題查詢依問題檢視一定帶 view=issue）</summary>
    public static readonly (string Page, string Query)[] Questions =
    {
        ("dashboard", "days=7"),
        ("reports", $"{Period}&handlingScope=all&compare=previous"),
        ("reports", $"view=effectiveness&{Period}"),
        ("reports", $"view=category&{Period}"),
        ("records", $"view=issue&{Period}")
    };

    private async Task<(HttpStatusCode Status, string Body)> SendAsync(IdentityFx identity, string page, string query)
    {
        // 其他案例的題目可能還在背景跑，且會因 AI 連不上而開啟全站冷卻
        Assert.True(SpinWait.SpinUntil(() => _fx.Services.GetRequiredService<AiQuestionQueue>().ActiveCount == 0, TimeSpan.FromSeconds(30)), "前一題沒有結束");
        _fx.Services.GetRequiredService<IAiRequestGate>().ReportSuccess();
        var (status, body, _) = await _fx.SendAsync(identity, HttpMethod.Post, "/api/ai/questions", new
        {
            mode = "page", page, query, messages = new[] { new { role = "user", content = "目前狀況如何？" } }
        });
        return (status, body);
    }

    private async Task<(string Prompt, AiAnswerDto Answer)> AskAsync(IdentityFx identity, string page, string query)
    {
        var before = _ai.Requests;
        var (status, body) = await SendAsync(identity, page, query);
        Assert.True(status == HttpStatusCode.OK, $"{identity.Name} 問 {page}?{query} 回 {(int)status}：{body}");
        var question = Data<AiQuestionDto>(body);
        for (var i = 0; question.State is AiQuestionStates.Queued or AiQuestionStates.Running && i < 300; i++)
        {
            await Task.Delay(50);
            question = Data<AiQuestionDto>((await _fx.GetAsync(identity, $"/api/ai/questions/{question.Id}")).Body);
        }
        Assert.True(question.State == AiQuestionStates.Done, $"{question.State}：{question.Message}");
        Assert.Equal(before + 1, _ai.Requests);
        var prompt = _ai.Prompts[^1];
        return (prompt.System + "\n" + prompt.User, question.Answer!);
    }

    private static T Data<T>(string body) =>
        JsonDocument.Parse(body).RootElement.GetProperty("data").Deserialize<T>(Json)!;

    private static string BasisValue(AiAnswerDto answer, string label) => answer.Basis.Single(b => b.Label == label).Value;

    private async Task<T> ApiAsync<T>(IdentityFx identity, string url)
    {
        var (status, body) = await _fx.GetAsync(identity, url);
        Assert.Equal(HttpStatusCode.OK, status);
        return Data<T>(body);
    }

    // ── 可見範圍 ──────────────────────────────────────────────────────

    public static IEnumerable<object[]> QuestionCases => Questions.Select(q => new object[] { q.Page, q.Query });

    [Theory]
    [MemberData(nameof(QuestionCases))]
    public async Task 受限者的提示與依據沒有未授權主機的任何資料_自己的主機有(string page, string query)
    {
        var (prompt, answer) = await AskAsync(_fx.NewPeerOf(_fx.A), page, query);

        foreach (var n in new[] { 2, 3, 4 })
            Assert.False(Sentinels.ContainsAny(prompt + JsonSerializer.Serialize(answer), n), $"提示出現主機 {n} 的資料");
        // 問題類型頁籤只有彙總數字、沒有主機或問題名稱：改比「只算自己那一台的兩個問題」
        if (query.StartsWith("view=category")) Assert.Equal("2 個問題日", answer.Basis.Single(b => b.Label.EndsWith("合計")).Value);
        else Assert.True(Sentinels.ContainsAny(prompt, 1), "提示沒有自己主機的資料，比對不出外洩");
    }

    [Fact]
    public async Task 每日分析的提示只有自己的主機()
    {
        var (prompt, _) = await AskAsync(_fx.NewPeerOf(_fx.A), "record-detail", $"hostId={_fx.Host(1).Id}&date={AuthorizationHttpFixture.DayText}");

        Assert.True(Sentinels.Contains(prompt, 1, SentinelKind.Host));
        foreach (var n in new[] { 2, 3, 4 }) Assert.False(Sentinels.ContainsAny(prompt, n), $"主機 {n}");
    }

    [Fact]
    public async Task 今日焦點的提示沒有未授權主機()
    {
        async Task<string> PromptOf(IdentityFx identity)
        {
            _fx.Services.GetRequiredService<IAiRequestGate>().ReportSuccess();
            var before = _ai.Prompts.Count;
            Assert.Equal(HttpStatusCode.OK, (await _fx.GetAsync(identity, "/api/ai/today-focus?days=7")).Status);
            return string.Join("\n", _ai.Prompts.Skip(before).Select(p => p.System + "\n" + p.User));
        }

        Assert.True(Sentinels.ContainsAny(await PromptOf(_fx.NewPeerOf(_fx.Admin)), 2), "管理者的提示沒有主機資料，比對不出外洩");
        var limited = await PromptOf(_fx.NewPeerOf(_fx.A));
        foreach (var n in new[] { 2, 3, 4 }) Assert.False(Sentinels.ContainsAny(limited, n), $"提示出現主機 {n} 的資料");
    }

    [Fact]
    public async Task 交辦單的提示只有單上的主機_不是處理人就拒絕()
    {
        var (prompt, _) = await AskAsync(_fx.C, "work-order-detail", $"id={_fx.WorkOrderC.Id}");
        Assert.True(Sentinels.ContainsAny(prompt, 3), "提示沒有單上主機的資料，比對不出外洩");
        foreach (var n in new[] { 1, 2, 4 }) Assert.False(Sentinels.ContainsAny(prompt, n), $"主機 {n}");

        var before = _ai.Requests;
        var (status, _) = await SendAsync(_fx.NewPeerOf(_fx.A), "work-order-detail", $"id={_fx.WorkOrderC.Id}");
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Equal(before, _ai.Requests);
    }

    [Fact]
    public async Task 案件授與者的提示只可能出現被交辦的問題()
    {
        foreach (var (page, query) in Questions)
        {
            var (prompt, _) = await AskAsync(_fx.C, page, query);
            foreach (var n in new[] { 1, 2, 4 }) Assert.False(Sentinels.ContainsAny(prompt, n), $"{page}?{query} 出現主機 {n}");
            foreach (var kind in ReadMatrix.CaseForbidden) Assert.False(Sentinels.Contains(prompt, 3, kind), $"{page}?{query} 出現主機 3 的 {kind}");
        }
    }

    [Fact]
    public async Task 管理者的提示有三台啟用主機_沒有停用主機()
    {
        var admin = _fx.NewPeerOf(_fx.Admin);
        foreach (var (page, query) in Questions.Where(q => !q.Query.StartsWith("view=category")))
        {
            var (prompt, _) = await AskAsync(admin, page, query);
            foreach (var n in new[] { 1, 2, 3 }) Assert.True(Sentinels.ContainsAny(prompt, n), $"{page}?{query} 沒有主機 {n}");
            Assert.False(Sentinels.ContainsAny(prompt, 4), $"{page}?{query} 出現停用主機");
        }
    }

    // ── 能力 ──────────────────────────────────────────────────────────

    [Fact]
    public async Task 儀表板_依能力才有的數字_沒有能力的人提示裡看不到()
    {
        string[] byCapability = { "待派工問題", "需要你處理", "權限異動待確認", "24 小時登入失敗" };
        var admin = _fx.NewPeerOf(_fx.Admin);

        var (adminPrompt, adminAnswer) = await AskAsync(admin, "dashboard", "days=7");
        foreach (var label in byCapability) Assert.Contains(label, adminPrompt);
        var api = await ApiAsync<DashboardDto>(admin, "/api/dashboard/summary?days=7");
        Assert.True(api.PendingPermissionChanges > 0);
        Assert.Equal(api.PendingPermissionChanges.ToString("N0"), BasisValue(adminAnswer, "權限異動待確認"));

        // 主管看得到全部主機、共用同一份儀表板主體，但四項都沒有對應的能力
        var manager = _fx.NewAccountWithRole(UserRole.Manager);
        var (prompt, answer) = await AskAsync(manager, "dashboard", "days=7");
        Assert.Equal(BasisValue(adminAnswer, "高風險日"), BasisValue(answer, "高風險日"));
        foreach (var label in byCapability)
        {
            Assert.DoesNotContain(label, prompt);
            Assert.DoesNotContain(answer.Basis, b => b.Label.Contains(label));
        }

        // 一般使用者只有權限異動，數字只算自己的主機
        var (userPrompt, userAnswer) = await AskAsync(_fx.NewPeerOf(_fx.A), "dashboard", "days=7");
        Assert.True(int.Parse(BasisValue(userAnswer, "權限異動待確認")) < api.PendingPermissionChanges);
        foreach (var label in byCapability.Where(l => l != "權限異動待確認")) Assert.DoesNotContain(label, userPrompt);
    }

    [Fact]
    public async Task 處理成效_沒有指派能力的人不給待派數字_只給合計()
    {
        var query = $"view=effectiveness&{Period}";
        var (limited, _) = await AskAsync(_fx.NewPeerOf(_fx.A), "reports", query);
        Assert.Contains("待派與不需處理合計的主機日：", limited);
        Assert.DoesNotContain("待派的主機日：", limited);

        var (admin, _) = await AskAsync(_fx.NewPeerOf(_fx.Admin), "reports", query);
        Assert.Contains("待派的主機日：", admin);
    }

    // ── 數字與依據 ────────────────────────────────────────────────────

    [Fact]
    public async Task 提示的數字與同條件的頁面API相同()
    {
        var user = _fx.NewPeerOf(_fx.Admin);

        var dashboard = await ApiAsync<DashboardDto>(user, "/api/dashboard/summary?days=7");
        var (prompt, answer) = await AskAsync(user, "dashboard", "days=7");
        Assert.True(dashboard.HighRiskDays > 0);
        Assert.Equal(dashboard.HighRiskDays.ToString("N0"), BasisValue(answer, "高風險日"));
        Assert.Contains($"高風險日：{dashboard.HighRiskDays:N0}", prompt);
        Assert.Equal(dashboard.IssueTodo.OpenIssueCount.ToString("N0"), BasisValue(answer, "未處理問題"));
        Assert.Equal(dashboard.TotalHosts.ToString("N0"), BasisValue(answer, "監控主機數"));

        var report = await ApiAsync<ReportSummaryDto>(user, $"/api/reports/summary?{Period}&handlingScope=all&compare=previous");
        (prompt, answer) = await AskAsync(user, "reports", Questions[1].Query);
        Assert.Equal(report.Kpi.HighRiskDays.ToString("N0"), BasisValue(answer, "高風險日"));
        Assert.Equal(report.Kpi.AffectedHosts.ToString("N0"), BasisValue(answer, "受影響主機"));
        Assert.Contains($"受影響主機：{report.Kpi.AffectedHosts:N0}", prompt);
        Assert.Contains($"共 {report.RankedIssueCount:N0} 筆", BasisValue(answer, "問題排行（分數高的在前）"));

        var list = await ApiAsync<IssueSearchResultDto>(user, $"/api/records/by-issue?{Period}");
        (prompt, answer) = await AskAsync(user, "records", Questions[4].Query);
        Assert.True(list.Total > 0);
        Assert.Equal(list.Total.ToString("N0"), BasisValue(answer, "符合條件的問題"));
        Assert.Contains($"符合條件的問題：{list.Total:N0}", prompt);
        Assert.Equal(list.DistinctHostCount.ToString("N0"), BasisValue(answer, "受影響主機（不重複）"));
    }

    [Fact]
    public async Task 依據的每一項都在提示裡_AI換說法清單不變()
    {
        // 五種問法各問兩次共十題，分兩個帳號，不碰每人每分鐘的上限
        var (first, second) = (_fx.NewPeerOf(_fx.Admin), _fx.NewPeerOf(_fx.Admin));
        foreach (var (page, query) in Questions)
        {
            _ai.Content = "第一種說法";
            var (prompt, a) = await AskAsync(first, page, query);
            Assert.NotEmpty(a.Basis);
            foreach (var item in a.Basis) Assert.Contains($"{item.Label}：{item.Value}", prompt);

            _ai.Content = "第二種說法，提到不存在的 98765 個";
            var (_, b) = await AskAsync(second, page, query);
            Assert.Equal("第二種說法，提到不存在的 98765 個", b.Text);
            Assert.Equal(a.Basis.Select(i => (i.Label, i.Value)), b.Basis.Select(i => (i.Label, i.Value)));
        }
    }

    // ── 不合法的條件 ──────────────────────────────────────────────────

    /// <summary>三個入口併成 /api/ai/questions 之後，舊網址要真的不存在，不是換個地方還留著</summary>
    [Theory]
    [InlineData("POST", "/api/ai/chat")]
    [InlineData("POST", "/api/help/ask")]
    [InlineData("GET", "/api/help/ask-available")]
    public async Task 舊的問答端點_404(string method, string path)
    {
        var (status, _, _) = await _fx.SendAsync(_fx.Admin, new HttpMethod(method), path, method == "GET" ? null : new { question = "x" });
        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    [Fact]
    public async Task 不合法的條件_400且沒有問AI()
    {
        (string Page, string Query, string Message)[] cases =
        {
            ("records", $"{Period}", "只有依問題可以問"),
            ("records", $"view=issue&from=昨天", ""),
            ("reports", $"view=wall&{Period}", "沒有這個報表頁籤"),
            ("reports", $"from={AuthorizationHttpFixture.DayText}&to={From}", ""),
            ("dashboard", "days=abc", "abc")
        };
        var user = _fx.NewPeerOf(_fx.Admin);
        foreach (var (page, query, message) in cases)
        {
            var (status, body) = await SendAsync(user, page, query);
            Assert.True(status == HttpStatusCode.BadRequest, $"{page}?{query} 回 {(int)status}");
            Assert.Contains(message, JsonDocument.Parse(body).RootElement.GetProperty("error").GetProperty("message").GetString());
        }
        Assert.Equal(0, _ai.Requests);
    }
}
