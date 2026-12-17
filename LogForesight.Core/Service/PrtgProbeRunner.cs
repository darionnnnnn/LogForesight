using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using LogForesight.Core.Models;

namespace LogForesight.Core.Service;

/// <summary>
/// PRTG 環境探測（probe）執行器：唯讀呼叫 PRTG API，產出環境結構統計，
/// 作為後續分析層與感測器分類設計的輸入。
/// </summary>
public static class PrtgProbeRunner
{
    private static readonly NLog.Logger Log = NLog.LogManager.GetCurrentClassLogger();

    /// <summary>步驟內吞下的失敗：原文進記錄檔，主控台只給 <see cref="PrtgFailureText.ForStatus"/> 的說明（它說「詳細原因見記錄檔」）。</summary>
    private static string Failed(Exception ex)
    {
        Log.Warn(ex, "環境探測步驟失敗");
        return PrtgFailureText.ForStatus(ex);
    }

    /// <summary>整輪探測的時間上限：超過就停止後續請求，不讓探測無限期佔住 PRTG 配額。</summary>
    public static readonly TimeSpan OverallTimeout = TimeSpan.FromMinutes(10);

    /// <summary>探測單次請求的逾時上限（設定值更短時用設定值）。</summary>
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    /// <summary>以出廠預設白名單探測（測試與沒有站台設定的入口）；正式探測走 <see cref="RunCoreAsync"/> 並傳站台白名單。</summary>
    public static Task<bool> RunAsync(PrtgClient client, IRunConsole console, CancellationToken ct = default) =>
        RunWithOverallDeadlineAsync(client, console, OverallTimeout, ct);

