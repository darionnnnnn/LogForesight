using System.Collections.Frozen;
using System.Data;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore;
using NLog;

namespace LogForesight.Core.Persistence.Sql;

/// <summary>
/// 「一團 JSON 文字」的原子讀寫（webdata 各 store 的儲存底層）：整份 JSON 存在 lf_blobs 的一列
/// （key＝store 名稱）。把「文字放哪裡、怎麼原子更新」與「store 的業務邏輯」分開
/// （docs/archive/HISTORY.md §4）。
///
/// <see cref="Mutate{TResult}"/> 是讀→改→寫的原子單位，以交易實作：呼叫端拿到目前內容、
/// 算出新內容，底層保證中途不被別人插入寫入（避免更新遺失——hosts 是批次與 Web 共同
/// 寫入的資料，這點是正確性關鍵）。
///
/// SQLite（測試/開發）以資料庫級寫入鎖序列化寫入；SqlServer（正式）以交易。低寫入頻率的
/// webdata 下更新遺失的風險小；真的撞上並發時記 log 並重試（見 Mutate）。
/// </summary>
public sealed class EfJsonBlobStore
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    private readonly Func<LfDbContext> _contextFactory;
    private readonly string _key;
    private readonly object _lock = new();
    private readonly SqlPerformanceMonitor? _performance;
    private readonly bool _serializeSqlServerWriters;

    public EfJsonBlobStore(Func<LfDbContext> contextFactory, string key, SqlPerformanceMonitor? performance = null, bool serializeSqlServerWriters = false)
    {
        _contextFactory = contextFactory;
        _key = key;
        _performance = performance;
        _serializeSqlServerWriters = serializeSqlServerWriters;
    }

    /// <summary>供 log／Location 顯示（如「sqlserver:users」）</summary>
    public string Location => $"db:{_key}";

    /// <summary>目前內容；不存在回 null（首次執行的正常情況）</summary>
    public string? Read()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var ctx = _contextFactory();
        var content = ctx.Blobs.AsNoTracking().FirstOrDefault(b => b.BlobKey == _key)?.Content;
        _performance?.Record($"blob:{_key}:Read", sw.ElapsedMilliseconds);
        return content;
    }

    /// <summary>Tests row presence without projecting or materializing its JSON content.</summary>
    internal bool Exists()
    {
        using var ctx = _contextFactory();
        return ctx.Blobs.AsNoTracking().Any(b => b.BlobKey == _key);
    }

    /// <summary>目前版本號；內容不存在回 0。只讀一個整數欄，不拉整份內容——
    /// 這是上層快取判定「要不要重讀」的探測點。
    /// 成本要記進效能監控：SQLite 是本機檔案存取，SqlServer 是一次網路往返，
    /// 單一請求十幾次探測的真實代價只有量到才看得見。</summary>
    public long ReadVersion()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var ctx = _contextFactory();
        var version = ctx.Blobs.AsNoTracking()
            .Where(b => b.BlobKey == _key)
            .Select(b => b.Version)
            .FirstOrDefault();
        _performance?.Record($"blob:{_key}:ReadVersion", sw.ElapsedMilliseconds);
        return version;
    }

    /// <summary>目前內容與版本；內容不存在回 (null, 0)。
    /// 快取填充要用這個而不是分別呼叫 Read() 與 ReadVersion()——
    /// 分兩次讀之間內容可能被改掉，快取會存下「新內容配舊版本」而永遠不再更新。</summary>
    public (string? Content, long Version) ReadWithVersion()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var ctx = _contextFactory();
        var row = ctx.Blobs.AsNoTracking()
            .Where(b => b.BlobKey == _key)
            .Select(b => new { b.Content, b.Version })
            .FirstOrDefault();
        _performance?.Record($"blob:{_key}:Read", sw.ElapsedMilliseconds);
        return row == null ? (null, 0) : (row.Content, row.Version);
    }

    /// <summary>有界讀取單一 JSON blob；資料庫只傳回 cap+1 個字元，超限時可辨識並拒絕。</summary>
    internal (string? Prefix, long Version, int ReportedLength) ReadBoundedWithVersion(int maxCharacters)
    {
        if (maxCharacters is < 1 or > int.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(maxCharacters));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var ctx = _contextFactory();
        var result = ReadBoundedInContext(ctx, _key, maxCharacters);
        _performance?.Record($"blob:{_key}:ReadBounded", sw.ElapsedMilliseconds);
        return result;
    }

    /// <summary>Reads complete bounded UTF-16 text and its version in the caller's existing transaction.</summary>
    internal static (string? Prefix, long Version, int ReportedLength) ReadBoundedInContext(
        LfDbContext ctx, string key, int maxCharacters)
    {
        if (maxCharacters is < 1 or > int.MaxValue - 1) throw new ArgumentOutOfRangeException(nameof(maxCharacters));
        var connection = ctx.Database.GetDbConnection();
        var wasClosed = connection.State == ConnectionState.Closed;
        if (wasClosed) connection.Open();
        try
        {
            if (connection is SqliteConnection sqlite)
            {
                // length(TEXT) scans the complete SQLite value and stops at NUL. Incremental
                // read-only I/O obtains the physical size without materializing unbounded text.
                using var ownTransaction = ctx.Database.CurrentTransaction is null
                    ? sqlite.BeginTransaction(deferred: true) : null;
                var transaction = (SqliteTransaction?)ctx.Database.CurrentTransaction?.GetDbTransaction() ?? ownTransaction;
                using var metadata = sqlite.CreateCommand();
                metadata.Transaction = transaction;
                metadata.CommandText = "SELECT rowid, version, typeof(content) FROM lf_blobs WHERE blob_key=$key;";
                metadata.Parameters.AddWithValue("$key", key);
                long rowid, version;
                using (var reader = metadata.ExecuteReader())
                {
                    if (!reader.Read()) return (null,0,0);
                    rowid=reader.GetInt64(0); version=reader.GetInt64(1);
                    if (reader.GetString(2) != "text") return (null,version,maxCharacters+1);
                }
                metadata.CommandText = "PRAGMA encoding;";
                var encodingName = (string)metadata.ExecuteScalar()!;
                Encoding encoding = encodingName switch
                {
                    "UTF-8" => new UTF8Encoding(false,true),
                    "UTF-16le" => new UnicodeEncoding(false,false,true),
                    "UTF-16be" => new UnicodeEncoding(true,false,true),
                    _ => throw new InvalidDataException("SQLite text encoding is unsupported.")
                };
                return ReadSqlitePhysicalText(sqlite,rowid,version,maxCharacters,encoding,encodingName);
            }
            // NVARCHAR is UTF-16 regardless of SC collation. DATALENGTH includes trailing
            // spaces and NUL; use its metadata budget before returning the complete value.
            using var command = connection.CreateCommand();
            command.Transaction = ctx.Database.CurrentTransaction?.GetDbTransaction();
            command.CommandText = "SELECT CASE WHEN DATALENGTH(content)>@bytes THEN NULL ELSE content END, version, DATALENGTH(content) FROM lf_blobs WHERE blob_key=@key;";
            var keyParameter=command.CreateParameter(); keyParameter.ParameterName="@key"; keyParameter.Value=key; command.Parameters.Add(keyParameter);
            var bytesParameter=command.CreateParameter(); bytesParameter.ParameterName="@bytes"; bytesParameter.Value=(long)maxCharacters*2; command.Parameters.Add(bytesParameter);
            using var sqlReader=command.ExecuteReader();
            if (!sqlReader.Read()) return (null,0,0);
            var sqlVersion=Convert.ToInt64(sqlReader.GetValue(1));
            if (sqlReader.IsDBNull(0)) return (null,sqlVersion,maxCharacters+1);
            var sqlContent=sqlReader.GetString(0);
            if (sqlContent.Length>maxCharacters || sqlContent.Contains('\0') ||
                Convert.ToInt64(sqlReader.GetValue(2)) != (long)sqlContent.Length*2)
                return (null,sqlVersion,maxCharacters+1);
            return (sqlContent,sqlVersion,sqlContent.Length);
        }
        finally { if (wasClosed) connection.Close(); }
    }

    internal static (string? Prefix,long Version,int ReportedLength) ReadSqlitePhysicalText(
        SqliteConnection sqlite,long rowid,long version,int maxCharacters,Encoding encoding,string encodingName)
    {
        using var stream = new SqliteBlob(sqlite,"lf_blobs","content",rowid,readOnly:true);
        var maximumBytes = (long)maxCharacters*(encodingName == "UTF-8" ? 3 : 2);
        if (stream.Length > maximumBytes) return (null,version,maxCharacters+1);
        using var text = new StreamReader(stream,encoding,detectEncodingFromByteOrderMarks:false,bufferSize:4096);
        var result = new StringBuilder(Math.Min(maxCharacters+1,4096));
        var buffer = new char[Math.Min(maxCharacters+1,4096)];
        try
        {
            while (result.Length <= maxCharacters)
            {
                var read = text.Read(buffer,0,Math.Min(buffer.Length,maxCharacters+1-result.Length));
                if (read == 0) break;
                result.Append(buffer,0,read);
            }
        }
        catch (DecoderFallbackException) { return (null,version,maxCharacters+1); }
        var content = result.ToString();
        if (content.Length > maxCharacters || content.Contains('\0')) return (null,version,maxCharacters+1);
        return (content,version,content.Length);
    }

    /// <summary>讀→改→寫的原子操作。mutation 收目前內容、回 (新內容, 結果)</summary>
    public TResult Mutate<TResult>(Func<string?, (string content, TResult result)> mutation)
        => MutateWithContext((_, current) => mutation(current));

    /// <summary>在同一個 JSON blob 交易內更新其他資料列，供需要先失效證據再發布設定的寫入端使用。</summary>
    internal TResult MutateWithContext<TResult>(Func<LfDbContext, string?, (string content, TResult result)> mutation,
        int? maxCurrentCharacters = null, IsolationLevel? isolationLevel = null,
        bool skipUnchangedContent = false, string? serializeSqlServerWriterKey = null,
        bool enforceCurrentUtf8ByteCap = true, Action<LfDbContext>? beforeRead = null)
    {
        // 行程內序列化；跨程序靠 DB 交易（SQLite 寫入鎖／SqlServer 交易）
        //
        // 這把鎖是全站寫入處理狀態時的實際排隊點（docs/archive/SCALE-ISSUE-FIRST-PLAN.md §8.4）：
        // 整份 blob 越大，持有時間越長，其他請求就排得越久。量測涵蓋「等鎖＋讀改寫」
        // 整段——只量鎖內時間會漏掉真正讓使用者感覺卡住的那一半。
        var sw = System.Diagnostics.Stopwatch.StartNew();
        lock (_lock)
        {
            const int maxAttempts = 5;
            // 上一次嘗試準備提交的內容。提交其實成功、只是回報時斷線的話，重試會讀到自己剛寫的那一列；
            // 不先認出來，帶版本或「同名就擋」的 mutation 會把自己當成別人，回報衝突而資料其實已存。
            // 寫入時間也要相同：配號這類內容由別的寫入者先寫進同一版時，內容與版本會一模一樣，認錯就發出重複編號。
            (string Content, long Version, DateTime UpdatedAt, TResult Result)? pending = null;
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    // SqlServer 啟用 EnableRetryOnFailure 後，execution strategy 不相容使用者自開的交易
                    // （BeginTransaction），必須包在 CreateExecutionStrategy().Execute(...) 內；
                    // Sqlite 沒有設定重試策略，這裡是 no-op（NonRetryingExecutionStrategy 只單純呼叫一次）。
                    // 用來取得 strategy 的 probe context 用完即丟——strategy 只由 DbContextOptions 決定，
                    // 不含任何連線狀態。
                    using var probe = _contextFactory();
                    var strategy = probe.Database.CreateExecutionStrategy();

                    var outcome = strategy.Execute(() =>
                    {
                        // 重試時必須用全新 context——同一個 context 的變更追蹤會殘留上一次嘗試
                        // 加入的列，重試時再 Add 一次會造成重複追蹤
                        using var ctx = _contextFactory();
                        using var tx = ctx.Database.BeginTransaction(isolationLevel ?? IsolationLevel.Unspecified);
                        beforeRead?.Invoke(ctx);
                        if (_serializeSqlServerWriters) SerializeSqlServerWriters(ctx, _key);
                        if (serializeSqlServerWriterKey is not null) SerializeSqlServerWriters(ctx, serializeSqlServerWriterKey);

                        long? boundedVersion = null;
                        bool boundedFound = false;
                        if (maxCurrentCharacters is { } max)
                        {
                            var bounded = ReadBoundedInContext(ctx,_key,max);
                            if (bounded.ReportedLength > max || bounded.Version != 0 && bounded.Prefix is null ||
                                enforceCurrentUtf8ByteCap && bounded.Prefix is not null &&
                                System.Text.Encoding.UTF8.GetByteCount(bounded.Prefix) > max)
                                throw new InvalidDataException($"Blob '{_key}' exceeds its {max}-character/byte mutation limit.");
                            boundedVersion = bounded.Version;
                            boundedFound = bounded.Prefix is not null;
                        }

                        var row = boundedVersion is { } expectedVersion
                            ? ctx.Blobs.FirstOrDefault(b => b.BlobKey == _key && b.Version == expectedVersion)
                            : ctx.Blobs.FirstOrDefault(b => b.BlobKey == _key);
                        if (boundedFound && row is null)
                            throw new DbUpdateConcurrencyException("Blob changed after its bounded mutation read.");
                        if (pending is { } previous && row?.Version == previous.Version && row.UpdatedAt == previous.UpdatedAt
                            && StringComparer.Ordinal.Equals(row.Content, previous.Content))
                            return previous.Result;   // 沒有改動，交易隨 using 結束

                        var (content, result) = mutation(ctx, row?.Content);

                        if (skipUnchangedContent && row != null && StringComparer.Ordinal.Equals(row.Content, content))
                        {
                            tx.Commit();
                            return result;
                        }

                        if (row == null)
                            ctx.Blobs.Add(row = new BlobRow { BlobKey = _key, Content = content, UpdatedAt = DateTime.Now, Version = 1 });
                        else
                        {
                            row.Content = content;
                            row.UpdatedAt = DateTime.Now;
                            row.Version++;
                        }

                        ctx.SaveChanges();
                        pending = (content, row.Version, row.UpdatedAt, result);
                        tx.Commit();
                        return result;
                    });

                    _performance?.Record($"blob:{_key}:Mutate", sw.ElapsedMilliseconds);
                    return outcome;
                }
                catch (BlobWriterLockTimeoutException ex) when (attempt >= maxAttempts)
                {
                    throw new TimeoutException("SQL blob writer application-lock timeout after five bounded attempts.", ex);
                }
                catch (Exception ex) when (attempt < maxAttempts && IsTransient(ex))
                {
                    // 並發寫入撞鎖：短退避後重試（webdata 寫入低頻，實務上極少發生）
                    Log.Warn("[SQL] blob「{Key}」寫入撞並發，第 {Attempt}/{Max} 次重試：{Msg}", _key, attempt, maxAttempts, ex.Message);
                    Thread.Sleep(25 * attempt);
                }
            }
        }
    }

    // A Serializable read followed by update can deadlock when several processes upgrade
    // shared row locks. Opted-in hot ledgers serialize before any read, including first creation.
    internal static void SerializeSqlServerWriters(LfDbContext ctx, string key)
    {
        if (!ctx.Database.IsSqlServer()) return;
        using var command = ctx.Database.GetDbConnection().CreateCommand();
        command.Transaction = ctx.Database.CurrentTransaction!.GetDbTransaction();
        command.CommandTimeout = 5;
        command.CommandText = "DECLARE @result int; EXEC @result=sys.sp_getapplock @Resource=@resource, " +
            "@LockMode='Exclusive', @LockOwner='Transaction', @DbPrincipal='public', @LockTimeout=1000; SELECT @result;";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@resource";
        parameter.Value = "logforesight:jsonblob:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        command.Parameters.Add(parameter);
        var result = Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        if (result == -1) throw new BlobWriterLockTimeoutException();
        if (result == -3) throw new InvalidOperationException("SQL blob writer application-lock deadlock.");
        if (result < 0) throw new InvalidOperationException("SQL blob writer application-lock admission refused.");
    }

    // Keep the internal lock result out of EF's TimeoutException retry policy;
    // the outer loop owns the single five-attempt budget.
    private sealed class BlobWriterLockTimeoutException() : Exception("SQL blob writer application-lock timeout.");

    /// <summary>
    /// SQL Server 的暫時性錯誤碼：鎖等待逾時 1222、死結 1205、命令逾時 -2、連線／傳輸層中斷
    /// （-1、2、53、64、233、10053、10054、10060）與 Azure SQL 的暫時性失敗（40197、40501、40613、49918～49920）。
    /// 語意相同的錯誤訊息會隨伺服器語系改變，所以只看 <c>SqlException.Number</c>。
    /// </summary>
    private static readonly FrozenSet<int> TransientSqlServerErrors =
        new[] { 1205, 1222, -2, -1, 2, 53, 64, 233, 10053, 10054, 10060, 40197, 40501, 40613, 49918, 49919, 49920 }
            .ToFrozenSet();

    /// <summary>SQLite 的主結果碼：SQLITE_BUSY 5、SQLITE_LOCKED 6（延伸碼的低 8 位元是主碼）。</summary>
    private const int SqliteBusy = 5;
    private const int SqliteLocked = 6;

    /// <summary>
    /// 是否為暫時性錯誤（短退避重試有機會成功）。一律看資料庫錯誤碼、不看訊息文字：
    /// 訊息含 busy／locked 字樣但錯誤碼不屬暫時性（例如欄位名稱或資料內容剛好含這些字）不會被誤判。
    /// 沿著內層例外往下找，EF 的 <see cref="DbUpdateException"/> 與原始資料庫例外都涵蓋。
    /// </summary>
    internal static bool IsTransient(Exception ex)
    {
        if (ex is BlobWriterLockTimeoutException or DbUpdateConcurrencyException) return true;

        // 唯一鍵違規：lf_blobs 以 blob_key 為主鍵，唯一鍵衝突只可能來自「讀到 null 後、自己 Add 前，
        // 別的實例／連線先建了同 key」的首次寫入競態；重試時會讀到那一列、改走更新而成功。
        // 判定與紀錄庫的首見日競態共用同一份（EfAnalysisRecordStore.IsUniqueViolation：SQLite 19／SQL Server 2601、2627）。
        if (ex is DbUpdateException due && EfAnalysisRecordStore.IsUniqueViolation(due)) return true;

        // 其餘 DbUpdateException（截斷／FK 等）的內層若不是暫時性錯誤碼，重試也不會好。
        for (Exception? cur = ex; cur is not null; cur = cur.InnerException)
        {
            switch (cur)
            {
                case Microsoft.Data.Sqlite.SqliteException sqlite
                    when (sqlite.SqliteErrorCode & 0xFF) is SqliteBusy or SqliteLocked:
                    return true;
                case Microsoft.Data.SqlClient.SqlException sql
                    when TransientSqlServerErrors.Contains(sql.Number):
                    return true;
            }
        }
        return false;
    }
}
