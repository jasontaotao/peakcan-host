using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PeakCan.Host.App.Workspace.Layout;

/// <summary>
/// 最近工作区列表（MRU）。最多 10 条、最新在前、按路径去重（忽略大小写），
/// 保存在 <see cref="WorkspacePaths.Recent"/>。每次变更立即原子落盘。
/// <para>
/// 损坏的 MRU 不是致命错误：读取失败从空列表开始，下一次保存覆盖；
/// 保存失败会抛出，由调用方（保存/打开流程）按既有失败路径处理。
/// </para>
/// </summary>
public sealed class WorkspaceRecentStore : IWorkspaceRecentSink
{
    private const int MaxEntries = 10;

    private readonly string _path;
    private readonly List<string> _entries = [];

    public WorkspaceRecentStore(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        _path = path;
    }

    public IReadOnlyList<string> Entries => _entries;

    public void Load()
    {
        _entries.Clear();
        if (!File.Exists(_path)) return;

        try
        {
            var json = JsonNode.Parse(File.ReadAllText(_path));
            foreach (var entry in json?["entries"]?.AsArray() ?? [])
                if (entry?.GetValue<string>() is { Length: > 0 } path) _entries.Add(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or JsonException or InvalidOperationException)
        {
            // 损坏的 MRU 不是致命错误：从空列表开始，下一次保存覆盖。
        }
    }

    public void Add(string path)
    {
        _entries.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        _entries.Insert(0, path);
        while (_entries.Count > MaxEntries) _entries.RemoveAt(_entries.Count - 1);
        Save();
    }

    public void Clear()
    {
        _entries.Clear();
        Save();
    }

    public void Save()
    {
        var json = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["entries"] = new JsonArray(_entries.Select(p => (JsonNode)p!).ToArray()),
        };

        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, json.ToJsonString(), new UTF8Encoding(false));
        File.Move(tmp, _path, overwrite: true);
    }
}