    internal static async Task<bool> RunWithOverallDeadlineAsync(PrtgClient client, IRunConsole console,
        TimeSpan overallBudget, CancellationToken ct = default)
    {
        if (overallBudget <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(overallBudget));
        using var overall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        overall.CancelAfter(overallBudget);
        try
        {
            return await RunCoreAsync(client, console, SystemSettings.DefaultPrtgSensorTypeWhitelist, overall.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (overall.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"環境探測超過整輪時間上限（{overallBudget.TotalSeconds:0.#} 秒），已停止後續請求。", ex);
        }
    }

    /// <param name="whitelistTypes">站台的 sensor type 白名單（步驟 8 逐型別比對兩來源頻道）；空清單時用出廠預設</param>
    internal static async Task<bool> RunCoreAsync(PrtgClient client, IRunConsole console, IReadOnlyCollection<string> whitelistTypes,
        CancellationToken ct = default)
    {
        console.WriteLine("══════════ PRTG 環境探測（Probe） ══════════");
        console.WriteLine("唯讀呼叫 PRTG API，產出環境結構統計供後續分析層設計參考。");
        console.WriteLine();

        var allOk = true;

        // 步驟 1：版本與連線
        string? prtgVersion = null;
        allOk &= await StepAsync(console, 1, "版本與連線", async () =>
        {
            var json = await client.GetJsonAsync("/api/status.json?id=0", ct);
            if (!IsJsonText(json))
                throw new PrtgClientException("PRTG 回應不是預期格式（不是 JSON），請確認連線位址與認證資訊。");   // 固定說明，可直接顯示（PrtgFailureText.ForStatus）
            var version = ExtractVersion(json);
            if (!string.IsNullOrWhiteSpace(version))
            {
                prtgVersion = version;
                console.WriteLine($"     PRTG 版本：{version}");
            }
            else
            {
                console.WriteLine("     無法判讀版本");
            }
        }, ct);

        if (!allOk)
        {
            console.WriteLine();
            console.WriteLine("══════════ 探測終止（連線或認證失敗） ══════════");
            return false;
        }

        // 步驟 2：device 與 sensor 總數
        int deviceCount = 0;
        int sensorCount = 0;
        allOk &= await StepAsync(console, 2, "Device 與 Sensor 總數", async () =>
        {
            var devJson = await client.GetJsonAsync("/api/table.json?content=devices&columns=objid&count=1", ct);
            var devTable = ParseTable(devJson, "devices", _ => true);
            deviceCount = devTable.TotalTreesize ?? devTable.Rows.Count;

            var senJson = await client.GetJsonAsync("/api/table.json?content=sensors&columns=objid&count=1", ct);
            var senTable = ParseTable(senJson, "sensors", _ => true);
            sensorCount = senTable.TotalTreesize ?? senTable.Rows.Count;

            console.WriteLine($"     Device 總數：{deviceCount}，Sensor 總數：{sensorCount}");
        }, ct);

        if (!allOk)
        {
            console.WriteLine();
            console.WriteLine("══════════ 探測失敗 ══════════");
            return false;
        }

        // 步驟 3：sensor type 分布（最重要）
        // 樣本留在外層，供步驟 7 與 device host 資料交叉統計（不再多打一次 API）
        List<SensorTypeSample> sensorSamples = new();
        allOk &= await StepAsync(console, 3, "Sensor Type 分布", async () =>
        {
            // 註：PRTG sensors 表沒有 unit 欄位（未知欄位會被靜默忽略），單位資訊實際在
            // lastvalue 的格式化字串（如「92 %」「12 kbit/s」）；unit 欄保留作 fallback。
            var senTableJson = await client.GetJsonAsync("/api/table.json?content=sensors&columns=objid,device,sensor,type,tags,unit,lastvalue,parentid,status,lastvalue_raw&count=50000", ct);
            var parsedSensors = ParseTable(senTableJson, "sensors", el =>
            {
                var type = PrtgJson.GetString(el, "type");
                if (string.IsNullOrWhiteSpace(type)) return null;
                var unit = PrtgJson.SensorUnit(el);
                int? parentId = null;
                if (int.TryParse(PrtgJson.GetString(el, "parentid"), out var pid))
                {
                    parentId = pid;
                }
                long? objid = null;
                if (long.TryParse(PrtgJson.GetString(el, "objid"), out var oid))
                {
                    objid = oid;
                }
                return new SensorTypeSample(type, unit, parentId, objid, PrtgJson.GetString(el, "status"),
                    HasValue: ParseNumber(PrtgJson.GetString(el, "lastvalue_raw")).HasValue);
            });

            if (parsedSensors.CorruptedCount > 0)
            {
                console.WriteLine($"     ⚠ 有 {parsedSensors.CorruptedCount} 筆 sensor 無法解析");
            }

            var validSamples = parsedSensors.Rows;
            sensorSamples = validSamples;
            if (sensorCount > 0 && validSamples.Count < sensorCount)
            {
                console.WriteLine($"     ⚠ 警告：Sensor 總數為 {sensorCount} 筆，本次查詢僅取樣到 {validSamples.Count} 筆");
            }

            var groups = validSamples
                .GroupBy(s => s.Type, StringComparer.OrdinalIgnoreCase)
                .Select(g => new
                {
                    Type = g.Key,
                    Count = g.Count(),
                    Units = g.Select(x => x.Unit)
                             .Where(u => !string.IsNullOrWhiteSpace(u))
                             .Distinct(StringComparer.OrdinalIgnoreCase)
                             .Take(3)
                             .ToList()
                })
                .OrderByDescending(g => g.Count)
                .ThenBy(g => g.Type, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var totalValid = validSamples.Count;
            console.WriteLine($"     [Type 分布明細]（共 {groups.Count} 種不重複 Type，有效樣本 {totalValid} 筆）：");
            foreach (var g in groups)
            {
                var pct = totalValid > 0 ? (g.Count * 100.0 / totalValid) : 0.0;
                var unitsStr = g.Units.Count > 0 ? string.Join(", ", g.Units) : "無";
                // 只看內建表：探測常在設定補充對照表之前執行
                var builtInCategory = PrtgSensorTypeCategoryMap.Map.TryGetValue(g.Type, out var cat) ? cat : "未分類";
                console.WriteLine($"       {g.Type} | {g.Count} | {pct:F1}% | unit 樣本：{unitsStr} | 內建分類：{builtInCategory}");
            }
            console.WriteLine("     未分類的 type 可在 PRTG 維護頁『sensor type 分類補充對照』指定。");

            // 累積百分比門檻：50% / 80% / 90% / 95%
            var thresholds = new[] { 50, 80, 90, 95 };
            var thresholdTypesCount = new Dictionary<int, int>();
            int runningCount = 0;
            int currentTypeIdx = 0;
            foreach (var g in groups)
            {
                currentTypeIdx++;
                runningCount += g.Count;
                double currentPct = totalValid > 0 ? (runningCount * 100.0 / totalValid) : 0.0;
                foreach (var t in thresholds)
                {
                    if (!thresholdTypesCount.ContainsKey(t) && currentPct >= t)
                    {
                        thresholdTypesCount[t] = currentTypeIdx;
                    }
                }
            }

            var thresholdSummaries = thresholds.Select(t =>
            {
                var count = thresholdTypesCount.TryGetValue(t, out var c) ? c : groups.Count;
                return $"累積達 {t}% 需要 {count} 個 type";
            });

            console.WriteLine($"     [總結] 不重複 type 數量：{groups.Count} 種；{string.Join("，", thresholdSummaries)}");
        }, ct);

        if (!allOk)
        {
            console.WriteLine();
            console.WriteLine("══════════ 探測失敗 ══════════");
            return false;
        }

        // 步驟 5：群組樹概要
        allOk &= await StepAsync(console, 5, "群組樹概要", async () =>
        {
            var grpJson = await client.GetJsonAsync("/api/table.json?content=groups&columns=objid,group&count=1000", ct);
            var parsedGroups = ParseTable(grpJson, "groups", el =>
            {
                var grp = PrtgJson.GetString(el, "group");
                return grp;
            });

            if (parsedGroups.CorruptedCount > 0)
            {
                console.WriteLine($"     ⚠ 有 {parsedGroups.CorruptedCount} 筆 group 無法解析");
            }

            var totalGrp = parsedGroups.TotalTreesize ?? parsedGroups.Rows.Count;
            // 與其他單發大 count 同一道截斷偵測：只取樣到 1000 筆時「群組總數」仍會印 treesize，看不出缺口
            var fetchedGrp = parsedGroups.Rows.Count + parsedGroups.CorruptedCount;
            if (totalGrp > fetchedGrp)
            {
                console.WriteLine($"     ⚠ 警告：群組總數為 {totalGrp}，本次查詢僅取樣到 {fetchedGrp} 筆，下列名稱不完整");
            }
            var validGroupNames = parsedGroups.Rows.Where(g => !string.IsNullOrWhiteSpace(g)).ToList();
            var top20 = validGroupNames.Take(20).ToList();
            console.WriteLine($"     群組總數：{totalGrp}，前 20 個群組名稱：{string.Join("，", top20)}");
        }, ct);

        if (!allOk)
        {
            console.WriteLine();
            console.WriteLine("══════════ 探測失敗 ══════════");
            return false;
        }

        // 步驟 6：IP 覆蓋概要（供主機對應評估）
        allOk &= await StepAsync(console, 6, "IP 覆蓋概要（供主機對應評估）", async () =>
        {
            var devHostJson = await client.GetJsonAsync("/api/table.json?content=devices&columns=objid,device,host,group&count=50000", ct);
            var parsedDevHosts = ParseTable(devHostJson, "devices", el =>
            {
                var host = PrtgJson.GetString(el, "host");
                int? objid = null;
                if (int.TryParse(PrtgJson.GetString(el, "objid"), out var oid))
                {
                    objid = oid;
                }
                return new DeviceHostSample(objid, host);
            });

            if (parsedDevHosts.CorruptedCount > 0)
            {
                console.WriteLine($"     ⚠ 有 {parsedDevHosts.CorruptedCount} 筆 device 無法解析");
            }

            int totalDevices = parsedDevHosts.Rows.Count;
            int withHost = 0;
            int ipv4Count = 0;
            int ipv6Count = 0;
            int dnsCount = 0;
            var invalidSamples = new List<string>();
            int invalidCount = 0;

            // 判定與主機對應、資源守門用同一份純語法層（PrtgAddress）：
            // 「10.1.2.3:8080」在主機對應算 IP，這裡就不能算成名稱，否則探測結論與實際對應結果對不上。
            foreach (var d in parsedDevHosts.Rows)
            {
                if (string.IsNullOrWhiteSpace(d.Host)) continue;
                withHost++;
                var normalized = PrtgAddress.Normalize(d.Host);
                if (normalized != null && IpSyntax.TryParse(normalized, out var ip) && ip!.AddressFamily == AddressFamily.InterNetwork)
                {
                    ipv4Count++;
                }
                else if (normalized != null)
                {
                    // 合法 IPv6：主機對應比得到
                    ipv6Count++;
                }
                else if (PrtgAddress.IsDnsCandidate(PrtgAddress.HostToken(d.Host)))
                {
                    dnsCount++;
                }
                else
                {
                    // 打壞的 IP（10.2xx.x.x）、含備註或空白——主機對應與守門都不會拿它去 DNS，等於沒設 host
                    invalidCount++;
                    if (invalidSamples.Count < 5)
                        invalidSamples.Add($"objid {d.Objid?.ToString() ?? "?"}「{d.Host}」");
                }
            }

            console.WriteLine($"     Device 總筆數：{totalDevices}");
            // 與 sensor 步驟同一道截斷偵測：單次大 count 拿到的筆數少於 treesize 就是被截斷，
            // 少了這行，下面的 IP 覆蓋比例會用不完整的分母算出好看的數字。
            if (deviceCount > 0 && totalDevices < deviceCount)
            {
                console.WriteLine($"     ⚠ 警告：Device 總數為 {deviceCount} 筆，本次查詢僅取樣到 {totalDevices} 筆");
            }
            else if (deviceCount > 0 && totalDevices > deviceCount)
            {
                console.WriteLine($"     ⚠ 注意：treesize 回報 {deviceCount} 筆但實際取得 {totalDevices} 筆——treesize 不是這個 content 的實際總筆數");
            }
            console.WriteLine($"     有設定 host 值的 Device 數：{withHost}");
            console.WriteLine($"     其中為 IPv4 位址者：{ipv4Count} 台");
            console.WriteLine($"     其中為 DNS 名稱者：{dnsCount} 台（主機對應需靠 DNS 解析）");
            if (ipv6Count > 0)
            {
                console.WriteLine($"     其中為 IPv6 位址者：{ipv6Count} 台");
            }
            if (invalidCount > 0)
            {
                console.WriteLine($"     其中無法判定（打壞的 IP 或含備註）者：{invalidCount} 台——不會被解析也對不到主機，建議到 PRTG 修正：" +
                                  string.Join("、", invalidSamples) + (invalidCount > invalidSamples.Count ? "…" : ""));
            }
        }, ct);

        if (!allOk)
        {
            console.WriteLine();
            console.WriteLine("══════════ PRTG 環境探測中斷（部分步驟失敗） ══════════");
            return false;
        }

        var sampleDeviceIds = PickSampleDevices(sensorSamples);

        // 步驟 7：分頁語意（不影響探測成敗）——結構同步與狀態變更的分頁迴圈以「遵守 start、順序穩定」為前提，
        // PrtgTablePager 的三道停止條件已處理「超界夾末頁／回第一頁」；這裡只印一行結論供核對。
        // messages 以單一裝置查詢（id=0 在大型環境會逾時）。
        ct.ThrowIfCancellationRequested();
        var pagingVerdicts = new List<string>
        {
            await DiagnosePagingAsync(client, "devices", "", ct),
            await DiagnosePagingAsync(client, "sensors", "", ct),
            sampleDeviceIds.Count > 0
                ? await DiagnosePagingAsync(client, "messages", $"&id={sampleDeviceIds[0]}&filter_drel=7days", ct)
                : "messages 略過（沒有可用的裝置樣本）"
        };
        console.WriteLine("[7] 分頁語意：" + string.Join("；", pagingVerdicts));

        // 步驟 8：兩來源頻道比對（不影響探測成敗）——白名單每個型別挑一顆，讀頻道表、sensor 的 lastvalue_raw
        // 與最近一個完整小時的歷史值，判定快照與歷史是不是同一個頻道（每型別固定三個請求）。
        ct.ThrowIfCancellationRequested();
        var types = (whitelistTypes.Count > 0 ? whitelistTypes : SystemSettings.DefaultPrtgSensorTypeWhitelist)
            .Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        console.WriteLine($"[8] 兩來源頻道比對（白名單 {types.Count} 個型別各一顆：快照的 lastvalue_raw 與歷史的第一組值是否同一頻道）");
        var mismatched = new List<string>();
        foreach (var type in types)
        {
            if (!await DescribeChannelAgreementAsync(client, console, type, sensorSamples, DateTime.Now, ct))
                mismatched.Add(type);
        }
        if (mismatched.Count > 0)
            console.WriteLine($"     ⚠ {mismatched.Count} 個型別的快照與歷史不是同一頻道或對不到頻道：{string.Join("、", mismatched)}；" +
                              "這些型別的數值兩來源不可互換，請回報");

        // 步驟 9：逐物件查詢驗證（9d-5，不影響探測成敗）
        ct.ThrowIfCancellationRequested();
        console.WriteLine("[9] 逐物件查詢驗證");
        try
        {
            await MeasureObjectQueriesAsync(client, console, sampleDeviceIds, sensorSamples, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            console.WriteLine($"     9d-5：無法量測（{Failed(ex)}）");
        }

        console.WriteLine();
        if (allOk)
        {
            console.WriteLine("══════════ PRTG 環境探測完成 ══════════");
        }
        else
        {
            console.WriteLine("══════════ PRTG 環境探測中斷（部分步驟失敗） ══════════");
        }

        return allOk;
    }

    /// <summary>
    /// 對單一 content 發三次 count=5 查詢（start=0、start=5、start=999999）比較各頁 objid 集合，
    /// 再發一次 start=0&amp;sortby=objid 當排序對照，歸納成一句結論（順序是否穩定、超界時怎麼處理）。
    /// </summary>
    private static async Task<string> DiagnosePagingAsync(PrtgClient client, string content, string extraQuery, CancellationToken ct)
    {
        const int probeCount = 5;
        const int farOffset = 999999;
        var isMessages = string.Equals(content, "messages", StringComparison.OrdinalIgnoreCase);
        try
        {
            var rows0 = await ReadPagingRowsAsync(client, content, extraQuery, 0, probeCount, isMessages, ct);
            var rows1 = await ReadPagingRowsAsync(client, content, extraQuery, probeCount, probeCount, isMessages, ct);
            var rowsFar = await ReadPagingRowsAsync(client, content, extraQuery, farOffset, probeCount, isMessages, ct);
            var page0 = rows0.Select(r => r.Objid).ToList();
            var page1 = rows1.Select(r => r.Objid).ToList();
            var pageFar = rowsFar.Select(r => r.Objid).ToList();
            if (page0.Count == 0) return $"{content} 無資料，無法判定";

            // 排序穩定性：分頁的去重擋得住重複，擋不住漏列；sortby=objid 是讓順序固定的手段。
            // messages 的列鍵含時間，以 datetime 判順序。
            var sorted = (await ReadPagingRowsAsync(client, content, extraQuery + "&sortby=objid", 0, probeCount, isMessages, ct))
                .Select(r => r.Objid).ToList();
            string order;
            if (isMessages)
            {
                order = DescribeDatetimeMonotonicity(rows0).Order switch
                {
                    TimeOrder.Increasing or TimeOrder.Decreasing => "依時間排序",
                    TimeOrder.Unparseable => "時間欄位無法解析",
                    _ => "⚠ 順序不依時間（可能漏列）"
                };
            }
            else
            {
                var naturalAscending = IsAscending(page0);
                var sortedAscending = IsAscending(sorted);
                order = naturalAscending ? "順序穩定" : sortedAscending ? "需帶 sortby=objid" : "✗ 順序不穩（可能漏列）";
            }

            string start;
            if (page0.Count < probeCount) start = "資料不足以判定 start";
            else if (page1.SequenceEqual(page0)) start = "✗ 忽略 start（只能單次大 count）";
            else if (pageFar.Count == 0) start = "超界回空頁";
            else if (pageFar.SequenceEqual(page0)) start = "超界回第一頁（分頁保險絲已處理）";
            else start = "超界夾末頁（分頁保險絲已處理）";
            return $"{content} {order}、{start}";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return $"{content} 無法判定（{Failed(ex)}）";
        }
    }

    /// <summary>步驟 8 每個型別最多列出的頻道數（輸出上限）。</summary>
    internal const int MaxChannelsListed = 8;

    /// <summary>
    /// 步驟 8：挑一顆指定 type 的感測器（優先狀態 Up），三個請求：頻道表（含 lastvalue_raw）、sensor 的 lastvalue_raw（快照來源）、
    /// 最近一個完整小時的 historicdata（歷史來源，取第一組 value_raw）。判定在 <see cref="PrtgChannelAgreement"/>。
    /// 回傳 false＝兩來源不是同一頻道或對不到頻道；環境沒有這個型別或讀取失敗回 true（不算不一致）。
    /// </summary>
    private static async Task<bool> DescribeChannelAgreementAsync(PrtgClient client, IRunConsole console, string type,
        List<SensorTypeSample> sensorSamples, DateTime now, CancellationToken ct)
    {
        var sample = sensorSamples
            .Where(s => s.Objid.HasValue && string.Equals(s.Type, type, StringComparison.OrdinalIgnoreCase))
            // 優先「狀態 Up 且 lastvalue_raw 有值」：Up 但沒有值的 sensor 會被誤判成對不到頻道；都沒有值時退回只看 Up
            .OrderByDescending(s => IsUp(s) && s.HasValue)
            .ThenByDescending(IsUp)
            .ThenBy(s => s.Objid)
            .FirstOrDefault();
        static bool IsUp(SensorTypeSample s) => s.Status?.StartsWith("Up", StringComparison.OrdinalIgnoreCase) == true;
        if (sample is null)
        {
            console.WriteLine($"     {type}：沒有可探測的 sensor");
            return true;
        }
        try
        {
            var channelsJson = await client.GetJsonAsync(
                $"/api/table.json?content=channels&columns=objid,name,lastvalue,lastvalue_raw&count=100&id={sample.Objid}", ct);
            var channels = ParseChannels(channelsJson);
            var sensorJson = await client.GetJsonAsync(
                $"/api/table.json?content=sensors&columns=objid,lastvalue_raw&filter_objid={sample.Objid}", ct);
            var snapshotRaw = ParseSensorLastValueRaw(sensorJson, sample.Objid!.Value);
            var hourEnd = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0);
            // 歷史查詢字串與夜間取數共用同一個建構函式（驗的是同一個量）
            var historyJson = await client.GetJsonAsync(
                PrtgFetchService.HistoricDayQuery(sample.Objid!.Value, hourEnd.AddHours(-1).ToString("yyyy-MM-dd-HH-mm-ss"),
                    hourEnd.ToString("yyyy-MM-dd-HH-mm-ss")), ct);
            var historyRaw = ParseFirstHistoricValueRaw(historyJson);

            var result = PrtgChannelAgreement.Compare(channels, snapshotRaw, historyRaw);
            var listed = string.Join("、", channels.Take(MaxChannelsListed).Select(c => $"{c.Id}「{c.Name}」＝{Format(c.Raw)}"));
            var more = channels.Count > MaxChannelsListed ? $" 等 {channels.Count} 個" : "";
            console.WriteLine($"     {type}（sensor {sample.Objid}）：頻道 {listed}{more}；快照 {Format(snapshotRaw)}、歷史 {Format(historyRaw)}");
            console.WriteLine(result.Verdict switch
            {
                PrtgChannelVerdict.Same => $"       兩來源同一頻道：{Describe(result.SnapshotChannel)} ✓",
                PrtgChannelVerdict.Different => $"       ⚠ 兩來源不是同一頻道：快照{Side(result.SnapshotChannel, result.SnapshotAmbiguous)}，" +
                                                $"歷史{Side(result.HistoryChannel, result.HistoryAmbiguous)}",
                PrtgChannelVerdict.Unmatched => $"       ⚠ 對不到頻道：快照{Side(result.SnapshotChannel, result.SnapshotAmbiguous)}，" +
                                                $"歷史{Side(result.HistoryChannel, result.HistoryAmbiguous)}（相對差 5% 內才算相符；" +
                                                "歷史是一小時平均，數值起伏大的型別可能因此對不到），不當成一致",
                _ => $"       無法判定：{InconclusiveReason(snapshotRaw, historyRaw)}，不列入警示，可換時段再探測一次"
            });
            return result.Verdict is PrtgChannelVerdict.Same or PrtgChannelVerdict.Inconclusive;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            console.WriteLine($"     {type}（sensor {sample.Objid}）：無法讀取頻道（{Failed(ex)}）");
            return true;
        }

        static string Format(double? v) => v?.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) ?? "無值";
        static string Side(PrtgChannelReading? c, bool ambiguous) =>
            ambiguous ? "對到多個同值的頻道" : c == null ? "沒有相符的頻道" : $"對到 {Describe(c)}";
        static string InconclusiveReason(double? snapshot, double? history) =>
            snapshot is null ? "這顆 sensor 目前沒有值"
            : history is null ? "上一個整點小時的歷史沒有資料（該小時沒有取樣，或 PRTG 與本站台的時區不同）"
            : "多個頻道的值相同（例如都是 0），分不出是哪一個";
        static string Describe(PrtgChannelReading? c) => c == null ? "（無）" : $"頻道 {c.Id}「{c.Name}」";
    }

    internal static List<PrtgChannelReading> ParseChannels(string json)
    {
        var list = new List<PrtgChannelReading>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("channels", out var channels) || channels.ValueKind != JsonValueKind.Array)
            return list;
        foreach (var channel in channels.EnumerateArray())
        {
            if (channel.ValueKind != JsonValueKind.Object) continue;
            var id = PrtgJson.GetString(channel, "objid");
            if (string.IsNullOrWhiteSpace(id)) continue;
            list.Add(new PrtgChannelReading(id, TextTruncation.SafeCut(PrtgJson.GetString(channel, "name") ?? "（無名稱）", 80),
                ParseNumber(PrtgJson.GetString(channel, "lastvalue_raw"))));
        }
        return list;
    }

