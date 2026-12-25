using System.DirectoryServices.AccountManagement;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using LogForesight.Core.Models;
using NLog;

namespace LogForesight.Core.Service;

/// <summary>單筆權限異動的明細（異動前/後對照），供人工逐項判斷是否為正常/授權的異動</summary>
internal class PermissionChangeDetail
{
    public string Target { get; init; } = string.Empty;      // 資料夾路徑或群組名稱
    public string ChangeType { get; init; } = string.Empty;  // 成員新增/成員移除/擁有者變更/權限新增/權限移除/無法存取
    public string Before { get; init; } = string.Empty;
    public string After { get; init; } = string.Empty;
    public string Category { get; init; } = PermissionCategory.Other;
    public bool IsPrivilegedTarget { get; init; }
    public string? InitiatorAccount { get; init; }
    public string? TargetAccount { get; init; }
}

/// <summary>權限檢查結果：告警行（自動檢查用）＋異動明細（人工確認用），兩者一一對應</summary>
internal class PermissionCheckResult
{
    public List<string> Alerts { get; } = new();
    public List<PermissionChangeDetail> Details { get; } = new();

    /// <summary>非 Windows 平台未執行檢查（Alerts／Details 皆空）；呼叫端據此輸出一行說明。</summary>
    public bool PlatformUnsupported { get; init; }

    public void Add(string alert, PermissionChangeDetail detail)
    {
        Alerts.Add(alert);
        Details.Add(detail);
    }
}

