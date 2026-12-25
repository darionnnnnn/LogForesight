using System.Xml.Linq;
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

    private static string RepoFile(string name)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, name);
    }

    [Fact]
    public void 佔位檔維持未展開且標了匯出時展開()
    {
        if (!Path.Exists(RepoFile(".git"))) return;

        Assert.Null(Violation(File.ReadAllText(RepoFile("build-revision.txt")), File.ReadAllText(RepoFile(".gitattributes"))));
    }

    /// <summary>
    /// 沒有 .git 的複本放在別的 git 庫底下時，SDK 會往上層找，帶到那個庫的 commit，發行檢查也跟著放行。
    /// 真的發行一次才看得到結果，這裡只守住條件還在。
    /// </summary>
    [Fact]
    public void 這個目錄沒有git時不讓SDK往上層找()
    {
        var off = XDocument.Load(RepoFile("Directory.Build.props")).Descendants("EnableSourceControlManagerQueries").ToList();

        var only = Assert.Single(off);
        Assert.Equal("false", only.Value.Trim());
        Assert.Equal("'$(SourceRevisionId)' == '' and !Exists('$(MSBuildThisFileDirectory).git')", only.Parent!.Attribute("Condition")!.Value);
    }

    [Fact]
    public void 反例_展開後的內容與缺少屬性都抓得到()
    {
        Assert.NotNull(Violation("46940b48c0f2a1d3e5b7a9c1d3e5f7a9b1c3d5e7\n", "build-revision.txt export-subst\n"));
        Assert.NotNull(Violation(Placeholder + "\n", "* text=auto\n"));
    }
}