    internal static double? ParseSensorLastValueRaw(string json, long objid)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("sensors", out var sensors) || sensors.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var sensor in sensors.EnumerateArray())
        {
            if (sensor.ValueKind == JsonValueKind.Object && PrtgJson.GetString(sensor, "objid") == objid.ToString(System.Globalization.CultureInfo.InvariantCulture))
                return ParseNumber(PrtgJson.GetString(sensor, "lastvalue_raw"));
        }
        return null;
    }

    /// <summary>historicdata 第一個有數值的列的第一組 <c>value_raw</c>（與夜間取數、缺口補抓取的是同一組；空值列略過）。</summary>
    internal static double? ParseFirstHistoricValueRaw(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("histdata", out var rows) || rows.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object) continue;
            // 與夜間取數同一組解析（第一組 value_raw、數字或數字字串）
            if (PrtgFetchService.TryGetFirstProperty(row, "value_raw", out var raw) && PrtgFetchService.TryReadNumber(raw, out var v))
                return v;
        }
        return null;
    }

    private static double? ParseNumber(string? text) =>
        double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;

    /// <summary>
    /// 從步驟 3 的感測器樣本中挑出最多 3 台樣本裝置供步驟 8 messages 診斷與步驟 9d-5 逐物件查詢驗證使用。
    /// 優先挑選底下有非 Up（或狀態缺失）感測器的裝置，其次按 ParentId 遞增排序。
    /// </summary>
    private static List<long> PickSampleDevices(List<SensorTypeSample> sensorSamples)
    {
        if (sensorSamples == null || sensorSamples.Count == 0)
        {
            return new List<long>();
        }

        return PickTopSampleDevices(sensorSamples
            .Where(s => s.ParentId.HasValue)
            .Select(s => ((long)s.ParentId!.Value, s.Status)));
    }

    /// <summary>
    /// 樣本裝置的排序規則（全專案唯一一份）：把感測器依所屬裝置分組，
    /// 底下有「非 Up」（狀態缺失或不以 Up 開頭）感測器的裝置優先，其次 objid 由小到大，最多取 3 台。
    /// 站台對照（<see cref="PrtgProbeSiteCheck"/>）與探測本身共用這一份，避免兩邊挑到不同的樣本。
    /// </summary>
    internal static List<long> PickTopSampleDevices(IEnumerable<(long DeviceObjid, string? Status)> sensors)
    {
        static bool IsNotUp(string? status)
        {
            if (string.IsNullOrWhiteSpace(status)) return true;
            return !status.StartsWith("Up", StringComparison.OrdinalIgnoreCase);
        }

        return sensors
            .GroupBy(s => s.DeviceObjid)
            .OrderByDescending(g => g.Any(s => IsNotUp(s.Status)))
            .ThenBy(g => g.Key)
            .Take(3)
            .Select(g => g.Key)
            .ToList();
    }

    /// <summary>
    /// 「以裝置 id 查 messages 回了什麼」的判定（全專案唯一一份）：
    /// 回傳空集合＝無資料；含下層感測器 objid＝可用；全部都是裝置自身＝只有裝置訊息；
    /// 其餘＝回了不屬於該裝置的 objid。站台對照與 9d-5 共用。
    /// </summary>
    internal static DeviceMessagesScope JudgeDeviceMessagesScope(long deviceObjid, IReadOnlySet<long> childSensorObjids, IReadOnlyList<long> returnedObjids)
    {
        if (returnedObjids.Count == 0) return DeviceMessagesScope.NoData;
        if (returnedObjids.Any(id => childSensorObjids.Contains(id))) return DeviceMessagesScope.IncludesSensors;
        if (returnedObjids.All(id => id == deviceObjid)) return DeviceMessagesScope.DeviceOnly;
        return DeviceMessagesScope.ForeignObjids;
    }

    /// <summary>判定的顯示文字（只用於輸出；結論一律依列舉判斷，不比對文字）</summary>
    internal static string DescribeDeviceMessagesScope(DeviceMessagesScope verdict) => verdict switch
    {
        DeviceMessagesScope.NoData => "無資料，無法判定",
        DeviceMessagesScope.IncludesSensors => "✓ 含下層感測器訊息",
        DeviceMessagesScope.DeviceOnly => "✗ 只有裝置自身——狀態變更取數需改為逐感測器",
        _ => "⚠ 回傳的 objid 不屬於該裝置（id 參數可能未生效）"
    };

    /// <summary>
    /// 9d-5：逐物件查詢驗證——驗證以單一裝置查詢 sensors 與 messages 是否生效、
    /// messages 是否包含下層感測器狀態變更，以及 filter_objid 分批取值是否可用。
    /// </summary>
    private static async Task MeasureObjectQueriesAsync(
        PrtgClient client,
        IRunConsole console,
        List<long> sampleDeviceIds,
        List<SensorTypeSample> sensorSamples,
        CancellationToken ct)
    {
        if (sampleDeviceIds == null || sampleDeviceIds.Count == 0)
        {
            console.WriteLine("     9d-5：略過（沒有可用的裝置樣本）");
            return;
        }

        var bVerdicts = new List<DeviceMessagesScope>();
        var bElapsedList = new List<double>();
        List<long>? firstDeviceSensors = null;
        var firstDeviceId = sampleDeviceIds[0];

        foreach (var deviceId in sampleDeviceIds)
        {
            try
            {
                // (a) 查 sensors
                var swA = System.Diagnostics.Stopwatch.StartNew();
                var jsonA = await client.GetJsonAsync($"/api/table.json?content=sensors&columns=objid&count=5000&id={deviceId}", ct);
                swA.Stop();

                var parsedA = ParseTable(jsonA, "sensors", el => long.TryParse(PrtgJson.GetString(el, "objid"), out var id) ? new PagingRow(id, null) : null);
                var rowsA = parsedA.Rows.Select(r => r.Objid).ToList();
                var expectedSet = sensorSamples
                    .Where(s => s.ParentId.HasValue && (long)s.ParentId.Value == deviceId && s.Objid.HasValue)
                    .Select(s => s.Objid!.Value)
                    .ToHashSet();
                var expectedCount = sensorSamples.Count(s => s.ParentId.HasValue && (long)s.ParentId.Value == deviceId);

                string verdictA;
                if (rowsA.Count == 0)
                {
                    verdictA = "無法判定（沒有回傳任何感測器）";
                }
                else if (rowsA.Any(id => !expectedSet.Contains(id)))
                {
                    verdictA = "✗ 回傳含其他裝置的感測器（id 參數未生效）";
                }
                else
                {
                    verdictA = "✓ 只回該裝置的感測器";
                }

                console.WriteLine($"     9d-5：裝置 objid={deviceId} 逐裝置取感測器 耗時 {swA.Elapsed.TotalMilliseconds:F0} ms、回傳 {rowsA.Count} 顆（全站清單中該裝置 {expectedCount} 顆）→ {verdictA}");

                if (deviceId == firstDeviceId && rowsA.Count > 0)
                {
                    firstDeviceSensors = rowsA;
                }

                // (b) 查 messages
                var swB = System.Diagnostics.Stopwatch.StartNew();
                var jsonB = await client.GetJsonAsync($"/api/table.json?content=messages&columns=objid,datetime&count=50&id={deviceId}&filter_drel=7days", ct);
                swB.Stop();

                var parsedB = ParseTable(jsonB, "messages", el => long.TryParse(PrtgJson.GetString(el, "objid"), out var id) ? new PagingRow(id, PrtgJson.GetString(el, "datetime")) : null);
                var rowsB = parsedB.Rows.Select(r => r.Objid).ToList();
                var subSet = rowsA.ToHashSet();
                var nB = rowsB.Count;
                var kB = rowsB.Distinct().Count();
                var treesizeText = parsedB.TotalTreesize?.ToString() ?? "無";

                var verdictB = JudgeDeviceMessagesScope(deviceId, subSet, rowsB);

                console.WriteLine($"     9d-5：裝置 objid={deviceId} 逐裝置取狀態變更 耗時 {swB.Elapsed.TotalMilliseconds:F0} ms、回傳 {nB} 筆、treesize {treesizeText}、不重複 objid {kB} 個 → {DescribeDeviceMessagesScope(verdictB)}");

                bVerdicts.Add(verdictB);
                bElapsedList.Add(swB.Elapsed.TotalMilliseconds);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                console.WriteLine($"     9d-5：裝置 objid={deviceId} 無法量測（{Failed(ex)}）");
            }
        }

        // (c) 結論行
        if (bVerdicts.Contains(DeviceMessagesScope.IncludesSensors))
        {
            var avgMs = bElapsedList.Count > 0 ? bElapsedList.Average() : 0;
            console.WriteLine($"     9d-5：結論 ✓ 逐裝置查詢狀態變更可用（平均每台 {avgMs:F0} ms）");
        }
        else if (bVerdicts.Contains(DeviceMessagesScope.DeviceOnly))
        {
            var avgMs = bElapsedList.Count > 0 ? bElapsedList.Average() : 0;
            console.WriteLine($"     9d-5：結論 ✗ 逐裝置查詢只回裝置自身訊息，狀態變更取數需改為逐感測器（平均每台 {avgMs:F0} ms）");
        }
        else
        {
            console.WriteLine("     9d-5：結論 無法判定（樣本裝置近 7 天都沒有狀態變更）");
        }

        // (d) & (e)
        if (firstDeviceSensors == null || firstDeviceSensors.Count == 0)
        {
            console.WriteLine("     9d-5：略過逐感測器量測（沒有可用的感測器）");
            return;
        }

        var firstSensorId = firstDeviceSensors[0];

        // (d) 查逐感測器 messages
        try
        {
            var swD = System.Diagnostics.Stopwatch.StartNew();
            var jsonD = await client.GetJsonAsync($"/api/table.json?content=messages&columns=objid,datetime&count=50&id={firstSensorId}&filter_drel=7days", ct);
            swD.Stop();

            var parsedD = ParseTable(jsonD, "messages", el => long.TryParse(PrtgJson.GetString(el, "objid"), out var id) ? new PagingRow(id, PrtgJson.GetString(el, "datetime")) : null);
            console.WriteLine($"     9d-5：感測器 objid={firstSensorId} 逐感測器取狀態變更 耗時 {swD.Elapsed.TotalMilliseconds:F0} ms、回傳 {parsedD.Rows.Count} 筆");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            console.WriteLine($"     9d-5：感測器 objid={firstSensorId} 逐感測器取狀態變更無法量測（{Failed(ex)}）");
        }

        // (e) 查 filter_objid 分批取值
        try
        {
            var requestedBatch = firstDeviceSensors.Distinct().Take(50).ToList();
            var requestedSet = requestedBatch.ToHashSet();
            var r = requestedBatch.Count;
            var filterQuery = PrtgResourceGuardProbe.BuildObjidFilter(requestedBatch);
            var url = $"/api/table.json?content=sensors&columns=objid,lastvalue_raw{filterQuery}";

            var swE = System.Diagnostics.Stopwatch.StartNew();
            var jsonE = await client.GetBoundedJsonAsync(url + "&count=" + (r + 1), 512 * 1024, ct);
            swE.Stop();

            var parsedE = ParseTable(jsonE, "sensors", el => long.TryParse(PrtgJson.GetString(el, "objid"), out var id) ? new PagingRow(id, null) : null);
            var rowsE = parsedE.Rows.Select(r => r.Objid).ToList();
            var n = rowsE.Count;
            using var rawBatch = JsonDocument.Parse(jsonE, new JsonDocumentOptions { MaxDepth = 32 });
            var shapeValid = rawBatch.RootElement.ValueKind == JsonValueKind.Object &&
                rawBatch.RootElement.EnumerateObject().Count(p => string.Equals(p.Name, "sensors", StringComparison.OrdinalIgnoreCase)) == 1 &&
                rawBatch.RootElement.TryGetProperty("sensors", out var rawRows) && rawRows.ValueKind == JsonValueKind.Array &&
                rawRows.GetArrayLength() == n && rawRows.EnumerateArray().All(row =>
                    row.ValueKind == JsonValueKind.Object && row.EnumerateObject().Count(p =>
                        string.Equals(p.Name, "objid", StringComparison.OrdinalIgnoreCase)) == 1);

            string verdictE;
            if (!shapeValid)
            {
                verdictE = "⚠ 回傳格式含無效或歧義物件；不採用精確集合結論";
            }
            else if (rowsE.Any(id => !requestedSet.Contains(id)))
            {
                verdictE = "⚠ 回傳了未要求的感測器（filter_objid 未生效）";
            }
            else if (rowsE.Distinct().Count() != n)
            {
                verdictE = "⚠ 回傳重複感測器；列數相同不代表精確集合";
            }
            else if (n == r && requestedSet.SetEquals(rowsE))
            {
                verdictE = "✓ 分批取值可用（精確且唯一的要求集合相符）";
            }
            else
            {
                verdictE = $"⚠ 少回 {r - n} 顆";
            }

            console.WriteLine($"     9d-5：filter_objid 分批取值 要求 {r} 顆、回傳 {n} 顆、耗時 {swE.Elapsed.TotalMilliseconds:F0} ms → {verdictE}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            console.WriteLine($"     9d-5：filter_objid 分批取值無法量測（{Failed(ex)}）");
        }
    }

    /// <summary>
    /// 少於兩筆時視為遞增（無從判定，不要因為資料太少就報警）。
    /// </summary>
    private static bool IsAscending(List<long> ids)
    {
        for (var i = 1; i < ids.Count; i++)
        {
            if (ids[i] <= ids[i - 1]) return false;
        }
        return true;
    }

    /// <summary>分頁診斷讀到的一列：objid 與（messages 才有的）datetime 原始字串。</summary>
    private sealed record PagingRow(long Objid, string? DatetimeText);

    /// <summary>
    /// 讀一頁 objid；messages 多帶 datetime（它的順序依據是時間）。
    /// devices／sensors 不帶 datetime，避免沒有這個欄位的 content 多要一個未知欄位。
    /// </summary>
    private static async Task<List<PagingRow>> ReadPagingRowsAsync(PrtgClient client, string content, string extraQuery, int start, int count, bool withDatetime, CancellationToken ct)
    {
        var columns = withDatetime ? "objid,datetime" : "objid";
        var json = await client.GetJsonAsync($"/api/table.json?content={content}&columns={columns}&count={count}&start={start}{extraQuery}", ct);
        var parsed = ParseTable(json, content, el => long.TryParse(PrtgJson.GetString(el, "objid"), out var id)
            ? new PagingRow(id, PrtgJson.GetString(el, "datetime"))
            : null);
        return parsed.Rows;
    }

    /// <summary>
    /// 頁內 datetime 是否單調（非遞增或非遞減）。有任一筆解析失敗就不下判斷，
    /// 不能拿部分可解析的子集去證明「順序沒問題」。
    /// </summary>
    private static (string Text, TimeOrder Order) DescribeDatetimeMonotonicity(List<PagingRow> rows)
    {
        var times = new List<DateTime>();
        var failed = 0;
        foreach (var r in rows)
        {
            if (DateTime.TryParse(r.DatetimeText, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var dt)) times.Add(dt);
            else failed++;
        }

        if (failed > 0) return ($"無法判定（datetime 解析失敗 {failed} 筆）", TimeOrder.Unparseable);

        var nonIncreasing = true;
        var nonDecreasing = true;
        for (var i = 1; i < times.Count; i++)
        {
            if (times[i] > times[i - 1]) nonIncreasing = false;
            if (times[i] < times[i - 1]) nonDecreasing = false;
        }

        if (nonIncreasing) return ("是（遞減）", TimeOrder.Decreasing);
        if (nonDecreasing) return ("是（遞增）", TimeOrder.Increasing);
        return ("否（不單調）", TimeOrder.NotMonotonic);
    }

    /// <summary>取前 200 字並把換行與 Tab 換成空白，讓診斷行維持單行。</summary>
    private static string Head200(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var head = text.Length > 200 ? text[..200] : text;
        return head.Replace("\r", " ").Replace("\n", " ").Replace("\t", " ");
    }

    private static async Task<bool> StepAsync(IRunConsole console, int index, string title, Func<Task> action, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        console.WriteLine($"[{index}] {title}");
        try
        {
            await action();
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            console.WriteLine($"     ✗ 失敗：{Failed(ex)}");
            return false;
        }
    }

    public sealed record SensorTypeSample(string Type, string? Unit, int? ParentId, long? Objid = null, string? Status = null, bool HasValue = false);

    private sealed record PrtgDependencySample(long? SensorObjid, string Dependency);

    private sealed record DeviceHostSample(int? Objid, string? Host);

    private sealed record TableParseResult<T>(List<T> Rows, int CorruptedCount, int? TotalTreesize);

    /// <summary>
    /// PRTG table.json 共用解析輔助方法：取出 content 相應陣列、逐筆轉換、容錯記錄損壞筆數，並讀取 treesize。
    /// 全類別唯一的 JsonDocument 資料陣列解析點。
    /// </summary>
    private static TableParseResult<T> ParseTable<T>(string json, string contentName, Func<JsonElement, T?> mapper)
    {
        var list = new List<T>();
        var corrupted = 0;
        int? treesize = null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new TableParseResult<T>(list, 1, null);
            }

            if (root.TryGetProperty("treesize", out var tsProp))
            {
                if (tsProp.ValueKind == JsonValueKind.Number && tsProp.TryGetInt32(out var tsVal))
                {
                    treesize = tsVal;
                }
                else if (tsProp.ValueKind == JsonValueKind.String && int.TryParse(tsProp.GetString(), out var tsParsed))
                {
                    treesize = tsParsed;
                }
            }

            if (root.TryGetProperty(contentName, out var arrayProp) && arrayProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arrayProp.EnumerateArray())
                {
                    try
                    {
                        if (item.ValueKind != JsonValueKind.Object)
                        {
                            corrupted++;
                            continue;
                        }

                        var mapped = mapper(item);
                        if (mapped != null)
                        {
                            list.Add(mapped);
                        }
                        else
                        {
                            corrupted++;
                        }
                    }
                    catch
                    {
                        corrupted++;
                    }
                }
            }
        }
        catch
        {
            corrupted++;
        }

        return new TableParseResult<T>(list, corrupted, treesize);
    }


    /// <summary>回應內文是否為可解析的 JSON（只判格式，不回傳也不記錄原文）。</summary>
    private static bool IsJsonText(string text)
    {
        try
        {
            using var _ = JsonDocument.Parse(text);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? ExtractVersion(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            if (root.TryGetProperty("Version", out var v1) && v1.ValueKind == JsonValueKind.String)
                return v1.GetString();
            if (root.TryGetProperty("version", out var v2) && v2.ValueKind == JsonValueKind.String)
                return v2.GetString();
            if (root.TryGetProperty("prtg-version", out var v3) && v3.ValueKind == JsonValueKind.String)
                return v3.GetString();
            if (root.TryGetProperty("Prtg-Version", out var v4) && v4.ValueKind == JsonValueKind.String)
                return v4.GetString();

            return null;
        }
        catch
        {
            return null;
        }
    }

    private static bool HasDependency(string? dep)
    {
        if (string.IsNullOrWhiteSpace(dep)) return false;
        var trimmed = dep.Trim();
        if (trimmed == "0" || trimmed == "-1" || trimmed.Equals("none", StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }
}

/// <summary>「以裝置 id 查 messages」的判定結果（站台對照與 9d-5 共用）</summary>
internal enum DeviceMessagesScope { NoData, IncludesSensors, DeviceOnly, ForeignObjids }

/// <summary>messages 回傳列的時間順序</summary>
internal enum TimeOrder { Increasing, Decreasing, NotMonotonic, Unparseable }
