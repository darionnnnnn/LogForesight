using LogForesight.Web.Models;
using LogForesight.Web.Auth;
using LogForesight.Web.Models.Dto;

namespace LogForesight.Web.Services;

/// <summary>
/// Sentinel 連線設定維護：清單、新增／編輯、啟停、刪除與測試連線。
/// 掃描匯入精靈在「NetIQ 維護」頁的「匯入」分頁（<see cref="NetiqDiscoveryService"/>），不在這個服務。
/// </summary>
public class SentinelAdminService
{
    private static readonly NLog.Logger Log = NLog.LogManager.GetCurrentClassLogger();

    private readonly ISentinelStore _sentinels;
    private readonly IHostStore _hosts;
    private readonly IAuditService _audit;
    private readonly PermissionVersionStamp _permissionVersion;
    private readonly ISystemSettingsStore? _settings;

    public SentinelAdminService(
        ISentinelStore sentinels, IHostStore hosts, IAuditService audit,
        PermissionVersionStamp permissionVersion, ISystemSettingsStore settings)
    {
        _settings = settings;
        _sentinels = sentinels;
        _hosts = hosts;
        _audit = audit;
        _permissionVersion = permissionVersion;
    }

    public List<SentinelDto> GetSentinels()
    {
        var hostCounts = _hosts.GetAll()
            .Where(h => h.Active && h.MergedInto == null && h.SentinelId.HasValue)
            .GroupBy(h => h.SentinelId!.Value)
            .ToDictionary(g => g.Key, g => g.Count());

        return _sentinels.GetAll()
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .Select(s => ToDto(s, hostCounts.GetValueOrDefault(s.SentinelId)))
            .ToList();
    }

    public SentinelDto SaveSentinel(SaveSentinelRequest request)
    {
        var name = request.Name.Trim();
        if (name.Length == 0)
            throw DomainException.Validation("請輸入 Sentinel 名稱。");
        SystemSettingsService.RejectSecretQuery(request.BaseUrl);

        var duplicate = _sentinels.FindByName(name);
        var isNew = request.SentinelId == 0;

        if (duplicate != null && duplicate.SentinelId != request.SentinelId)
            throw DomainException.Conflict($"已有名稱為「{name}」的 Sentinel。");

        Sentinel? existing = isNew ? null : _sentinels.Get(request.SentinelId);
        if (!isNew && existing == null)
            throw DomainException.NotFound("找不到這台 Sentinel。");

        // 先把改名前的名稱存成區域變數——existing 之後可能與 Upsert 內部操作的物件是同一份
        // （測試替身的常見實作方式），Upsert 之後才讀 existing.Name 會讀到已經被蓋掉的新值
        var previousName = existing?.Name;

        // 密碼 write-only：留空＝沿用既有密文（新增時留空＝這台不能主動掃描）
        var passwordEnc = string.IsNullOrEmpty(request.Password)
            ? existing?.PasswordEnc ?? ""
            : CryptoHelper.Encrypt(request.Password);

        // 新增時省略／不合法值＝windows（既有行為零改變）；編輯時省略＝沿用既有值，
        // 不是靜默重置——精靈或既有主機不該因為一次改名之類的編輯就跟著換平台
        var os = WebHost.NormalizeOs(request.Os) ?? existing?.Os ?? WebHost.OsWindows;

        var saved = _sentinels.Upsert(new Sentinel
        {
            SentinelId = request.SentinelId,
            Name = name,
            BaseUrl = request.BaseUrl?.Trim() ?? "",
            Username = request.Username?.Trim() ?? "",
            PasswordEnc = passwordEnc,
            Active = existing?.Active ?? true,
            Os = os,
            // 省略＝沿用既有值（同 Os）：編輯不帶這個欄位不代表要重置它
            UseEsmDirectory = request.UseEsmDirectory ?? existing?.UseEsmDirectory ?? false
        });

        // 密碼可能剛被重新輸入：全部解得開就清掉「部分憑證無法解密」旗標（儲存已成功，失敗只記 Warn）
        CryptoRecovery.Reevaluate(_settings, _sentinels);

        // 改名時同步所有掛在這台 Sentinel 下的主機顯示快照——不然要等下次批次/人工編輯才會更新，
        // 畫面會有一段時間顯示改名前的名稱
        if (previousName != null && !string.Equals(previousName, name, StringComparison.Ordinal))
            SyncHostDisplaySnapshot(saved.SentinelId, name);

        _audit.Record(
            action: isNew ? AuditActions.SentinelCreate : AuditActions.SentinelUpdate,
            summary: isNew
                ? $"新增 Sentinel「{saved.Name}」"
                : $"更新 Sentinel「{saved.Name}」",
            targetKind: "sentinel",
            targetId: saved.SentinelId.ToString(),
            // 密碼欄位絕不進稽核——即使是「有沒有改」這個布林都不留，避免旁敲側擊
            detail: new { saved.Name, BaseUrl = UrlSecrets.Mask(saved.BaseUrl), saved.Username });

        return ToDto(saved, HostCount(saved.SentinelId));
    }

