using PeakCan.HIL.Core.HIL;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Core.HIL.Regression;
using PeakCan.Host.Infrastructure.Cli;
using PeakCan.Host.Infrastructure.HIL;

namespace PeakCan.Host.Cli;

// 对照桌面端，运行前后核对输入。基线没有默认路径，也不会被后续运行自动覆盖。
internal sealed class HilRunSnapshot
{
    private readonly CliArgs _cli;
    private readonly HilRunRequest _request;
    private readonly string _path;
    private readonly string _fingerprint;
    private readonly List<HilRegressionSnapshot> _runs = [];
    private readonly List<HilCaseLog?[]> _logs = [];
    private readonly List<HilCiFailure[]> _failures = [];
    private Guid _runId;

    internal AscFrameSinkFactory? CreateLogFactory() => _cli.CaptureCaseLogs
        ? new(_path + ".logs", _runId.ToString("N"), includeCaseName: false) : null;

    private HilRunSnapshot(CliArgs cli, HilRunRequest request, string path, string fingerprint)
        => (_cli, _request, _path, _fingerprint) = (cli, request, path, fingerprint);

    internal static async Task<HilRunSnapshot> PrepareAsync(CliArgs cli)
    {
        var path = Path.GetFullPath(cli.SnapshotPath!);
        if (File.Exists(path) || Directory.Exists(path))
            throw new IOException("Snapshot already exists. Choose a new --snapshot path.");
        if (!Directory.Exists(Path.GetDirectoryName(path)))
            throw new DirectoryNotFoundException("Snapshot directory does not exist.");

        bool Conflicts(string? other) => other is not null &&
            string.Equals(path, Path.GetFullPath(other), StringComparison.OrdinalIgnoreCase);
        if (Conflicts(cli.OutputPath) || cli.Format switch
            {
                "html+junit" => Conflicts(Path.ChangeExtension(cli.OutputPath ?? "hil-report", ".html")) ||
                                Conflicts(Path.ChangeExtension(cli.OutputPath ?? "hil-report", ".xml")) ||
                                Conflicts("hil-trends.json"),
                "html" => Conflicts("hil-trends.json"),
                "trx" => Conflicts(cli.OutputPath ?? "hil-report.trx"),
                "junit" => Conflicts(cli.OutputPath ?? "hil-report.xml"),
                _ => false
            })
            throw new ArgumentException("Use separate paths for --snapshot and the regular report.");

        var mode = cli.HardwareChannel is not null ? HilMode.Hardware :
            cli.EcuScriptPath is not null ? HilMode.VirtualEcu :
            cli.MatrixPath is not null ? HilMode.Matrix : HilMode.TraceReplay;
        var request = new HilRunRequest(
            DbcPath: cli.DbcPath,
            SuitePath: cli.SuitePath,
            TracePath: mode == HilMode.TraceReplay ? cli.TracePath : null,
            HardwareChannel: cli.HardwareChannel,
            UdsRequestId: cli.UdsRequestId, UdsResponseId: cli.UdsResponseId,
            EcuScriptPath: cli.EcuScriptPath, MatrixPath: cli.MatrixPath,
            Mode: mode, SecOcConfigPath: cli.SecOcConfigPath);
        var batch = new HilRunSnapshot(cli, request, path, await FingerprintAsync(cli, request));
        if (cli.Repeat > 1)
        {
            for (var round = 1; round <= cli.Repeat; round++)
            {
                var options = batch.RoundOptions(round);
                var files = options.Format == "html+junit"
                    ? new[] { Path.ChangeExtension(options.OutputPath, ".html"), Path.ChangeExtension(options.OutputPath, ".xml") }
                    : new[] { options.OutputPath };
                if (files.Any(f => Conflicts(f) || File.Exists(f) || Directory.Exists(f)))
                    throw new IOException($"Report path occupied for round {round}. Choose a new output prefix.");
            }
        }
        if (cli.CaptureCaseLogs)
        {
            var logs = path + ".logs";
            if (Path.Exists(logs)) throw new IOException("Case log directory already exists. Choose a new --snapshot path.");
            Directory.CreateDirectory(logs);
            Console.WriteLine($"Recording raw CAN data to {logs}");
        }
        return batch;
    }

    private static async Task<string> FingerprintAsync(CliArgs cli, HilRunRequest request) =>
        (await HilInputFingerprint.CaptureAsync(request, default, cli.GatewayPath, cli.KeyDllPath, cli.KeyAlgorithm)).Value;

    private CliArgs RoundOptions(int round)
    {
        if (_cli.Repeat == 1) return _cli;
        var extension = _cli.Format switch
        {
            "html" or "html+junit" => ".html", "junit" => ".xml", "trx" => ".trx", _ => ".json"
        };
        var file = _cli.OutputPath ?? _path;
        var suffix = $"-{round:D3}";
        var output = Path.Combine(Path.GetDirectoryName(file) ?? "",
            Path.GetFileNameWithoutExtension(file) + suffix + (_cli.OutputPath is null ? extension : Path.GetExtension(file)));
        return _cli with
        {
            OutputPath = _cli.Format == "console" ? null : output,
            ExportFramesDir = _cli.ExportFramesDir is null ? null : Path.Combine(_cli.ExportFramesDir, "round" + suffix)
        };
    }

