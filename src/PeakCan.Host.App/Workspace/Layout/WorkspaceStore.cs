using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using PeakCan.Host.App.Workspace.Registry;

namespace PeakCan.Host.App.Workspace.Layout;

/// <summary>
/// 另存为结果。失败时 <see cref="Document"/> 为 null，内存文档由调用方保持原样；
/// 成功时 Document 是带新 OriginPath 的独立副本。
/// </summary>
public sealed record WorkspaceSaveAsResult(
    bool Ok,
    WorkspaceSaveError? Error,
    string? Message,
    IReadOnlyList<string> Warnings,
    WorkspaceDocument? Document);

/// <summary>
/// 新建保存结果。<see cref="AlreadyExists"/> 单列而不是塞进
/// <see cref="WorkspaceSaveError"/>：导入服务据此改走“已有工作区”加载分支，
/// 绝不覆盖或删除并发创建的文件。<see cref="Json"/> 是成功写盘的序列化文本，
/// 供导入服务在重读失败时核对目标是否仍属于本次写入（字节级所有权检查）。
/// </summary>
public sealed record WorkspaceSaveNewResult(
    bool Ok,
    bool AlreadyExists,
    WorkspaceSaveError? Error,
    string? Message,
    IReadOnlyList<string> Warnings,
    string? Json = null);

/// <summary>
/// 文档级工作区读写：在 <see cref="WorkspaceFileStore"/> 之上做 JSON 序列化与 schema 校验，
/// 并把文件级错误映射为文档级错误分类。任何失败都返回结构化结果，不向调用方裸抛。
/// </summary>
public sealed class WorkspaceStore
{
    private readonly WorkspaceFileStore _files;

    public WorkspaceStore(WorkspaceFileStore files, WorkspaceViewRegistry? registry = null)
    {
        _files = files ?? throw new ArgumentNullException(nameof(files));
        Registry = registry;
    }

    /// <summary>
    /// 视图目录。组合根在视图目录建好后回填；加载校验用它执行单实例
    /// <c>instance == type</c> 约束。允许暂时为 null，但不能用默认的空目录冒充“已校验”。
    /// </summary>
    public WorkspaceViewRegistry? Registry { get; set; }

    public WorkspaceLoadResult Load(string path)
    {
        var file = _files.Load(path);
        if (file.Kind is { } kind)
            return MapLoad(file, kind);

        if (file.Json is null)
            return new WorkspaceLoadResult(null, WorkspaceLoadError.Missing, null, []);

        var validation = WorkspaceDocumentValidator.Validate(file.Json, path, Registry);

        // 已退役视图 id 必须在业务层看到文档之前规范化。只在需要时才重写并重校验：
        // 规范化后的树可能折叠/删除节点，必须让 validator 再跑一遍（它负责
        // 唯一性与 visible 计数），不能直接信任改写结果。
        if (validation.Document is { } loaded
            && file.Json.Contains("\"multiframe\"", StringComparison.Ordinal))
        {
            var normalized = WorkspaceDocumentNormalizer.NormalizeRetiredViewIds(loaded);
            try
            {
                var json = WorkspaceDocumentJson.Write(normalized).ToJsonString();
                validation = WorkspaceDocumentValidator.Validate(json, path, Registry);
            }
            catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException
                or WorkspaceDocumentException or System.Text.Json.JsonException)
            {
                // 规范化只应由我们写坏的节点触发；出错按损坏上报，不静默回退到未规范化文档。
                return new WorkspaceLoadResult(
                    null, WorkspaceLoadError.Corrupt, $"工作区规范化失败：{ex.Message}", []);
            }
        }