/// <summary>
/// 權限/角色異動監控：直接讀取本機 Administrators 群組成員與指定資料夾的 ACL，
/// 與上次執行時存下的快照比對，任何新增或移除都告警（不判斷好壞，一律回報讓人工確認）。
/// 刻意不依賴 Windows Security 稽核記錄——稽核政策若沒配置好、或執行站台的帳號不在
/// 「Event Log Readers」群組，Security log 就讀不到對應事件；直接讀 ACL/群組成員
/// 不需要額外的稽核原則設定，是更可靠的最後一道防線。
/// 與 Security log 事件規則（KnownIssueCatalog 的 4670/4907/4717 等）互為備援：
/// 有 Security log 權限時兩者都會觸發，形成雙重確認。
/// </summary>
internal class PermissionMonitorService
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    private readonly PermissionSnapshotStore _snapshotStore;
    private readonly List<string> _watchedFolders;
    private readonly Func<bool> _isWindows;

    /// <summary>非 Windows 平台權限監控不適用時的固定說明。</summary>
    public const string UnsupportedPlatformMessage = "此平台不支援本機權限監控";

    /// <param name="isWindows">平台判定；預設 <see cref="OperatingSystem.IsWindows"/>，可注入以便在 Windows 上測非 Windows 分支。</param>
    public PermissionMonitorService(PermissionSettings settings, PermissionSnapshotStore snapshotStore, Func<bool>? isWindows = null)
    {
        _snapshotStore = snapshotStore;
        _isWindows = isWindows ?? OperatingSystem.IsWindows;

        // 執行檔自身目錄一律監控（防止程式本身被竄改），加上使用者在 appsettings.json 額外指定的資料夾
        var folders = new List<string> { AppContext.BaseDirectory.TrimEnd('\\') };
        folders.AddRange(settings.WatchedFolders
            .Select(Environment.ExpandEnvironmentVariables)
            .Select(f => f.TrimEnd('\\')));
        _watchedFolders = folders.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public IReadOnlyList<string> WatchedFolders => _watchedFolders;

    /// <summary>比對權限快照，回傳異動告警與逐項明細（皆空＝無異動或首次執行建立基準）</summary>
    public PermissionCheckResult Check()
    {
        // 注入的委派分析器看不懂，故同時以 OperatingSystem.IsWindows() 讓 CA1416 通過。
        if (!_isWindows() || !OperatingSystem.IsWindows())
        {
            return new PermissionCheckResult { PlatformUnsupported = true };
        }

        return CheckWindows();
    }

    [SupportedOSPlatform("windows")]
    private PermissionCheckResult CheckWindows()
    {
        Log.Info("開始權限檢查：監控 {FolderCount} 個資料夾", _watchedFolders.Count);
        var current = Capture();
        var result = new PermissionCheckResult();

        var previous = _snapshotStore.Load();
        if (previous == null)
        {
            Log.Info("尚無權限基準快照，建立基準");
            _snapshotStore.Save(current);
            return result;
        }

        // Administrators 成員異動：兩次都讀取成功才比對，避免單次讀取失敗被誤判成「全部成員被移除」
        if (current.AdministratorsMembers != null && previous.AdministratorsMembers != null)
        {
            var (added, removed) = CompareAdministrators(previous, current);

            foreach (var member in added)
            {
                result.Add($"【提權】本機 Administrators 群組新增成員：{member}",
                    new PermissionChangeDetail
                    {
                        Target = "本機 Administrators 群組",
                        ChangeType = "成員新增",
                        Before = "（不在群組中）",
                        After = member,
                        Category = PermissionCategory.Resolve("成員新增"),
                        IsPrivilegedTarget = PermissionCategory.IsPrivilegedTarget("本機 Administrators 群組", "成員新增"),
                        InitiatorAccount = null,
                        TargetAccount = member
                    });
            }
            foreach (var member in removed)
            {
                result.Add($"【權限變更】本機 Administrators 群組移除成員：{member}（可能為正常調整，也可能是入侵者提權得手後清除紀錄）",
                    new PermissionChangeDetail
                    {
                        Target = "本機 Administrators 群組",
                        ChangeType = "成員移除",
                        Before = member,
                        After = "（已移出群組）",
                        Category = PermissionCategory.Resolve("成員移除"),
                        IsPrivilegedTarget = PermissionCategory.IsPrivilegedTarget("本機 Administrators 群組", "成員移除"),
                        InitiatorAccount = null,
                        TargetAccount = member
                    });
            }
        }
        else if (current.AdministratorsMembers == null)
        {
            Log.Warn("本次無法讀取 Administrators 群組成員，跳過該項比對（不影響資料夾 ACL 檢查）。");
        }

        // 各監控資料夾的 ACL 異動：不判斷合理性，一律列出讓人工確認
        foreach (var path in _watchedFolders)
        {
            if (!previous.Folders.TryGetValue(path, out var before) || !current.Folders.TryGetValue(path, out var after))
            {
                continue; // 監控清單自上次執行後變動（新增/移除路徑），無基準可比對
            }

            if (before.Accessible && !after.Accessible)
            {
                result.Add($"【異常】資料夾變成無法存取：{path}（可能已被刪除，或權限被鎖死以阻擋存取／掩蓋內容）",
                    new PermissionChangeDetail
                    {
                        Target = path,
                        ChangeType = "無法存取",
                        Before = "可正常存取",
                        After = "無法存取（可能已刪除或權限被鎖死）",
                        Category = PermissionCategory.Resolve("無法存取"),
                        IsPrivilegedTarget = PermissionCategory.IsPrivilegedTarget(path, "無法存取"),
                        InitiatorAccount = null,
                        TargetAccount = null
                    });
                continue;
            }
            if (!before.Accessible && after.Accessible)
            {
                result.Add($"【狀態變更】資料夾恢復可存取：{path}",
                    new PermissionChangeDetail
                    {
                        Target = path,
                        ChangeType = "恢復可存取",
                        Before = "無法存取",
                        After = "可正常存取",
                        Category = PermissionCategory.Resolve("恢復可存取"),
                        IsPrivilegedTarget = PermissionCategory.IsPrivilegedTarget(path, "恢復可存取"),
                        InitiatorAccount = null,
                        TargetAccount = null
                    });
            }
            if (!before.Accessible || !after.Accessible)
            {
                continue; // 至少一次讀取失敗，ACL 內容無法比對
            }

            if (!string.Equals(before.Owner, after.Owner, StringComparison.OrdinalIgnoreCase))
            {
                result.Add($"【擁有者變更】{path} 的擁有者由「{before.Owner}」變更為「{after.Owner}」",
                    new PermissionChangeDetail
                    {
                        Target = path,
                        ChangeType = "擁有者變更",
                        Before = before.Owner ?? "（未知）",
                        After = after.Owner ?? "（未知）",
                        Category = PermissionCategory.Resolve("擁有者變更"),
                        IsPrivilegedTarget = PermissionCategory.IsPrivilegedTarget(path, "擁有者變更"),
                        InitiatorAccount = null,
                        TargetAccount = null
                    });
            }

            foreach (var rule in after.Rules.Except(before.Rules))
            {
                result.Add($"【權限新增】{path}：{rule}",
                    new PermissionChangeDetail
                    {
                        Target = path,
                        ChangeType = "權限新增（ACL 規則）",
                        Before = "（無此規則）",
                        After = rule,
                        Category = PermissionCategory.Resolve("權限新增（ACL 規則）"),
                        IsPrivilegedTarget = PermissionCategory.IsPrivilegedTarget(path, "權限新增（ACL 規則）"),
                        InitiatorAccount = null,
                        TargetAccount = null
                    });
            }
            foreach (var rule in before.Rules.Except(after.Rules))
            {
                result.Add($"【權限移除】{path}：{rule}",
                    new PermissionChangeDetail
                    {
                        Target = path,
                        ChangeType = "權限移除（ACL 規則）",
                        Before = rule,
                        After = "（已移除）",
                        Category = PermissionCategory.Resolve("權限移除（ACL 規則）"),
                        IsPrivilegedTarget = PermissionCategory.IsPrivilegedTarget(path, "權限移除（ACL 規則）"),
                        InitiatorAccount = null,
                        TargetAccount = null
                    });
            }
        }

        _snapshotStore.Save(BaselineToSave(previous, current));

        if (result.Alerts.Count > 0)
        {
            // 告警本身就是程式產生的短結構化字串（不是原始 ACL 傾印），數量也天然有限，完整記錄沒問題
            Log.Warn("權限檢查發現 {Count} 項異動：{Alerts}", result.Alerts.Count, string.Join(" | ", result.Alerts));
        }
        else
        {
            Log.Info("權限檢查完成，未發現異動");
        }

        return result;
    }

    [SupportedOSPlatform("windows")]
    private PermissionSnapshot Capture()
    {
        var folders = new Dictionary<string, FolderAclSnapshot>();
        foreach (var path in _watchedFolders)
        {
            folders[path] = CaptureFolder(path);
        }

        var members = CaptureAdministratorsMembers();
        return new PermissionSnapshot
        {
            CapturedAt = DateTime.Now,
            AdministratorsMembers = members?.Select(m => m.Name).ToList(),
            AdministratorsMemberSids = members?.Where(m => m.Sid != null)
                .GroupBy(m => m.Sid!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Name, StringComparer.OrdinalIgnoreCase),
            Folders = folders
        };
    }

    [SupportedOSPlatform("windows")]
    private static FolderAclSnapshot CaptureFolder(string path)
    {
        try
        {
            if (!Directory.Exists(path))
            {
                return new FolderAclSnapshot { Accessible = false };
            }

            var security = new DirectoryInfo(path).GetAccessControl();
            var owner = security.GetOwner(typeof(NTAccount))?.Value;
            var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(NTAccount))
                .Cast<FileSystemAccessRule>()
                .Select(r => $"{r.IdentityReference.Value}｜{r.AccessControlType}｜{r.FileSystemRights}｜{(r.IsInherited ? "繼承" : "明確設定")}")
                .OrderBy(s => s, StringComparer.Ordinal)
                .ToList();

            return new FolderAclSnapshot { Accessible = true, Owner = owner, Rules = rules };
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "無法讀取資料夾權限：{Path}", path);
            return new FolderAclSnapshot { Accessible = false };
        }
    }

    /// <summary>回傳 null 代表讀取失敗（而非群組真的沒有成員），呼叫端須區分避免誤判</summary>
    [SupportedOSPlatform("windows")]
    private static List<(string Name, string? Sid)>? CaptureAdministratorsMembers()
    {
        try
        {
            using var context = new PrincipalContext(ContextType.Machine);
            using var group = GroupPrincipal.FindByIdentity(context, "Administrators");
            if (group == null)
            {
                return null;
            }

            return group.GetMembers(recursive: false)
                .Select(m => (Name: QualifiedName(m), Sid: m.Sid?.Value))
                .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "無法讀取本機 Administrators 群組成員");
            return null;
        }
    }


    /// <summary>成員的顯示名稱帶上來源（網域或本機），同名帳號在告警裡分得出來</summary>
    [SupportedOSPlatform("windows")]
    private static string QualifiedName(Principal member)
    {
        var name = member.SamAccountName ?? member.Name ?? member.Sid?.Value ?? "(未知帳號)";
        var source = member.Context?.Name;
        return string.IsNullOrEmpty(source) ? name : $"{source}\\{name}";
    }

    /// <summary>
    /// 新增與移除的成員（顯示名稱）。兩份快照都有 SID 時以 SID 比對；舊版快照沒有 SID 時以名稱過渡比對
    /// （否則升級後第一次比對會把全部成員報成新增與移除）。
    /// </summary>
    internal static (List<string> Added, List<string> Removed) CompareAdministrators(PermissionSnapshot previous, PermissionSnapshot current)
    {
        if (previous.AdministratorsMemberSids is { } before && current.AdministratorsMemberSids is { } after)
        {
            var added = after.Where(kv => !before.ContainsKey(kv.Key)).Select(kv => kv.Value).ToList();
            var removed = before.Where(kv => !after.ContainsKey(kv.Key)).Select(kv => kv.Value).ToList();
            return (added, removed);
        }
        // 舊版快照存的是裸名（admin），新版顯示名稱帶來源（HOST\admin）：過渡比對兩邊都取最後一段
        static string Bare(string name) => name[(name.LastIndexOf('\\') + 1)..];
        var previousNames = (previous.AdministratorsMembers ?? new List<string>()).ToList();
        var currentNames = (current.AdministratorsMembers ?? new List<string>()).ToList();
        var previousBare = previousNames.Select(Bare).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var currentBare = currentNames.Select(Bare).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (currentNames.Where(n => !previousBare.Contains(Bare(n))).ToList(),
                previousNames.Where(n => !currentBare.Contains(Bare(n))).ToList());
    }

    /// <summary>
    /// 要存成下次基準的快照：Administrators 這一輪讀取失敗時沿用上一份成功的成員資料。
    /// 直接存的話 null 會變成基準，下次比對被跳過、再下一次才重建基準——失敗期間新增的提權帳號就混進基準、永遠不告警。
    /// </summary>
    internal static PermissionSnapshot BaselineToSave(PermissionSnapshot previous, PermissionSnapshot current)
    {
        if (current.AdministratorsMembers != null) return current;
        return new PermissionSnapshot
        {
            CapturedAt = current.CapturedAt,
            AdministratorsMembers = previous.AdministratorsMembers,
            AdministratorsMemberSids = previous.AdministratorsMemberSids,
            Folders = current.Folders
        };
    }
}
