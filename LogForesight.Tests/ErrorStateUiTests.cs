using Xunit;

namespace LogForesight.Tests;

public class ErrorStateUiTests
{
    private static string Read(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!.FullName, relative));
    }

    [Fact]
    public void 載入失敗與空狀態不同且有原位置重試()
    {
        var ui = Read("LogForesight.Web/wwwroot/js/core/ui.js");
        Assert.Contains("export function renderError(container", ui);
        Assert.Contains("el.className = 'lf-error'", ui);
        Assert.Contains("el.setAttribute('role', 'alert')", ui);
        Assert.Contains("button.addEventListener('click', () => onRetry())", ui);

        var records = Read("LogForesight.Web/wwwroot/js/pages/records.js");
        Assert.Contains("onRetry: () => renderIssueOccurrences(cell, group, page, filterQuery)", records);
        Assert.DoesNotContain("renderEmpty(wrap, { title: '載入受影響主機失敗'", records);

        var runs = Read("LogForesight.Web/wwwroot/js/pages/runs.js");
        Assert.Contains("renderError(listEl, { message: '載入當日明細失敗', onRetry: () => loadDayPage() })", runs);
        Assert.Contains("onRetry: () => showDetail(runId, body)", runs);
        Assert.Contains("if (!retryBody) showDetailModal", runs);
        Assert.DoesNotContain("renderEmpty(body, { title: '載入執行詳情失敗'", runs);

        var settings = Read("LogForesight.Web/wwwroot/js/pages/settings.js");
        Assert.Contains("onRetry: () => loadHealthTab({ refresh: true })", settings);
        Assert.Contains("onRetry: loadSetupGuideHealth", settings);
        Assert.Contains("onRetry: loadLoginThrottle", settings);
        Assert.DoesNotContain("renderEmpty(host, { title: '無法載入", settings);
    }

    [Fact]
    public void 無權限仍保留返回交辦和改派提示()
    {
        var detail = Read("LogForesight.Web/wwwroot/js/pages/work-order-detail.js");
        Assert.Contains("renderError(headerContainer, { message: error.message", detail);
        Assert.Contains("回到我的交辦", detail);
        Assert.Contains("可能已改派給其他人", detail);
    }

    [Fact]
    public void 頁面載入入口包guardLoad_users_rules_prtg_guard_prtg_value_readiness()
    {
        foreach (var page in new[] { "users.js", "rules.js", "prtg-value-readiness.js" })
        {
            var js = Read("LogForesight.Web/wwwroot/js/pages/" + page);
            Assert.Contains("guardLoad(", js);
        }
    }

    /// <summary>找不到或無權限時整頁只留一塊說明：詳情頁把整頁容器交給 guardLoad，主要請求不各自跳提示。</summary>
    [Fact]
    public void 詳情頁找不到資料時整頁交給guardLoad()
    {
        foreach (var (page, root, call) in new[]
                 {
                     ("host-detail.js", "getElementById('host-detail')", "api.get(`/api/host-detail/${hostId}?days=${currentDays}`, { silent: true })"),
                     ("record-detail.js", "getElementById('record-detail')", "api.get(`/api/records/${hostId}/${date}`, { silent: true })"),
                     ("user-detail.js", "getElementById('user-detail')", "api.get(`/api/admin/users/${userId}/detail`, { silent: true })"),
                     ("work-order-detail.js", "page: rootEl", "api.get(`/api/work-orders/${workOrderId}`, { silent: true })")
                 })
        {
            var js = Read("LogForesight.Web/wwwroot/js/pages/" + page);
            Assert.Contains(root, js);
            Assert.Contains("page:", js);
            Assert.Contains(call, js);
        }
    }
}

