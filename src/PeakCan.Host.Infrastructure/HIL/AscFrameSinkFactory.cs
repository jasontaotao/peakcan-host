using PeakCan.HIL.Core.HIL.Contracts;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Core.HIL.Contracts;

namespace PeakCan.Host.Infrastructure.HIL;

/// <summary>按 case 名 + case index + run 时间戳命名。目录由 HilRunnerService 预先创建。</summary>
internal sealed class AscFrameSinkFactory : IHilFrameSinkFactory
{
    private readonly string _directory;
    private readonly string _runTimestamp;   // yyyyMMddHHmmssfff
    private readonly Dictionary<int, HilCaseLog> _completedLogs = new();
    internal IReadOnlyDictionary<int, HilCaseLog> CompletedLogs => _completedLogs;

    private readonly bool _includeCaseName;

    public AscFrameSinkFactory(string directory, string runTimestamp, bool includeCaseName = true)
    {
        _directory = directory;
        _runTimestamp = runTimestamp;
        _includeCaseName = includeCaseName;
    }

    public IHilFrameSink? Create(string caseName, int caseIndex)
    {
        try
        {
            var safeName = _includeCaseName ? AscFileFormat.SanitizeFileName(caseName, maxLength: 100) : "case";
            var fileName = $"{safeName}_{caseIndex}_{_runTimestamp}.asc";
            return new AscFrameSink(Path.Combine(_directory, fileName),
                log => _completedLogs[caseIndex] = log);
        }
        catch (Exception)
        {
            // A8: 建文件失败（目录缺失/权限）→ 返回 null 降级，不把 case 标记为 Failed。
            return null;
        }
    }
}
