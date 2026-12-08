using System.Text.Json;
using System.Text.Json.Nodes;
using PeakCan.Host.Analysis.Dbc;
using PeakCan.Host.Mcp.Context;
using PeakCan.Host.Mcp.Session;

namespace PeakCan.Host.Mcp.Tools;

/// <summary>
/// 会话管理工具：加载 / 卸载 trace、加载 DBC、重置会话、列出已加载源。
/// 所有方法返回 JSON 字符串（MCP 工具文本响应的唯一载荷）。
/// </summary>
public sealed class SessionTools
{
    private readonly HeadlessTraceStore _store;
    private readonly DbcService _dbc;
    private readonly HeadlessChatToolContext _ctx;

    public SessionTools(HeadlessTraceStore store, DbcService dbc, HeadlessChatToolContext ctx)
    {
        _store = store;
        _dbc = dbc;
        _ctx = ctx;
    }

    public async Task<string> LoadTraceAsync(string path, CancellationToken ct)
    {
        var cwd = Directory.GetCurrentDirectory();
        var resolved = Path.GetFullPath(path);
        if (!File.Exists(resolved))
        {
            return Error("trace file not found", $"cwd={cwd}; resolved_path={resolved}");
        }

        try
        {
            var result = await _store.LoadAsync(resolved, ct).ConfigureAwait(false);
            var entry = _store.Entries.Single(e => e.SourceId == result.SourceId);
            return JsonSerializer.Serialize(new
            {
                ok = true,
                source_id = result.SourceId,
                display_name = entry.DisplayName,
                path = entry.Path,
                frames = entry.FrameCount,
                duration = entry.Duration,
                channels = entry.Channels,
                is_master = entry.IsMaster,
                duplicate = result.Duplicate,
                dbc_coverage = BuildDbcCoverageForSource(result.SourceId),
            });
        }
        catch (Exception ex)
        {
            return Error(ex.Message, $"cwd={cwd}; resolved_path={resolved}");
        }
    }

    public async Task<string> RemoveTraceAsync(string sourceId)
    {
        var removed = await _store.UnloadAsync(sourceId).ConfigureAwait(false);
        if (!removed) return Error("unknown source_id", "call list_loaded_sources");

        // 该源的重组帧缓存必须随卸载一起失效（R15）。
        _ctx.InvalidateFrames(sourceId);
        return JsonSerializer.Serialize(new { ok = true, removed, master_after = _store.MasterSourceId });
    }

    public async Task<string> LoadDbcAsync(string path, CancellationToken ct)
    {
        // DbcService 只接受绝对路径；与 load_trace 一致，相对路径按当前工作目录解析。
        var resolved = Path.GetFullPath(path);
        var previous = _dbc.Current?.SourcePath;
        var loaded = false;
        string? error = null;
        void OnLoaded(PeakCan.HIL.Core.Dbc.DbcDocument _) => loaded = true;
        void OnFailed(PeakCan.HIL.Core.Error e) { error = e.Message; }
        _dbc.DbcLoaded += OnLoaded;
        _dbc.LoadFailed += OnFailed;
        try
        {
            await _dbc.LoadAsync(resolved, ct).ConfigureAwait(false);
        }
        finally
        {
            _dbc.DbcLoaded -= OnLoaded;
            _dbc.LoadFailed -= OnFailed;
        }

        var current = _dbc.Current;
        if (!loaded || current is null)
        {
            return JsonSerializer.Serialize(new
            {
                ok = false,
                error = error ?? "DBC load did not produce a document",
                hint = "check the DBC path and syntax",
                previous_retained = current is not null,
            });
        }

        return JsonSerializer.Serialize(new
        {
            ok = true,
            messages = current.Messages.Count,
            signals = current.Messages.Sum(m => m.Signals.Count),
            replaced = previous is not null,
            old_path = previous,
            previous_retained = false,
        });
    }

    public string ResetSession()
    {
        var count = _store.Count;
        _store.Reset();
        _dbc.Clear();
        _ctx.ClearFrameCache();
        _ctx.InvalidateNmCache();
        return JsonSerializer.Serialize(new { ok = true, removed_sources = count, dbc_cleared = true });
    }

    public string ListLoadedSources()
    {
        var doc = _dbc.Current;
        return JsonSerializer.Serialize(new
        {
            ok = true,
            cwd = Directory.GetCurrentDirectory(),
            // 显式投影到 spec §5.2 的 snake_case 形状；直接序列化 TraceEntry
            // 会产出 PascalCase 键与 frame_count，与工具契约不符。
            traces = _store.Entries.Select(e => new
            {
                source_id = e.SourceId,
                path = e.Path,
                display_name = e.DisplayName,
                frames = e.FrameCount,
                duration = e.Duration,
                channels = e.Channels,
                is_master = e.IsMaster,
            }),
            dbc = doc is null
                ? null
                : new
                {
                    path = doc.SourcePath,
                    messages = doc.MessagesById.Count,
                    signals = doc.MessagesById.Values.Sum(m => m.Signals.Count),
                },
        });
    }

    /// <summary>
    /// DBC 报文 ID 与指定源（默认 master）trace 帧 ID 的交集覆盖率。
    /// 未加载 DBC、无可用源或源无帧时返回 null。扩展帧 ID 在比较前统一
    /// 规范到 29 位（去掉 IDE 位），避免带/不带 IDE 位的写法误判为不匹配。
    /// </summary>
    public JsonNode? BuildDbcCoverageForSource(string? sourceId = null)
    {
        var doc = _dbc.Current;
        if (doc is null) return null;

        var id = string.IsNullOrEmpty(sourceId) ? _store.MasterSourceId : sourceId;
        if (string.IsNullOrEmpty(id)) return null;

        var frames = _store.GetFrames(id);
        if (frames.Count == 0) return null;

        // MessagesById 的键带 IDE 位；帧 ID 可能带也可能不带。两边都规范到 29 位再比。
        var frameIds = frames.Select(f => f.Id & 0x1FFFFFFF).Distinct().ToHashSet();
        var dbcIds = doc.MessagesById.Keys.Select(k => k & 0x1FFFFFFF).ToHashSet();
        var matched = frameIds.Intersect(dbcIds).Count();
        var unmatched = frameIds.Except(dbcIds).Take(10).ToArray();
        return new JsonObject
        {
            ["matched_ids"] = matched,
            ["total_ids_in_trace"] = frameIds.Count,
            ["unmatched_sample"] = new JsonArray(
                unmatched.Select(i => (JsonNode?)JsonValue.Create(i)).ToArray()),
        };
    }

    private static string Error(string error, string hint) =>
        JsonSerializer.Serialize(new { ok = false, error, hint });
}
