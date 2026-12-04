using System.IO;
using System.Text.Json;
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

    public WorkspaceSaveAsResult SaveAs(WorkspaceDocument document, string oldPath, string newPath)
    {
        var copy = document with { OriginPath = newPath };
        var saved = Save(copy, newPath);
        if (!saved.Ok)
            return new WorkspaceSaveAsResult(false, saved.Error, saved.Message, saved.Warnings, null);

        var warnings = saved.Warnings.ToList();
        // 9a 只复制保留区，不重写 resources[].path；非空时提醒调用方路径未重定位。
        if (document.Resources.Count > 0)
            warnings.Add("ReservedResourcesNotRebased");

        return new WorkspaceSaveAsResult(true, null, null, warnings, copy);
    }

    private static WorkspaceLoadResult MapLoad(LoadResult file, WorkspaceFileError kind)
    {
        var error = kind switch
        {
            WorkspaceFileError.Missing => WorkspaceLoadError.Missing,
            WorkspaceFileError.InvalidPath => WorkspaceLoadError.InvalidPath,
            WorkspaceFileError.TooLarge => WorkspaceLoadError.TooLarge,
            WorkspaceFileError.Corrupt => WorkspaceLoadError.Corrupt,
            WorkspaceFileError.Permission => WorkspaceLoadError.Permission,
            _ => WorkspaceLoadError.IoError,
        };

        return new WorkspaceLoadResult(null, error, file.Error, []);
    }

    private static WorkspaceSaveError MapSave(WorkspaceFileError? kind) => kind switch
    {
        WorkspaceFileError.Permission => WorkspaceSaveError.Permission,
        WorkspaceFileError.InvalidPath => WorkspaceSaveError.InvalidPath,
        _ => WorkspaceSaveError.IoError,
    };
}
