using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.HIL.Core.HIL;
using PeakCan.Host.Core.HIL.Contracts;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class HilViewModel
{
    public sealed class ChannelBindingRow(
        string name, string? initial, string summary, IReadOnlyList<HardwareChannelOption> choices,
        Action changed, string? suiteDbcPath = null, string? dbcPathOverride = null) : ObservableObject
    {
        private string? _selected = initial;
        private string? _dbcPathOverride = string.IsNullOrWhiteSpace(dbcPathOverride) ? null : dbcPathOverride;
        public string SuiteName { get; } = name;
        public string? SuiteDbcPath { get; } = suiteDbcPath;
        public IReadOnlyList<HardwareChannelOption> Choices { get; } = choices;
        public string Handle => SelectedHandle ?? "未绑定";
        public string? DbcPathOverride
        {
            get => _dbcPathOverride;
            set
            {
                if (!SetProperty(ref _dbcPathOverride, value)) return;
                OnPropertyChanged(nameof(EffectiveDbcPath));
                OnPropertyChanged(nameof(IsOverrideActive));
                OnPropertyChanged(nameof(DbcSourceLabel));
                OnPropertyChanged(nameof(Detail));
                changed();
            }
        }
        public string? EffectiveDbcPath =>
            IsOverrideActive ? DbcPathOverride : SuiteDbcPath;
        // 界面覆盖只在 Hardware 多通道模式生效，其他模式回退为套件/全局绑定。
        public bool IsOverrideActive => IsHardwareModeForRow && !string.IsNullOrWhiteSpace(DbcPathOverride);
        public string DbcSourceLabel =>
            IsOverrideActive ? "界面覆盖" :
            !string.IsNullOrWhiteSpace(DbcPathOverride) && !IsHardwareModeForRow ? "非硬件模式忽略" :
            !string.IsNullOrWhiteSpace(SuiteDbcPath) ? "套件声明" : "跟随默认";
        public string EffectiveDbcPathDisplay => EffectiveDbcPath ?? "";
        internal bool IsHardwareModeForRow { get; set; }

        internal void RefreshHardwareMode(bool isHardwareMultiChannel)
        {
            if (IsHardwareModeForRow == isHardwareMultiChannel) return;
            IsHardwareModeForRow = isHardwareMultiChannel;
            OnPropertyChanged(nameof(EffectiveDbcPath));
            OnPropertyChanged(nameof(IsOverrideActive));
            OnPropertyChanged(nameof(DbcSourceLabel));
            OnPropertyChanged(nameof(Detail));
            OnPropertyChanged(nameof(EffectiveDbcPathDisplay));
        }
        public string Detail => SelectedHandle is null
            ? $"未绑定（端口缺失或已连接通道不足） · {summary}"
            : $"{summary} · DBC: {DbcSourceLabel}";
        public string? SelectedHandle
        {
            get => _selected;
            set
            {
                if (!SetProperty(ref _selected, value)) return;
                OnPropertyChanged(nameof(Handle));
                OnPropertyChanged(nameof(Detail));
                changed();
            }
        }
    }

    private sealed record BindingTarget(ChannelDeclaration? Declaration, ConnectedChannel Port);
    private string? _bindingSuite;
    private IReadOnlyList<ChannelDeclaration> _declarations = [];
    private IReadOnlyList<ConnectedChannel> _ports = [];
    private BindingTarget[]? _confirmed;
    private string? _declarationError;
    private bool _hasOfferedPort;

    [ObservableProperty] private string _channelBindingHint = "";
    public bool CanEditChannelBindings => !IsRunning && !IsTrialing;

    private static string PortKey(ConnectedChannel port) =>
        (port.Handle & PcanHandleConstants.ZlgVendorFlag) != 0
            ? $"0x{port.Handle:X}"
            : $"USB{port.Handle - PcanHandleConstants.PeakUsbBase}";

    // 句柄会被复用。除硬件参数外还要核对当前连接实例，单纯列表重排不影响映射。
    private static bool SameTarget(BindingTarget a, BindingTarget b) =>
        a.Declaration == b.Declaration && a.Port == b.Port &&
        ReferenceEquals(a.Port.Channel, b.Port.Channel);

    // 首次提供默认端口。之后端口消失或句柄被另一实例复用时，等待用户重新选择。
    private string ResolveHardwareSelection(string? previous, IReadOnlyList<ConnectedChannel> connected)
    {
        if (connected.Count == 0) return "";
        var initial = !_hasOfferedPort;
        _hasOfferedPort = true;
        if (string.IsNullOrEmpty(previous)) return initial ? PortKey(connected[0]) : "";
        var port = connected.FirstOrDefault(p => PortKey(p) == previous);
        if (port is null) return "";
        var old = _ports.FirstOrDefault(p => PortKey(p) == previous);
        return old is null || SameTarget(new(null, old), new(null, port)) ? previous : "";
    }

    private void RefreshChannelBindings(List<ChannelDeclaration>? declared, IReadOnlyList<ConnectedChannel> connected)
    {
        var sameSuite = string.Equals(SuitePath, _bindingSuite, StringComparison.OrdinalIgnoreCase);
        if (!sameSuite) _confirmed = null;
        var changedPorts = _confirmed is null ? [] : _ports.Select(p => p.Handle)
            .Except(connected.Select(p => p.Handle)).Concat(connected.Select(p => p.Handle)
                .Except(_ports.Select(p => p.Handle))).ToArray();
        _bindingSuite = SuitePath;
        _ports = connected;
        _declarations = declared ?? [];
        _declarationError = null;
        if (declared is null && !string.IsNullOrWhiteSpace(SuitePath))
            _declarationError = "无法读取套件通道声明，请核对套件文件。";
        else if (_declarations.Any(d => string.IsNullOrWhiteSpace(d.Name)))
            _declarationError = "套件含空通道名，请先在 Studio 修正。";
        else if (_declarations.GroupBy(d => d.Name, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1) is { } duplicate)
            _declarationError = $"套件通道名 {duplicate.Key} 重复，请先在 Studio 修正。";
        else if (_ports.GroupBy(c => c.Handle).FirstOrDefault(g => g.Count() > 1) is { } conflict)
            _declarationError = $"物理端口 0x{conflict.Key:X} 重复，无法识别连接。";

        var previous = ChannelBindings.ToDictionary(row => row.SuiteName, row => row.SelectedHandle, StringComparer.Ordinal);
        // 只在同一套件内保留本会话的界面覆盖 DBC，避免确认/刷新连接后丢失或切换套件后同名通道沿用旧覆盖。
        var previousOverrides = sameSuite
            ? ChannelBindings
                .Where(row => !string.IsNullOrWhiteSpace(row.DbcPathOverride))
                .ToDictionary(row => row.SuiteName, row => row.DbcPathOverride!, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        ChannelBindings.Clear();
        if (IsMultiChannelSuite && _declarationError is null)
        {
            var choices = AvailableChannels.ToArray();
            for (var i = 0; i < _declarations.Count; i++)
            {
                var d = _declarations[i];
                // 仅首次展示时按顺序建议。端口失联时不代选其他设备。
                var key = sameSuite && previous.TryGetValue(d.Name, out var old)
                    ? old : i < choices.Length ? choices[i].Handle : null;
                if (!choices.Any(c => c.Handle == key)) key = null;
                ChannelBindings.Add(new(d.Name, key, FormatBindingDetail(d).Trim(), choices, OnMappingEdited, d.DbcPath,
                    previousOverrides.GetValueOrDefault(d.Name)) { IsHardwareModeForRow = IsHardwareMultiChannel });
            }
        }
        NotifyRowOverridesChanged();
        ValidateMapping();
        if (_confirmed is not null && changedPorts.Length > 0)
        {
            _confirmed = null;
            ValidateMapping();
            var ports = string.Join("、", changedPorts.Select(id => $"0x{id:X}"));
            ChannelBindingHint = $"连接列表变更（{ports}），请重新确认映射。";
        }
    }

    private void OnMappingEdited()
    {
        NotifyRowOverridesChanged();
        _confirmed = null;
        ValidateMapping();
        QueuePreflight();
    }

    private BindingTarget[]? ResolveMapping(out string issue)
    {
        issue = _declarationError ?? "";
        if (_declarationError is not null || !IsMultiChannelSuite || ChannelBindings.Count != _declarations.Count)
            return null;
        var targets = new BindingTarget[_declarations.Count];
        var used = new Dictionary<ushort, string>();
        for (var i = 0; i < targets.Length; i++)
        {
            var declaration = _declarations[i];
            var key = ChannelBindings[i].SelectedHandle;
            var port = _ports.FirstOrDefault(p => PortKey(p) == key);
            if (port is null || port.Channel is { IsConnected: false })
            {
                issue = $"{declaration.Name} 未绑定或已断开，请选择已连接的端口。";
                return null;
            }
            if (!used.TryAdd(port.Handle, declaration.Name))
            {
                issue = $"{used[port.Handle]} 与 {declaration.Name} 重复使用端口 {key}。";
                return null;
            }
            targets[i] = new(declaration, port);
        }
        return targets;
    }

    private void ValidateMapping()
    {
        var proposed = ResolveMapping(out var issue);
        if (proposed is null) _confirmed = null;
        else if (_confirmed is { } prior)
        {
            var changed = proposed.Where((target, i) => i >= prior.Length || !SameTarget(target, prior[i]))
                .Select(target => target.Declaration!.Name).ToArray();
            if (changed.Length > 0 || prior.Length != proposed.Length)
            {
                _confirmed = null;
                var affected = changed.Length == 0 ? "套件" : string.Join("、", changed);
                issue = $"{affected} 的通道配置已变更，请重新确认映射。";
            }
        }
        ChannelBindingHint = issue.Length != 0 || !IsMultiChannelSuite ? issue
            : _confirmed is null ? "请核对每条总线的实际端口并确认映射。" : "映射已确认，试运行和正式执行使用相同端口。";
        RunCommand.NotifyCanExecuteChanged();
        TrialRunEnvironmentCommand.NotifyCanExecuteChanged();
        RerunFailedCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(RunDisabledReason));
    }

    [RelayCommand]
    private void ConfirmChannelBindings()
    {
        if (!CanEditChannelBindings) return;
        var shown = ResolveMapping(out _);
        RefreshAvailableChannels();
        var latest = ResolveMapping(out _);
        if (shown is null || latest is null) return;
        if (shown.Length != latest.Length || !shown.Zip(latest, SameTarget).All(same => same))
        {
            _confirmed = null;
            ChannelBindingHint = "设备或套件已变更，请核对后重新确认。";
            return;
        }
        _confirmed = latest;
        ValidateMapping();
    }

    private bool HardwareMappingReady => _declarationError is null &&
        (IsMultiChannelSuite ? _confirmed is not null : !string.IsNullOrEmpty(HardwareChannel));

    private bool IsHardwareMultiChannel => SelectedMode == HilMode.Hardware && IsMultiChannelSuite;

    private void NotifyRowOverridesChanged()
    {
        foreach (var row in ChannelBindings)
            row.RefreshHardwareMode(IsHardwareMultiChannel);
    }

    // 命令可被快捷键、重跑和测量协调器直接调用，执行入口必须再次核对现场。
    private bool TryPrepareHardware(out BindingTarget[] targets, out string error)
    {
        targets = [];
        var wasMulti = IsMultiChannelSuite;
        var selected = HardwareChannel;
        RefreshAvailableChannels();
        error = ChannelBindingHint;
        if (_declarationError is not null) return false;
        if (IsMultiChannelSuite)
        {
            if (_confirmed is null) return false;
            targets = _confirmed;
            return true;
        }
        if (wasMulti)
        {
            error = "套件通道声明已变化，请重新加载套件。";
            return false;
        }
        if (_connectedChannels is null)
        {
            HardwareChannel = selected;
            return true;
        }
        var port = _ports.FirstOrDefault(p => PortKey(p) == HardwareChannel);
        if (port is null || (!string.IsNullOrEmpty(selected) && selected != HardwareChannel))
        {
            error = "所选端口已断开，请重新选择已连接的通道。";
            return false;
        }
        targets = [new(_declarations.Count == 0 ? null : _declarations[0], port)];
        return true;
    }

    private ChannelConfig[]? BuildHardwareChannels(BindingTarget[] targets)
    {
        if (targets.Length == 0 || targets[0].Declaration is null) return null;
        return targets.Select(target =>
        {
            var d = target.Declaration!;
            var c = target.Port;
            var row = ChannelBindings.FirstOrDefault(item => item.SuiteName == d.Name);
            var dbcPath = row is { IsOverrideActive: true } ? row.DbcPathOverride : d.DbcPath;
            return new ChannelConfig(d.Name, $"0x{c.Handle:X}", c.BaudRate, c.Fd, dbcPath,
                d.UdsRequestId, d.UdsResponseId);
        }).ToArray();
    }

    private async Task<TrialChannelContext[]> BuildTrialChannelsAsync(BindingTarget[] targets, CancellationToken ct)
    {
        if (targets.Length == 0 || targets.Any(t => t.Port.Channel is null)) return [];
        var path = DbcPath;
        // 在主线程取通道行覆盖快照，避免在后台线程访问绑定集合。
        var rows = ChannelBindings.ToDictionary(row => row.SuiteName,
            row => row.IsOverrideActive ? row.DbcPathOverride : null, StringComparer.Ordinal);
        return await Task.Run(() =>
        {
            var global = TryLoadDbc(path);
            return targets.Select(t =>
            {
                ct.ThrowIfCancellationRequested();
                var name = t.Declaration?.Name ?? t.Port.Name;
                var local = rows.TryGetValue(name, out var rowPath) && !string.IsNullOrWhiteSpace(rowPath)
                    ? rowPath
                    : t.Declaration?.DbcPath;
                var dbc = local is { Length: > 0 } localPath ? TryLoadDbc(localPath) : global;
                return new TrialChannelContext(name, t.Port.Name, t.Port.Channel!, dbc);
            }).ToArray();
        }, ct);
    }
}