    internal async Task<CliArgs> StartRoundAsync(int round)
    {
        if (round > 1 && await FingerprintAsync(_cli, _request) != _fingerprint)
            throw new InvalidDataException("HIL inputs changed between rounds. Batch stopped.");
        if (_cli.Repeat > 1) Console.WriteLine($"HIL round {round}/{_cli.Repeat}");
        _runId = Guid.NewGuid();
        return RoundOptions(round);
    }

    internal async Task CollectAsync(TestSuiteResult result, DateTime completedUtc,
        IReadOnlyDictionary<int, HilCaseLog>? logs)
    {
        // 最后一个用例被取消或超时时，后面没有待跳过用例，SkippedCases 仍可能为 0。
        if (result.CaseResults.Any(c => c.FailureReason?.StartsWith("套件超时", StringComparison.Ordinal) == true ||
                                        c.FailureReason?.StartsWith("已取消", StringComparison.Ordinal) == true))
            throw new InvalidDataException("HIL suite timed out or was cancelled. Snapshot not written.");
        if (result.SetupFailures.Count != 0 || result.TotalCases == 0 || result.SkippedCases != 0 ||
            result.TotalCases != result.CaseResults.Count || result.TotalCases != result.PassedCases + result.FailedCases ||
            result.PassedCases != result.CaseResults.Count(c => c.Passed))
            throw new InvalidDataException("Cannot snapshot empty, skipped or incomplete runs.");
        if (await FingerprintAsync(_cli, _request) != _fingerprint)
            throw new InvalidDataException("HIL inputs changed during the run. Snapshot not written.");

        var cases = new HilRegressionCase[result.CaseResults.Count];
        var captured = new HilCaseLog?[cases.Length];
        var failures = new List<HilCiFailure>();
        for (var i = 0; i < cases.Length; i++)
        {
            var c = result.CaseResults[i];
            var steps = c.StepResults.Select(s => new HilRegressionStep(
                new(s.StepIndex, s.Path, s.Iteration, s.Kind, s.Label, s.Channel, _request.HardwareChannel),
                s.ExpectedValue, s.ActualValue, s.Status, s.ElapsedMs) { FaultAction = s.FaultAction }).ToArray();
            cases[i] = HilRegressionCase.Capture(c.TestCaseId, c.TestCaseName, c.Passed, steps);
            if (logs?.GetValueOrDefault(i) is not { } log) continue;
            // 日志按原始结果编号，快照会去掉注释和容器。显式重排，避免嵌套步骤指向相邻窗口。
            var windows = new Dictionary<int, HilStepTiming>();
            foreach (var (leaf, source) in HilRegressionCase.LeafIndexes(steps).Index())
            {
                if (log.Steps?.TryGetValue(source, out var bounds) == true) windows.Add(leaf, bounds);
                if (steps[source].Status == StepStatus.Failed && !cases[i].Steps[leaf].IsRedacted)
                    failures.Add(HilCiFailure.From(i, leaf, c.StepResults[source]));
            }
            captured[i] = log with { Steps = windows };
        }
        if (_cli.CaptureCaseLogs)
        {
            _logs.Add(captured);
            _failures.Add(failures.ToArray());
        }
        var snapshot = new HilRegressionSnapshot(_runId, completedUtc, HilReportText.Safe(_cli.SoftwareVersion) ?? "",
            _fingerprint, result.ElapsedMs, cases);
        snapshot.Validate();
        _runs.Add(snapshot);
    }

    internal void Publish()
    {
        if (_runs.Count != _cli.Repeat) throw new InvalidDataException("Incomplete HIL batch.");
        var suite = _cli.SuiteKey is null ? Path.GetFullPath(_cli.SuitePath) : "ci\0" + _cli.SuiteKey;
        var scope = HilRegressionFile.ScopeFor(suite, _request.Mode.ToString());
        var batch = new HilRegressionBatch(scope, _runs.ToArray());
        HilAtomicFile.Write(_path, output =>
        {
            if (!_cli.CaptureCaseLogs) { batch.Write(output); return; }
            using var data = new MemoryStream();
            batch.Write(data);
            data.Position = 0;
            var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data));
            data.Position = 0;
            data.CopyTo(output);
            var index = new HilCiCapture(1, digest, _logs.ToArray(), _failures.ToArray());
            HilAtomicFile.Write(Path.Combine(_path + ".logs", HilCiCapture.IndexName), index.Write, overwrite: false, default);
            Console.WriteLine($"Cases with completed ASC logs: {_logs.Sum(r => r.Count(log => log is not null))}/{_logs.Sum(r => r.Length)}");
        }, overwrite: false, default);
        Console.WriteLine($"HIL snapshot written to {_path}");
        if (_runs.Count > 1)
        {
            var stats = HilStabilityStats.ForRuns(batch.Runs);
            Console.WriteLine($"HIL batch: {stats.Passed}/{stats.Runs} passed, failure rate {stats.FailureRatePercent}%");
            if (stats.Timing is { } t)
                Console.WriteLine($"Passed runs: mean {t.MeanMs} ms, P95 {t.P95Ms} ms, range {t.MinMs}..{t.MaxMs} ms");
        }
    }
}
