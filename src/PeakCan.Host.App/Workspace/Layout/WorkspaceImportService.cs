using System.Globalization;
using System.IO;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using Microsoft.Extensions.Logging;

namespace PeakCan.Host.App.Workspace.Layout;

/// <summary>旧布局导入失败时用户的处理选择。</summary>
public enum WorkspaceImportPromptChoice
{ Retry, Skip }

/// <summary>
/// 启动时的旧布局导入询问。每次 <see cref="WorkspaceImportService.Resolve"/>
/// 最多调用一次；<c>owner</c> 仅用于把对话框挂到主窗口。
/// </summary>
public interface IWorkspaceImportPrompt
{
    WorkspaceImportPromptChoice Ask(string title, string message, Window? owner);
}

/// <summary>
/// 启动仲裁结果。成功时 <see cref="Document"/> 非 null 且 <see cref="Path"/> 是当前
/// 工作区路径；未命名空工作区/失败时两者均为 null，失败原因在
/// <see cref="Error"/>/<see cref="Message"/>，<see cref="Warnings"/> 不阻断启动。
/// <see cref="Imported"/> 只在本次启动真正完成旧布局导入时为 true。
/// </summary>
public sealed record WorkspaceStartupResolution(
    WorkspaceDocument? Document,
    string? Path,
    bool Imported,
    WorkspaceLoadError? Error,
    string? Message,
    IReadOnlyList<string> Warnings);

/// <summary>
/// 启动发现、旧布局导入与仲裁（设计 §5.4）。顺序固定且互斥：
/// 显式路径 → 默认工作区（存在即用，不导入）→ 已跳过 → 旧文件导入。
/// <para>
/// 约束：
/// <list type="bullet">
/// <item>旧 <c>layout.json</c>/<c>window-state.json</c> 只读；服务从不写、不删旧文件；</item>
/// <item>默认工作区存在但无效时保留原字节，返回结构化错误 + <c>DefaultWorkspaceInvalid</c>；</item>
/// <item>默认工作区只通过 <c>SaveNew</c> 创建（目标必须不存在），输给并发创建时改走加载；</item>
/// <item>导入步骤 4（写后重读）失败时删除本次新建目标，不写 marker；</item>
/// <item>marker 是辅助审计信息：写失败只降级为 warning，不回滚有效工作区；</item>
/// <item>每次 <see cref="Resolve"/> 最多提示一次；Skip 持久化 <c>skipped:true</c>。</item>
/// </list>
/// 所有存在性/读取/写入/删除都走注入的 <see cref="IWorkspaceFileSystem"/>，
/// 便于测试注入写入/重读失败与竞态。
/// </para>
/// </summary>
public sealed class WorkspaceImportService
{
    private const string DefaultWorkspaceInvalidWarning = "DefaultWorkspaceInvalid";
    private const string ImportSkippedWarning = "Import_Skipped";
    private const string ImportMarkerWriteFailedWarning = "ImportMarkerWriteFailed";

    private readonly WorkspacePaths _paths;
    private readonly WorkspaceFileStore _files;
    private readonly WorkspaceStore _store;
    private readonly IWorkspaceImportPrompt _prompt;
    private readonly Func<LegacyImportContext> _importContext;
    private readonly ILogger _logger;

    public WorkspaceImportService(
        WorkspacePaths paths,
        WorkspaceFileStore files,
        WorkspaceStore store,
        IWorkspaceImportPrompt prompt,
        Func<LegacyImportContext> importContext,
        ILogger logger)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _files = files ?? throw new ArgumentNullException(nameof(files));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _prompt = prompt ?? throw new ArgumentNullException(nameof(prompt));
        _importContext = importContext ?? throw new ArgumentNullException(nameof(importContext));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// 解析本次启动应打开的工作区（设计 §5.4 决策表）。显式路径失败不回退默认
    /// 路径、也不导入旧文件；默认工作区存在时无论有效与否都不导入。
    /// </summary>
    public WorkspaceStartupResolution Resolve(string? explicitPath, Window? owner)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return LoadExplicit(explicitPath);

        // 文件或目录都算“默认工作区已存在”：目录会由 Store 归类为 InvalidPath，
        // 绝不能把它当缺失后写入（那会因目标被目录占用而失败，或更糟地覆盖）。
        if (_files.FileSystem.FileExists(_paths.DefaultWorkspace)
            || _files.FileSystem.DirectoryExists(_paths.DefaultWorkspace))
        {
            return LoadDefaultExisting();
        }