        return new WorkspaceLoadResult(
            validation.Document, validation.Error, validation.Message, validation.Warnings);
    }

    public WorkspaceSaveResult Save(WorkspaceDocument document, string path)
    {
        string json;
        try
        {
            if (document.Name is null)
                throw new WorkspaceDocumentException(WorkspaceLoadError.Corrupt, "name 不能为 null");

            json = WorkspaceDocumentJson.Write(document).ToJsonString();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException
            or WorkspaceDocumentException or InvalidDataException)
        {
            // Write 会重解析 dock 节点（坏结构抛 InvalidDataException）；所有序列化类失败
            // 都必须零写盘并结构化返回，不得裸抛。
            return new WorkspaceSaveResult(false, WorkspaceSaveError.Serialization, ex.Message, []);
        }

        var file = _files.Save(path, json);
        return file.Ok
            ? new WorkspaceSaveResult(true, null, null, file.Warnings)
            : new WorkspaceSaveResult(false, MapSave(file.Kind), file.Error, file.Warnings);
    }

    /// <summary>
    /// 序列化后原子创建新文件（目标必须不存在）。用于旧布局导入首次写默认工作区：
    /// <see cref="WorkspaceSaveNewResult.AlreadyExists"/> 是结构化分支，调用方必须
    /// 改用 <see cref="Load"/> 读已有工作区，不得覆盖。
    /// </summary>
    public WorkspaceSaveNewResult SaveNew(WorkspaceDocument document, string path)
    {
        string json;
        try
        {
            if (document.Name is null)
                throw new WorkspaceDocumentException(WorkspaceLoadError.Corrupt, "name 不能为 null");

            json = WorkspaceDocumentJson.Write(document).ToJsonString();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException
            or WorkspaceDocumentException or InvalidDataException)
        {
            return new WorkspaceSaveNewResult(
                false, false, WorkspaceSaveError.Serialization, ex.Message, []);
        }

        var file = _files.SaveNew(path, json);
        if (file.Ok)
            return new WorkspaceSaveNewResult(true, false, null, null, file.Warnings, json);

        return new WorkspaceSaveNewResult(
            false,
            file.Kind == WorkspaceFileError.AlreadyExists,
            MapSave(file.Kind),
            file.Error,
            file.Warnings);
    }

    /// <summary>
    /// 另存为：先按旧/新工作区目录重写 resources[].path，再写到新路径。
    /// 有可信 path/pathKind 的条目（含未知 kind）统一重写为指向同一规范化目标：
    /// 同卷用 relative，跨卷/UNC 用 absolute，绝对路径原样保留。缺失或非法路径的
    /// 条目整条原文保留，并发 <c>UnknownResourcePathNotRebased</c> 提示未重定位。
    /// 非法目标路径在触碰资源/写盘前返回 <see cref="WorkspaceSaveError.InvalidPath"/>；
    /// 非法旧路径退化为“以目标自身为基准”，不向调用方裸抛。
    /// </summary>
    public WorkspaceSaveAsResult SaveAs(WorkspaceDocument document, string oldPath, string newPath)
    {
        if (FullPathError(newPath) is { } newPathError)
        {
            return new WorkspaceSaveAsResult(
                false, WorkspaceSaveError.InvalidPath, newPathError, [], null);
        }

        // 旧路径只用于推导重写基准：损坏时以目标路径自身为基准（等价于不重定位），
        // 绝不让失效的 OriginPath 把另存为变成裸异常。
        if (FullPathError(oldPath) is not null)
            oldPath = newPath;

        var warnings = new List<string>();
        var rebased = RebaseResources(document, oldPath, newPath, warnings);
        var copy = (rebased ?? document) with { OriginPath = newPath };
        var saved = Save(copy, newPath);
        if (!saved.Ok)
            return new WorkspaceSaveAsResult(false, saved.Error, saved.Message, saved.Warnings, null);

        warnings.AddRange(saved.Warnings);
        return new WorkspaceSaveAsResult(true, null, null, warnings, copy);
    }

    /// <summary>
    /// 路径可解析返回 null；否则返回错误消息（调用方以结构化结果上报）。
    /// 用于在触碰资源或写盘之前识别非法路径，避免异常越过 SaveAs 的结构化结果契约。
    /// 协调器的异步保存也复用本方法，保证目标路径分类与同步 SaveAs 同口径。
    /// </summary>
    internal static string? FullPathError(string path)
    {
        try
        {
            _ = Path.GetFullPath(path);
            return null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// resources[] 路径重写。无资源时返回 null，调用方沿用原文档；
    /// 有资源时返回带新 JsonArray 的副本，原文档不被修改。
    /// </summary>
    private static WorkspaceDocument? RebaseResources(
        WorkspaceDocument document, string oldPath, string newPath, List<string> warnings)
    {
        if (document.Resources.Count == 0) return null;

        var oldDir = Path.GetDirectoryName(Path.GetFullPath(oldPath)) ?? ".";
        var newDir = Path.GetDirectoryName(Path.GetFullPath(newPath)) ?? ".";
        var result = new JsonArray();

        foreach (var node in document.Resources)
        {
            if (node is not JsonObject resource)
            {
                result.Add(node?.DeepClone());
                continue;
            }

            var path = resource["path"] is JsonValue pv && pv.TryGetValue<string>(out var p) ? p : null;
            var pathKind = resource["pathKind"] is JsonValue pk && pk.TryGetValue<string>(out var pkv)
                ? pkv : "relative";

            if (string.IsNullOrWhiteSpace(path) || pathKind is not ("relative" or "absolute"))
            {
                result.Add(resource.DeepClone());
                warnings.Add("UnknownResourcePathNotRebased");
                continue;
            }

            try
            {
                var (rebasedPath, rebasedKind) = RebaseResourcePath(path, pathKind, oldDir, newDir);
                var rewritten = resource.DeepClone();
                rewritten["path"] = rebasedPath;
                rewritten["pathKind"] = rebasedKind;
                result.Add(rewritten);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // 非法路径字符/不可解析形式也按“不可重写”处理：保留原文 + warning，绝不裸抛。
                result.Add(resource.DeepClone());
                warnings.Add("UnknownResourcePathNotRebased");
            }
        }

        return document with { Resources = result };
    }

    /// <summary>
    /// 相对路径重写的唯一算法：同卷 → relative（相对于新目录），跨卷/UNC → absolute。
    /// 绝对路径原样保留。未知 kind 也走同一规则（只要它带可信 path/pathKind）。
    /// </summary>
    internal static (string Path, string PathKind) RebaseResourcePath(
        string path, string pathKind, string oldDir, string newDir)
    {
        if (pathKind == "absolute") return (path, "absolute");

        var absolute = Path.GetFullPath(Path.Combine(oldDir, path));
        return IsSameVolume(absolute, newDir)
            ? (Path.GetRelativePath(newDir, absolute), "relative")
            : (absolute, "absolute");
    }

    private static bool IsSameVolume(string absolutePath, string directory)
    {
        var a = Path.GetPathRoot(Path.GetFullPath(absolutePath)) ?? "";
        var b = Path.GetPathRoot(Path.GetFullPath(directory)) ?? "";
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>文件级加载错误 → 文档级错误分类；导入服务复用同一映射，避免两套口径。</summary>
    public static WorkspaceLoadError MapLoadError(WorkspaceFileError kind) => kind switch
    {
        WorkspaceFileError.Missing => WorkspaceLoadError.Missing,
        WorkspaceFileError.InvalidPath => WorkspaceLoadError.InvalidPath,
        WorkspaceFileError.TooLarge => WorkspaceLoadError.TooLarge,
        WorkspaceFileError.Corrupt => WorkspaceLoadError.Corrupt,
        WorkspaceFileError.Permission => WorkspaceLoadError.Permission,
        _ => WorkspaceLoadError.IoError,
    };

    private static WorkspaceLoadResult MapLoad(LoadResult file, WorkspaceFileError kind)
        => new(null, MapLoadError(kind), file.Error, []);

    private static WorkspaceSaveError MapSave(WorkspaceFileError? kind) => kind switch
    {
        WorkspaceFileError.Permission => WorkspaceSaveError.Permission,
        WorkspaceFileError.InvalidPath => WorkspaceSaveError.InvalidPath,
        // 保存侧上限与加载上限相同：报 TooLarge 而不是普通 IO 失败，
        // 调用方/用户才能知道“文件太大，写下去也打不开”。
        WorkspaceFileError.TooLarge => WorkspaceSaveError.TooLarge,
        _ => WorkspaceSaveError.IoError,
    };
}