    public void DeleteSentinel(long sentinelId)
    {
        var sentinel = _sentinels.Get(sentinelId) ?? throw DomainException.NotFound("找不到這台 Sentinel。");

        _sentinels.Delete(sentinelId);

        // 刪掉解不開的密文也算恢復
        CryptoRecovery.Reevaluate(_settings, _sentinels);

        // 直接處理，不沿用 NetiqOrphanSweeper：那支是給批次啟動時的全庫掃描用，
        // 帶有「現存 Sentinel 名單整個是空的就安全跳過」的欄杆（防設定尚未匯入時誤判）；
        // 這裡是 admin 明確點了刪除這一台，就算它是最後一台，轄下主機也該照樣孤兒化，
        // 不能被那道防未知狀況的欄杆連坐擋下
        //
        // 一次 MutateBatch 完成整批（回饋十七輪批次D）：原本逐台 Upsert 各自整份 blob
        // 讀改寫，轄下主機一多就是明顯的 N+1。
        var permissionChanged = false;
        var affected = _hosts.MutateBatch(hosts =>
        {
            var count = 0;
            foreach (var host in hosts.Where(h => h.SentinelId == sentinelId && h.Active && h.MergedInto == null))
            {
                if (host.OwnerUserIds.Count > 0)
                    permissionChanged = true;
                host.Active = false;
                host.OrphanedFromSentinel = host.NetiqServer;
                count++;
            }
            return count;
        });

        if (permissionChanged)
            _permissionVersion.Bump();

        _audit.Record(
            action: AuditActions.SentinelDelete,
            summary: $"刪除 Sentinel「{sentinel.Name}」（轄下 {affected} 台主機停用，標記為來源已移除，可於主機頁改綁）",
            targetKind: "sentinel",
            targetId: sentinelId.ToString(),
            detail: new { sentinel.Name, AffectedHostCount = affected });
    }

    /// <summary>Sentinel 複本（F4 契約 2）：<c>ISentinelStore.Get</c> 回傳的是共用快照，寫回前先複製。</summary>
    private static Sentinel CopySentinel(Sentinel s) => new()
    {
        SentinelId = s.SentinelId,
        Name = s.Name,
        BaseUrl = s.BaseUrl,
        Username = s.Username,
        PasswordEnc = s.PasswordEnc,
        Active = s.Active,
        CreatedAt = s.CreatedAt,
        UpdatedAt = s.UpdatedAt,
        Os = s.Os,
        UseEsmDirectory = s.UseEsmDirectory
    };

    public SentinelDto SetActive(long sentinelId, bool active)
    {
        var sentinel = _sentinels.Get(sentinelId) ?? throw DomainException.NotFound("找不到這台 Sentinel。");

        // 以既有 Sentinel 的複本改 Active 後 Upsert（只有 Active 是要改的）。
        // 欄位清單在 CopySentinel 列全：新增模型欄位時要同步加一行，否則「停用再啟用」會靜默重置它
        // ——UseEsmDirectory 曾在這裡漏過，SentinelAdminServiceTests 的 SetActive 保留欄位測試守住這件事
        var copy = CopySentinel(sentinel);
        copy.Active = active;
        var saved = _sentinels.Upsert(copy);

        _audit.Record(
            action: AuditActions.SentinelSetActive,
            summary: active
                ? $"啟用 Sentinel「{saved.Name}」（恢復取數）"
                : $"停用 Sentinel「{saved.Name}」（不取數，轄下主機不動、不標記來源已移除）",
            targetKind: "sentinel",
            targetId: sentinelId.ToString(),
            detail: new { saved.Name, Active = active });

        return ToDto(saved, HostCount(saved.SentinelId));
    }