        if (WasSkipped()) return Untitled();

        if (!_files.FileSystem.FileExists(_paths.LegacyLayout)
            && !_files.FileSystem.FileExists(_paths.LegacyWindowState))
        {
            return Untitled();
        }

        return TryImport(owner);
    }

    // ---------- 分支：显式路径 / 默认工作区 ----------

    private WorkspaceStartupResolution LoadExplicit(string path)
    {
        var loaded = _store.Load(path);
        return loaded.Document is null
            ? new WorkspaceStartupResolution(
                null, null, false, loaded.Error, loaded.Message, loaded.Warnings)
            : new WorkspaceStartupResolution(
                loaded.Document, path, false, null, null, loaded.Warnings);
    }

    private WorkspaceStartupResolution LoadDefaultExisting()
    {
        var loaded = _store.Load(_paths.DefaultWorkspace);
        if (loaded.Document is not null)
        {
            return new WorkspaceStartupResolution(
                loaded.Document, _paths.DefaultWorkspace, false, null, null, loaded.Warnings);
        }

        // 默认工作区存在但无效：保留原字节，不覆盖、不导入；每次启动最多一次 warning。
        var warnings = new List<string>(loaded.Warnings) { DefaultWorkspaceInvalidWarning };
        return new WorkspaceStartupResolution(
            null, null, false, loaded.Error ?? WorkspaceLoadError.Corrupt, loaded.Message, warnings);
    }

    private static WorkspaceStartupResolution Untitled() =>
        new(null, null, false, null, null, Array.Empty<string>());

    // ---------- 分支：导入 ----------

    private WorkspaceStartupResolution TryImport(Window? owner)
    {
        var layout = _files.Load(_paths.LegacyLayout);
        var windowState = _files.Load(_paths.LegacyWindowState);

        if (ToLegacyReadFailure(layout) is { } layoutFailure)
            return PromptRetryOrSkip(owner, layoutFailure.Error, layoutFailure.Message);
        if (ToLegacyReadFailure(windowState) is { } windowFailure)
            return PromptRetryOrSkip(owner, windowFailure.Error, windowFailure.Message);

        LegacyImportResult imported;
        try
        {
            imported = LegacyWorkspaceImporter.Import(
                layout.Json ?? string.Empty,
                windowState.Json ?? string.Empty,
                _importContext());
        }
        catch (LegacyImportException ex)
        {
            return PromptRetryOrSkip(owner, ex.Error, ex.Message);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException
            or InvalidOperationException or FormatException or ArgumentException
            or NotSupportedException)
        {
            // 映射器契约只抛 LegacyImportException；防御性兜底保证启动路径不裸崩。
            _logger.LogError(ex, "legacy workspace import failed unexpectedly");
            return PromptRetryOrSkip(owner, WorkspaceLoadError.Corrupt, ex.Message);
        }

        // 目标必须不存在：SaveNew 用 overwrite:false 原子创建。
        var saved = _store.SaveNew(imported.Document, _paths.DefaultWorkspace);
        if (saved.AlreadyExists)
            return LoadDefaultExisting(); // 检查后目标被创建：以已有工作区为准，不覆盖

        if (!saved.Ok)
        {
            // overwrite:false 的失败意味着本次没有创建目标（tmp 写失败或替换失败），
            // 因此不得删除目标——它可能属于并发的另一个进程。
            return new WorkspaceStartupResolution(
                null, null, false, MapSaveFailure(saved.Error), saved.Message, saved.Warnings);
        }

        // 步骤 4：重新读取新文件并校验；只有这一步成功才算“新文件有效”。
        var reread = _store.Load(_paths.DefaultWorkspace);
        if (reread.Document is null)
        {
            DeleteNewTarget();
            return new WorkspaceStartupResolution(
                null, null, false, reread.Error ?? WorkspaceLoadError.Corrupt,
                reread.Message, reread.Warnings);
        }

        var warnings = new List<string>(imported.Warnings);
        warnings.AddRange(reread.Warnings);

        // 步骤 5：marker 写失败只降级为 warning，有效工作区保留。
        if (!WriteMarker(skipped: false, workspacePath: _paths.DefaultWorkspace))
            warnings.Add(ImportMarkerWriteFailedWarning);

        return new WorkspaceStartupResolution(
            reread.Document, _paths.DefaultWorkspace, true, null, null, warnings);
    }

    private static (WorkspaceLoadError Error, string Message)? ToLegacyReadFailure(LoadResult result)
    {
        if (result.Kind is not { } kind || kind == WorkspaceFileError.Missing)
            return null;

        return (WorkspaceStore.MapLoadError(kind), result.Error ?? $"读取旧文件失败（{kind}）");
    }

    private WorkspaceStartupResolution PromptRetryOrSkip(
        Window? owner, WorkspaceLoadError error, string? message)
    {
        var reason = message ?? "旧布局无法导入";
        var choice = _prompt.Ask(
            "导入旧布局",
            $"检测到旧版布局，但无法导入：{reason}\n\n" +
            "选择“重试”将在下次启动时再次尝试；选择“跳过”将不再提示。",
            owner);

        if (choice == WorkspaceImportPromptChoice.Skip)
        {
            var warnings = new List<string> { ImportSkippedWarning };
            if (!WriteMarker(skipped: true, workspacePath: null))
                warnings.Add(ImportMarkerWriteFailedWarning);

            return new WorkspaceStartupResolution(null, null, false, error, message, warnings);
        }

        // Retry：本次启动保持未命名空工作区，不写 skipped 标记，下次启动再试；
        // 每次 Resolve 最多提示一次，绝不循环提问。
        return new WorkspaceStartupResolution(
            null, null, false, error, message, Array.Empty<string>());
    }

    /// <summary>删除本次导入新建的默认工作区（仅在写后重读失败时调用）。</summary>
    private void DeleteNewTarget()
    {
        try
        {
            if (_files.FileSystem.FileExists(_paths.DefaultWorkspace))
                _files.FileSystem.Delete(_paths.DefaultWorkspace);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            // 删除失败不改变“本次导入失败”的结论，但必须留下可诊断日志。
            _logger.LogWarning(
                ex, "failed to delete imported workspace after re-read failure: {Path}",
                _paths.DefaultWorkspace);
        }
    }

    // ---------- 已跳过标记 ----------

    private bool WasSkipped()
    {
        var marker = _files.Load(_paths.ImportMarker);
        if (marker.Json is null) return false;

        try
        {
            return JsonNode.Parse(marker.Json) is JsonObject root
                   && root["skipped"] is JsonValue value
                   && value.TryGetValue<bool>(out var skipped)
                   && skipped;
        }
        catch (JsonException)
        {
            // 损坏的 marker 视为缺失（设计中标记只是辅助信息），不得阻断启动。
            return false;
        }
    }

    /// <summary>
    /// 写导入完成标记。<c>skipped:true</c> 表示用户选择跳过，后续启动不再提示。
    /// 直接写目标路径（极小文件、非权威数据），失败返回 false 由调用方降级为 warning。
    /// </summary>
    private bool WriteMarker(bool skipped, string? workspacePath)
    {
        var sourcePaths = new JsonArray();
        if (_files.FileSystem.FileExists(_paths.LegacyLayout))
            sourcePaths.Add((JsonNode)_paths.LegacyLayout);
        if (_files.FileSystem.FileExists(_paths.LegacyWindowState))
            sourcePaths.Add((JsonNode)_paths.LegacyWindowState);

        var marker = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["importedAt"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["sourcePaths"] = sourcePaths,
            ["workspacePath"] = workspacePath,
            ["skipped"] = skipped,
        };

        try
        {
            var directory = Path.GetDirectoryName(_paths.ImportMarker);
            if (!string.IsNullOrEmpty(directory))
                _files.FileSystem.CreateDirectory(directory);

            _files.FileSystem.WriteAllBytes(
                _paths.ImportMarker,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(
                    marker.ToJsonString()));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            _logger.LogWarning(
                ex, "workspace import marker write failed: {Path}", _paths.ImportMarker);
            return false;
        }
    }

    private static WorkspaceLoadError MapSaveFailure(WorkspaceSaveError? error) => error switch
    {
        WorkspaceSaveError.InvalidPath => WorkspaceLoadError.InvalidPath,
        WorkspaceSaveError.Permission => WorkspaceLoadError.Permission,
        WorkspaceSaveError.Serialization => WorkspaceLoadError.Corrupt,
        _ => WorkspaceLoadError.IoError,
    };
}
