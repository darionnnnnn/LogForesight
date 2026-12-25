using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 匯出壓縮檔時才展開的佔位檔：版控裡一旦被換成展開後的 commit，之後每一版都會帶著同一個舊識別。
/// 從壓縮檔跑測試（沒有 .git）時它本來就是展開的，不檢查。
/// </summary>
public class BuildRevisionGuardTests
{
    private const string Placeholder = "$Format:%H$";

    private static string? Violation(string content, string attributes) =>
        content.Trim() != Placeholder ? "build-revision.txt 必須是未展開的佔位字串"
        : !attributes.Split('\n').Any(l => l.Trim() == "build-revision.txt export-subst") ? ".gitattributes 缺 build-revision.txt export-subst"
        : null;

    [Fact]
    public void 佔位檔維持未展開且標了匯出時展開()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        if (!Path.Exists(Path.Combine(dir!.FullName, ".git"))) return;

        Assert.Null(Violation(File.ReadAllText(Path.Combine(dir.FullName, "build-revision.txt")),
            File.ReadAllText(Path.Combine(dir.FullName, ".gitattributes"))));
    }

    [Fact]
    public void 反例_展開後的內容與缺少屬性都抓得到()
    {
        Assert.NotNull(Violation("46940b48c0f2a1d3e5b7a9c1d3e5f7a9b1c3d5e7\n", "build-revision.txt export-subst\n"));
        Assert.NotNull(Violation(Placeholder + "\n", "* text=auto\n"));
    }
}
