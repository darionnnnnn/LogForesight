using LogForesight.Core.Persistence;
using LogForesight.Core.Service;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LogForesight.Tests;

/// <summary>執行失敗原因的顯示規則：自寫中文訊息的專屬例外保留原訊息，其餘固定說明＋型別名，原文只進執行紀錄輸出。</summary>
public class RunFailureReasonsTests
{
    [Fact]
    public void 記憶體不足回MemoryLimit()
        => Assert.Equal(RunFailureReasons.MemoryLimit, RunFailureReasons.Describe(new OutOfMemoryException()));

    [Fact]
    public void 專屬設定例外保留原中文訊息()
    {
        var ex = new RunConfigurationException("無法建立資料庫目錄「D:\\Db」：請確認寫入權限。");
        Assert.Equal("無法建立資料庫目錄「D:\\Db」：請確認寫入權限。", RunFailureReasons.Describe(ex));
    }

    [Fact]
    public void 其他自寫訊息的專屬型別保留原訊息()
    {
        Assert.Equal("PRTG 未設定連線位址。", RunFailureReasons.Describe(new PrtgClientException("PRTG 未設定連線位址。")));
        Assert.Equal("交辦單至少要有一個成員。", RunFailureReasons.Describe(new WorkOrderRuleException("交辦單至少要有一個成員。")));
    }

    [Fact]
    public void Sentinel例外會嵌入內層原文_給固定說明()
    {
        var ex = new SentinelClientException("連線 Sentinel「S1」失敗（重試已耗盡）：Connection refused (10.0.0.5:8443)");
        var text = RunFailureReasons.Describe(ex);
        Assert.DoesNotContain("Connection refused", text);
        Assert.Contains(nameof(SentinelClientException), text);
    }

    public static TheoryData<Exception> 框架例外 => new()
    {
        new HttpRequestException("Connection refused (10.0.0.5:443)"),
        new DbUpdateException("An error occurred while saving the entity changes. SQLITE_BUSY"),
        new InvalidOperationException("Sequence contains no elements"),
        new IOException("The process cannot access the file 'D:\\secret\\x.db'"),
    };

    [Theory]
    [MemberData(nameof(框架例外))]
    public void 框架例外給固定說明加型別名_不含英文原文(Exception ex)
    {
        var text = RunFailureReasons.Describe(ex);
        Assert.DoesNotContain(ex.Message, text);
        Assert.Contains(ex.GetType().Name, text);
        Assert.Contains("執行紀錄", text);
    }

    [Fact]
    public void 逾時回固定逾時說明_不含原文()
    {
        var text = RunFailureReasons.DescribeTimeout();
        Assert.Contains("逾時", text);
        Assert.DoesNotContain("HttpClient.Timeout", text);
        Assert.Contains("執行紀錄", text);
    }

    [Fact]
    public void HttpClient逾時的例外走一般入口_也回逾時說明_不是非預期的錯誤()
    {
        var ex = new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing.");
        Assert.Equal(RunFailureReasons.ExternalTimeout, RunFailureReasons.Describe(ex));
        Assert.Equal("NetIQ 分析失敗：" + RunFailureReasons.ExternalTimeout, RunFailureReasons.DescribeNetiq(ex));
    }

    [Fact]
    public void Recorder的Fatal把框架例外原文寫進執行紀錄輸出()
    {
        using var fixture = new EfSqliteFixture();
        var store = new BatchRunStore(fixture.LogStore("runs"), fixture.LogStore("run_logs"));
        var ex = new HttpRequestException("Connection refused (10.0.0.5:443)");

        long runId;
        using (var recorder = new BatchRunRecorder(store, "test-host", Array.Empty<string>()))
        {
            runId = recorder.RunId;
            recorder.Fatal(ex);
            recorder.Finish(1);
        }

        var fatal = Assert.Single(store.GetLogs(runId), l => l.Level == "Fatal");
        Assert.DoesNotContain("Connection refused", fatal.Message);
        Assert.Contains("執行紀錄", fatal.Message);
        Assert.Contains("Connection refused (10.0.0.5:443)", fatal.ExceptionText);
    }

    [Fact]
    public void 資料庫目錄建不起來_設定例外訊息是中文原因_不嵌入框架原文()
    {
        var root = Path.Combine(Path.GetTempPath(), "lf-cfgex-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            // DataRoot 底下已有名為 Db 的「檔案」：建 Db 目錄會擲 IOException
            File.WriteAllText(Path.GetDirectoryName(LogForesight.Core.Persistence.StorageBackend.DefaultSqlitePath(root))!, "x");
            var ex = Assert.Throws<RunConfigurationException>(() =>
                new LogForesight.Core.Persistence.StorageBackend(new LogForesight.Core.Configuration.StorageSettings { Type = "Sqlite" }, root));
            Assert.NotNull(ex.InnerException);
            Assert.DoesNotContain(ex.InnerException!.Message, ex.Message);
            Assert.Contains("同名檔案", ex.Message);
            Assert.Equal(ex.Message, RunFailureReasons.Describe(ex));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }
}
