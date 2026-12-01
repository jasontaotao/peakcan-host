using System.IO;
using FluentAssertions;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using PeakCan.Host.App.Composition;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Bench;
using PeakCan.Host.App.Services.Scripting;
using PeakCan.Host.Infrastructure.Channel;
using PeakCan.Host.Infrastructure.Statistics;
using Xunit;

namespace PeakCan.Host.App.Tests.Services;

/// <summary>
/// 采集门的分类清单守卫。
/// <para>
/// 这条测试存在的理由：分类漏掉一个 sink，表现为「按了停止，那个面板还在动」——
/// 没有异常、没有日志，只有用户看得见的假停止。清单测试让「漏分类」在 CI 上变红。
/// </para>
/// <para>
/// 新增 sink 时必须二选一：归测量类就实现 <see cref="IMeasurementSink"/> 并加进
/// <see cref="KnownMeasurementSinks"/>；归诊断类就加进 <see cref="KnownDiagnosticSinks"/>。
/// 两边都不加 → 没有测试守它，但也不会假绿。
/// </para>
/// </summary>
public class MeasurementSinkClassificationTests
{
    private static readonly Type[] KnownMeasurementSinks =
        [typeof(TraceService), typeof(BusStatisticsCollector), typeof(DbcDecodeBackgroundService),
         typeof(J1939TpSinkAdapter), typeof(BenchFrameHub)];

    private static readonly Type[] KnownDiagnosticSinks =
        [typeof(RecordService), typeof(IsoTpSinkAdapter), typeof(CanApi)];

    public static TheoryData<Type> MeasurementSinkTypes()
    {
        var data = new TheoryData<Type>();
        foreach (var t in KnownMeasurementSinks) data.Add(t);
        return data;
    }

    public static TheoryData<Type> DiagnosticSinkTypes()
    {
        var data = new TheoryData<Type>();
        foreach (var t in KnownDiagnosticSinks) data.Add(t);
        return data;
    }

    [Theory]
    [MemberData(nameof(MeasurementSinkTypes))]
    public void Measurement_Sinks_Are_Marked(Type sinkType)
        => typeof(IMeasurementSink).IsAssignableFrom(sinkType).Should().BeTrue(
            $"{sinkType.Name} 属于测量类，必须实现 IMeasurementSink，否则停止采集后它还在更新");

    [Theory]
    [MemberData(nameof(DiagnosticSinkTypes))]
    public void Diagnostic_Sinks_Are_Not_Marked(Type sinkType)
        => typeof(IMeasurementSink).IsAssignableFrom(sinkType).Should().BeFalse(
            $"{sinkType.Name} 属于诊断类，不得实现 IMeasurementSink");

    /// <summary>
    /// 分类是 fail-open 的：新加的 sink 忘了实现 <see cref="IMeasurementSink"/>，
    /// 门关时它照样收帧，且没有任何报错。上面两条 Theory 只枚举「当前已知」的类型，
    /// 挡不住未来新增。这条扫描 <c>PeakCan.Host.App</c> 与
    /// <c>PeakCan.Host.Infrastructure</c> 两个程序集里的全部非抽象 IFrameSink 实现，
    /// 要求每一个都在下面两个已知清单里之一——漏分类时在这里变红。
    /// <para>
    /// 扫描范围是这两个程序集，不是全解决方案；新增第三个承载 sink 的程序集时，
    /// <see cref="Only_App_And_Cli_Reference_Infrastructure"/> 会先变红，提醒扩范围。
    /// </para>
    /// </summary>
    [Fact]
    public void Every_Frame_Sink_Is_Explicitly_Classified()
    {
        var known = KnownMeasurementSinks.Concat(KnownDiagnosticSinks).ToHashSet();

        var appAssembly = typeof(TraceService).Assembly;
        var infraAssembly = typeof(BusStatisticsCollector).Assembly;
        var implementers = appAssembly.GetTypes()
            .Concat(infraAssembly.GetTypes())
            .Where(t => t is { IsAbstract: false } && typeof(IFrameSink).IsAssignableFrom(t))
            .ToArray();

        var unclassified = implementers.Where(t => !known.Contains(t)).Select(t => t.FullName).ToArray();

        unclassified.Should().BeEmpty(
            "新增 IFrameSink 实现必须显式归类：测量类实现 IMeasurementSink 并加进 KnownMeasurementSinks，"
            + "诊断类加进 KnownDiagnosticSinks。两边都不加，门关时它会静默继续收帧（fail-open）");
    }

