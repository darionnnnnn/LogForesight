using System.Net;
using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LogForesight.Tests.Authorization;

/// <summary>「AI 草擬說明」走真 JWT＋真路由：沒有 Maintain 進不去；進得去的那次留下稽核。</summary>
[Collection(AuthorizationHttpCollection.Name)]
public class RuleDraftAuthorizationHttpTests
{
    private readonly AuthorizationHttpFixture _fx;

    public RuleDraftAuthorizationHttpTests(AuthorizationHttpFixture fx) => _fx = fx;

    private static object Body(string ruleId) => new
    {
        ruleId,
        platform = "windows",
        sourcePattern = "disk",
        eventIds = new[] { 7 },
        category = "Storage",
        severity = "High"
    };

    private IReadOnlyList<AuditEntry> Entries(string ruleId) =>
        _fx.Services.GetRequiredService<AuditLogStore>()
            .Query(new AuditQuery { Actions = new List<string> { AuditActions.AiRuleDraft }, TargetId = ruleId })
            .Items;

    [Theory]
    [InlineData("A受限")]
    [InlineData("B負責人")]
    public async Task 沒有Maintain_403且沒有草擬稽核(string identity)
    {
        var ruleId = "custom-authz-draft-denied-" + Guid.NewGuid().ToString("N");

        var (status, _, _) = await _fx.SendAsync(_fx.Identity(identity), HttpMethod.Post, "/api/rules/ai-draft", Body(ruleId));

        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Empty(Entries(ruleId));
    }

    [Fact]
    public async Task 有Maintain_200且稽核一筆含規則與操作者()
    {
        var ruleId = "custom-authz-draft-" + Guid.NewGuid().ToString("N");
        var admin = _fx.Identity("Admin");

        var (status, _, _) = await _fx.SendAsync(admin, HttpMethod.Post, "/api/rules/ai-draft", Body(ruleId));

        Assert.Equal(HttpStatusCode.OK, status);
        var entry = Assert.Single(Entries(ruleId));
        Assert.Equal("rule", entry.TargetKind);
        Assert.Equal(admin.Account, entry.Account);
        Assert.Equal(admin.UserId, entry.UserId);
    }
}
