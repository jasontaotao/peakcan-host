using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DockingProbe;

internal sealed class ProbeReport
{
    private readonly object _writeGate = new();

    public string Probe { get; } = "DockingProbe/1.0";

    public string StartedAt { get; } = DateTimeOffset.Now.ToString("O");

    public Dictionary<string, string> Environment { get; } = new(StringComparer.Ordinal);

    public List<ProbeTestResult> Tests { get; } = [];

    // unverified/partial 不能被当作 pass：多显示器未验证时整体只能是 partial。
    // 空测试集不能当作 pass：runner 提前 return 时必须显式失败，否则空跑会给出成功退出码。
    public string Verdict => Tests.Count == 0
        ? "fail"
        : Tests.Any(t => t.Status == "fail")
            ? "fail"
            : Tests.Any(t => t.Status is "unverified" or "partial")
                ? "partial"
                : "pass";

    public int ExitCode => Verdict switch
    {
        "fail" => 2,
        "partial" => 1,
        _ => 0,
    };

    public void AddTest(string id, string status, string detail)
        => Tests.Add(new ProbeTestResult(id, status, detail));

    public void Write(string path)
    {
        lock (_writeGate)
        {
            var fullPath = Path.GetFullPath(path);
            var directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var options = new JsonSerializerOptions
            {
                WriteIndented = true,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                DefaultIgnoreCondition = JsonIgnoreCondition.Never,
            };

            File.WriteAllText(fullPath, JsonSerializer.Serialize(this, options), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
    }
}

internal sealed record ProbeTestResult(string Id, string Status, string Detail);
