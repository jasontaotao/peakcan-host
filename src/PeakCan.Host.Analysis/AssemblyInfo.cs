using System.Runtime.CompilerServices;

// 迁移过渡：chat tool 的辅助类（SignalKeyResolver / NmToolOutput /
// NmEventPrivacy / J1939GapNotice 等）随工具契约一并从 App 迁到 Analysis，
// 但仍保持原有的 internal 可见性。App 程序集的实际名称是 `PeakCan.Host`
// （见 PeakCan.Host.App.csproj 的 <AssemblyName>），这里必须写程序集名而不是
// 项目/命名空间名，否则规则会静默失效。
[assembly: InternalsVisibleTo("PeakCan.Host")]
[assembly: InternalsVisibleTo("PeakCan.Host.App.Tests")]