    /// <summary>
    /// 測試連線（項目 6）：只驗證認證能否成功，不建立查詢工作、不寫入任何東西。
    /// 帳密僅過境不落地，與 <see cref="LogForesight.Web.Services.NetiqDiscoveryService"/> 的掃描
    /// 同一先例——連線失敗（含 401 帳密錯誤／逾時／憑證問題）**不是**例外，是這個功能本來就該回報的結果，
    /// 回傳 <see cref="TestSentinelConnectionResultDto.Success"/>=false 讓畫面就地顯示，不當成系統錯誤 toast；
    /// 只有輸入本身不合法（漏填欄位、既有 Sentinel 找不到、既有 Sentinel 尚無密碼可測）才擲例外。
    /// </summary>
    public async Task<TestSentinelConnectionResultDto> TestConnectionAsync(
        TestSentinelConnectionRequest request, NetiqOptions queryOptions, CancellationToken ct)
    {
        var baseUrl = request.BaseUrl.Trim();
        var username = request.Username.Trim();
        if (baseUrl.Length == 0)
            throw DomainException.Validation("請輸入連線位址。");
        if (username.Length == 0)
            throw DomainException.Validation("請輸入帳號。");

        string password;
        if (!string.IsNullOrEmpty(request.Password))
        {
            password = request.Password;
        }
        else if (request.SentinelId > 0)
        {
            var existing = _sentinels.Get(request.SentinelId) ?? throw DomainException.NotFound("找不到這台 Sentinel。");
            if (string.IsNullOrEmpty(existing.PasswordEnc))
                throw DomainException.Validation("這台 Sentinel 尚未設定密碼，請先輸入密碼再測試連線。");
            // 解不開（金鑰不符）等同未設定密碼：回驗證訊息，不讓測試連線 500
            if (!CryptoHelper.TryDecrypt(existing.PasswordEnc, out var savedPassword))
                throw DomainException.Validation("這台 Sentinel 已儲存的密碼無法解密（金鑰不符），請重新輸入密碼再測試連線。");
            password = savedPassword;
        }
        else
        {
            throw DomainException.Validation("請輸入密碼。");
        }

        var server = new SentinelServer { Name = "(測試連線)", BaseUrl = baseUrl, Username = username, Password = password };

        // 建構子也在 try 內：位址格式不正確是 SentinelClient 建構期就擋下的（不是連線期），
        // 而那同樣是「測試連線」該回報的結果之一，不該變成 500
        SentinelClient? client = null;
        try
        {
            client = new SentinelClient(server, queryOptions);
            var elapsed = await client.TestConnectionAsync(ct);
            return new TestSentinelConnectionResultDto
            {
                Success = true,
                Message = "連線成功。",
                ElapsedMs = (long)elapsed.TotalMilliseconds,
                PresentedCertificateSha256 = client.PresentedCertificateSha256
            };
        }
        catch (SentinelClientException ex)
        {
            Log.Warn(ex, "測試 Sentinel 連線失敗（{0}）", server.Name);
            // 位址格式錯誤與憑證被拒的訊息只含使用者自己填的值、本系統的說明與伺服器出示的指紋，照原文給；
            // 其餘可能夾帶回應本文，給固定說明
            var message = ex.SafeCode is SentinelClientException.InvalidBaseUrlCode or SentinelClientException.CertificateRejectedCode
                ? ex.Message
                : "測試連線失敗：請檢查位址、連接埠、帳密與憑證；詳細原因見記錄檔。";
            return new TestSentinelConnectionResultDto
            {
                Success = false, Message = message, PresentedCertificateSha256 = client?.PresentedCertificateSha256
            };
        }
        finally
        {
            if (client != null) await client.DisposeAsync();
        }
    }

    private int HostCount(long sentinelId) =>
        _hosts.GetAll().Count(h => h.Active && h.MergedInto == null && h.SentinelId == sentinelId);

    private void SyncHostDisplaySnapshot(long sentinelId, string newName)
    {
        // 一次 MutateBatch 完成整批（回饋十七輪批次D）：改名的 Sentinel 轄下主機一多，
        // 逐台 Upsert 就是明顯的 N+1。
        _hosts.MutateBatch(hosts =>
        {
            foreach (var host in hosts.Where(h => h.SentinelId == sentinelId &&
                                                    !string.Equals(h.NetiqServer, newName, StringComparison.Ordinal)))
            {
                host.NetiqServer = newName;
            }
        });
    }

    private static SentinelDto ToDto(Sentinel sentinel, int hostCount) => new()
    {
        SentinelId = sentinel.SentinelId,
        Name = sentinel.Name,
        BaseUrl = sentinel.BaseUrl,
        Username = sentinel.Username,
        HasPassword = !string.IsNullOrEmpty(sentinel.PasswordEnc),
        CanDiscover = sentinel.CanDiscover,
        CredentialState = SentinelConnectionFactory.CredentialStateOf(sentinel).ToWire(),
        Active = sentinel.Active,
        Os = sentinel.Os,
        CreatedAt = sentinel.CreatedAt,
        UpdatedAt = sentinel.UpdatedAt,
        HostCount = hostCount,
        UseEsmDirectory = sentinel.UseEsmDirectory
    };
}
