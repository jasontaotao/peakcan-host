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

    public string Verdict => Tests.Any(t => t.Status == "fail") ? "fail" : "pass";

    public int ExitCode => Verdict == "fail" ? 2 : 0;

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
