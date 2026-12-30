using LogForesight.Core;
using LogForesight.Core.Analysis;
using LogForesight.Core.Configuration;
using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Core.Service;
using LogForesight.Web.Services;
using Xunit;

namespace LogForesight.Tests;

/// <summary>本機重新分析要把整天的處理紀錄交給 <see cref="RerunDateFinder"/>：跑一趟真的分析流程。</summary>
[Collection("KnownIssueCatalogState")]
public sealed class RerunDayHandlingLocalRunTests
{
    private sealed class Lines : IRunConsole
    {
        public readonly List<string> All = new();
        public void WriteLine(string message = "") { lock (All) All.Add(message); }
    }

    private sealed class EmptyCandidateSource : IDispatchCandidateSource
    {
        public DispatchCandidatePool Build() => new()
        {
            ByUserId = new Dictionary<long, DispatchCandidate>(), PoolMemberCount = 0, ActivePoolMemberCount = 0
        };
    }

    [Theory]
    [InlineData(RerunMode.Unhandled, false)]
    [InlineData(RerunMode.Unhandled, true)]
    [InlineData(RerunMode.UnhandledAndAssigned, true)]
    public async Task 整天已處理的日子_本機重新分析不重算(RerunMode mode, bool dayResolved)
    {
        var dir = Path.Combine(Path.GetTempPath(), "lf-rerun-day-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var settings = new AppSettings
            {
                Ai = new AiSettings { BaseUrl = "" },
                Storage = new StorageSettings { Type = "Sqlite", ConnectionString = $"Data Source={Path.Combine(dir, "t.db")};Pooling=False" }
            };
            var backend = new StorageBackend(settings.Storage, dir, 1);
            var host = new HostStore(backend.Blob("hosts")).Touch(Environment.MachineName, DateTime.Now);
            var yesterday = DateTime.Today.AddDays(-1);
            backend.RecordStore(new HostKey { HostId = host.HostId, HostName = Environment.MachineName }).Append(new DailyAnalysisRecord
            {
                HostId = host.HostId, Host = Environment.MachineName, Date = yesterday, RiskLevel = RiskLevels.Low, TopIssues = []
            });
            if (dayResolved)
            {
                backend.RecordHandlingStore().Save(new RecordHandling
                {
                    HostName = Environment.MachineName, Date = yesterday, Status = HandlingStatuses.Resolved, UpdatedAt = DateTime.Now
                });
            }

            var console = new Lines();
            var orchestrator = new AnalysisOrchestrator(new EmptyCandidateSource(), NullAiRequestGate.Instance);
            var result = await orchestrator.RunAsync(
                new RunRequest { Scope = RunScope.Full, Trigger = "manual:t", RerunMode = mode, BackfillOverride = 1 },
                settings, dir, new RetentionOptions(), console, CancellationToken.None);

            Assert.True(result.Success, result.FailureMessage);
            var skipped = console.All.Any(l => l.Contains("本次無需回補"));
            Assert.True(skipped == dayResolved, string.Join("\n", console.All.Where(l => l.Contains("[本機]"))));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }
}
