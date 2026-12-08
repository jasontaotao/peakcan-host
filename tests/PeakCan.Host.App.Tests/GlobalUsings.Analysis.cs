// 迁移过渡：WatchedSignalRow / WatchedSignalGroup 已移到 Analysis，
// 测试工程经 App 的传递引用解析这些类型；统一在此引入，避免逐文件改 using。
global using PeakCan.Host.Analysis.ViewModels;
global using PeakCan.Host.Analysis.ChatTools;
global using PeakCan.Host.Analysis.Dbc;
global using PeakCan.Host.Analysis.J1939;
global using PeakCan.Host.Analysis.Nm;
