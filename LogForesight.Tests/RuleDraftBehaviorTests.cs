using Xunit;

namespace LogForesight.Tests;

/// <summary>規則編輯視窗的「AI 草擬說明」（pages/rule-draft.js），由 JsBehavior/rule-draft.behavior.mjs 逐案執行。</summary>
public sealed class RuleDraftBehaviorTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        Assert.True(dir != null, "找不到 LogForesight.sln，無法定位專案根目錄");
        return dir!.FullName;
    }

    [NodeTheory]
    [InlineData("AI未設定時按鈕不出現")]
    [InlineData("AI可用時顯示按鈕與外部服務提示")]
    [InlineData("空欄直接填入且清單一行一項")]
    [InlineData("草稿填入後按Esc會詢問")]
    [InlineData("已有內容沒確認前不變_覆蓋後才換")]
    [InlineData("保留原內容")]
    [InlineData("確認前自己改過的欄位不被覆蓋")]
    [InlineData("AI全部沒把握時照實說")]
    [InlineData("覆蓋後按Esc會詢問")]
    [InlineData("只回兩欄時另兩欄有提示")]
    [InlineData("關閉後晚到的回覆不填入")]
    [InlineData("換一條規則後晚到的回覆不填入")]
    [InlineData("放棄後回覆不填入")]
    [InlineData("重開不殘留提示")]
    [InlineData("失敗就地說明且表單不變")]
    public void AI草擬說明行為(string caseName)
    {
        var scriptDir = Path.Combine(FindRepoRoot(), "LogForesight.Tests", "JsBehavior");
        var script = Path.Combine(scriptDir, "rule-draft.behavior.mjs");
        Assert.True(File.Exists(script), $"找不到行為測試腳本: {script}");
        var r = NodeRuntime.RunOrFail(new[] { script, caseName }, scriptDir, timeout: TimeSpan.FromSeconds(30), label: caseName);
        Assert.True(r.ExitCode == 0, $"行為案例失敗：{caseName}{Environment.NewLine}{r.Stdout}{r.Stderr}");
        Assert.Contains($"PASS {caseName}", r.Stdout);
    }
}