    /// <summary>
    /// 上面那条守卫只扫 App 与 Infrastructure 两个程序集。若将来有新项目引用
    /// PeakCan.Host.Infrastructure 并加了 IFrameSink 实现，它就扫不到——fail-open
    /// 洞会静默重现。这条钉住「引用 Infrastructure 的项目清单」，扩项目时在这里变红。
    /// </summary>
    [Fact]
    public void Only_App_And_Cli_Reference_Infrastructure()
    {
        var repoRoot = FindRepoRoot();
        var referencing = Directory.GetFiles(Path.Combine(repoRoot, "src"), "*.csproj",
                SearchOption.AllDirectories)
            .Where(f => !IsBuildOutput(f))
            .Where(f => File.ReadAllText(f).Contains("PeakCan.Host.Infrastructure.csproj",
                StringComparison.Ordinal))
            .Select(f => Path.GetFileNameWithoutExtension(f))
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        referencing.Should().Equal(["PeakCan.Host.App", "PeakCan.Host.Cli"],
            "新项目引用 Infrastructure 后，Every_Frame_Sink_Is_Explicitly_Classified 就扫不到它的 sink 了；"
            + "扩清单时请同步扩大那条守卫的扫描范围");

        // CLI 引用了 Infrastructure 但当前没有 sink；一旦加了，同样落在上面那条守卫的盲区里。
        // 判定用 Roslyn 语法树解析类型声明的基类列表，不认固定子串：`: IFrameSink` 只匹配
        // 「接口排基类列表第一位」，CLI 里若写 `class X : BackgroundService, IFrameSink`
        // 就会被静默放过（fail-open）。
        var cliSinks = FindFrameSinkDeclarations(Path.Combine(repoRoot, "src", "PeakCan.Host.Cli"),
            repoRoot);
        cliSinks.Should().BeEmpty(
            "CLI 里出现 IFrameSink 实现时，必须把它的程序集纳入分类守卫的扫描范围；命中位置：{0}",
            cliSinks.Length == 0 ? "（无）" : string.Join("; ", cliSinks));
    }

    /// <summary>
    /// 构建产物目录里的 csproj 不是真实项目。WPF 的 markup compiler 会在
    /// <c>obj/</c> 下生成 <c>PeakCan.Host.App_&lt;hash&gt;_wpftmp.csproj</c>（App.csproj 的完整副本，
    /// 含 Infrastructure 的 ProjectReference），构建结束才清理；构建中断或与 IDE 并发时，
    /// 残留文件会被扫到，让守卫假红。
    /// </summary>
    private static bool IsBuildOutput(string path)
    {
        var sep = Path.DirectorySeparatorChar;
        return path.Contains($"{sep}obj{sep}", StringComparison.OrdinalIgnoreCase)
            || path.Contains($"{sep}bin{sep}", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 扫描 <paramref name="sourceDirectory"/> 下的 .cs 文件，返回所有「基类列表里含
    /// IFrameSink」的类型声明位置（<c>相对路径:行号: 类型名</c>）。
    /// <para>
    /// 为什么用 Roslyn 语法树：子串 <c>": IFrameSink"</c> 只认接口排第一位，本仓服务型
    /// sink 都是 <c>: BackgroundService, IFrameSink</c>，CLI 照此写就会静默逃过守卫；
    /// 而手写词法剥离器要自己处理注释、各类字符串字面量、跨行基类列表、泛型约束，
    /// 任何一处漏掉都会造成误判。Roslyn 是真正的 C# 解析器，这些天然正确，
    /// 且它已在仓库依赖里（Infrastructure.Tests 在用）。
    /// </para>
    /// <para>
    /// 为什么不直接反射 CLI 程序集：本测试项目没有引用 PeakCan.Host.Cli，
    /// 而让 App.Tests 依赖 CLI 可执行工程方向别扭。语法树解析不需要加载程序集。
    /// </para>
    /// </summary>
    private static string[] FindFrameSinkDeclarations(string sourceDirectory, string repoRoot)
    {
        var hits = new List<string>();
        var files = Directory.GetFiles(sourceDirectory, "*.cs", SearchOption.AllDirectories)
            .Where(f => !IsBuildOutput(f))
            .OrderBy(f => f, StringComparer.Ordinal);

        foreach (var file in files)
        {
            var root = CSharpSyntaxTree.ParseText(File.ReadAllText(file)).GetRoot();
            foreach (var decl in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
            {
                if (decl.BaseList is null) continue;
                if (!decl.BaseList.Types.Any(t => RightmostName(t.Type) == "IFrameSink")) continue;

                var line = decl.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                hits.Add($"{Path.GetRelativePath(repoRoot, file)}:{line}: {decl.Identifier.Text}");
            }
        }

        return [.. hits];
    }

    /// <summary>
    /// 取类型名的最右一段：<c>IFrameSink</c>、<c>Channel.IFrameSink</c>、
    /// <c>PeakCan.Host.Infrastructure.Channel.IFrameSink</c> 都返回 <c>IFrameSink</c>；
    /// 泛型 <c>IFoo&lt;IFrameSink&gt;</c> 返回 <c>IFoo</c>（不会误命中）。
    /// </summary>
    private static string? RightmostName(TypeSyntax type) => type switch
    {
        IdentifierNameSyntax id => id.Identifier.ValueText,
        QualifiedNameSyntax q => RightmostName(q.Right),
        AliasQualifiedNameSyntax a => RightmostName(a.Name),
        _ => null,
    };

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PeakCan.Host.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("找不到 PeakCan.Host.slnx");
    }
}
