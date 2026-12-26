using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using System.Windows;

namespace PeakCan.Host.App.Services.Ui;

/// <summary>
/// P0-2: single home for the 5 secondary-window lifecycles (Trace Viewer /
/// UDS / ECU Script Editor / Multi-frame / HIL) and the Window-menu
/// registry. Replaces the per-ViewModel cache fields (which previously
/// diverged — e.g. Multi-frame had two independent windows via the AppShell
/// vs SendView entries).
/// <para>
/// <c>Show(key, factory)</c> owns cache + factory + Closed-reset + the
/// OpenWindows registry + Owner assignment. It preserves the legacy split
/// where callers decide when to show a newly-created window, while
/// <see cref="Open(WindowKey, Func{Window})"/> provides an atomic show-and-activate
/// path for new call sites. The window entry's
/// <see cref="WindowEntry.ActivateCommand"/> routes back through
/// <see cref="Activate(WindowKey)"/>, which re-shows/activates the cached
/// window without duplicating lifecycle logic.
/// </para>
/// </summary>
public sealed partial class WindowHostService
{
    private readonly Dictionary<WindowKey, Window> _cache = new();
    private readonly Dictionary<WindowKey, Func<Window>> _factories = new();
    private readonly Dictionary<WindowKey, WindowEntry> _entries = new();
    private readonly ConditionalWeakTable<Window, ClosedMarker> _closedWindows = new();
    private readonly ObservableCollection<WindowEntry> _openWindows = new();
    private readonly ObservableCollection<WindowEntry> _knownWindows = new();
    private readonly ObservableCollection<WindowEntry> _recentWindows = new();
    private readonly WindowStateStore? _stateStore;
    private const int MaxRecentWindows = 8;

    /// <summary>DI ctor. <paramref name="stateStore"/> is optional so unit
    /// tests build the host without persistence; production always wires it
    /// (geometry restore on Show + save on Closed for secondary windows).</summary>
    public WindowHostService(WindowStateStore? stateStore = null)
    {
        _stateStore = stateStore;
    }

    /// <summary>Live registry of open secondary windows, bound by the
    /// Window menu. Mutations happen on the UI thread.</summary>
    public ObservableCollection<WindowEntry> OpenWindows => _openWindows;

    /// <summary>
    /// All window surfaces that have been opened in this process. Closed entries
    /// remain here so the command palette can offer a one-click reopen action.
    /// </summary>
    public ObservableCollection<WindowEntry> KnownWindows => _knownWindows;

    /// <summary>Recently closed surfaces, newest first.</summary>
    public ObservableCollection<WindowEntry> RecentWindows => _recentWindows;

    /// <summary>
    /// Return the cached window for <paramref name="key"/> if it is still
    /// alive; otherwise build one via <paramref name="factory"/>, cache it,
    /// wire Closed/Activated/Deactivated, assign Owner (MainWindow), and
    /// register a Window menu entry. The caller decides when to show it.
    /// </summary>
    public Window? Show(WindowKey key, Func<Window> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);

        _factories[key] = factory;

        if (_cache.TryGetValue(key, out var cached) && IsAlive(cached))
        {
            var cachedEntry = EnsureEntry(key);
            if (cached.IsActive)
                cachedEntry.SetState(WindowEntryState.Active);
            else
                cachedEntry.SetState(cached.IsVisible
                    ? WindowEntryState.Visible
                    : WindowEntryState.Hidden);
            return cached;
        }

        var win = factory();
        ArgumentNullException.ThrowIfNull(win);
        _cache[key] = win;

        var entry = EnsureEntry(key);
        entry.SetState(WindowEntryState.Hidden);
        AddOpenEntry(entry);
        _recentWindows.Remove(entry);

        win.Closed += (_, _) =>
        {
            _closedWindows.GetValue(win, static _ => new ClosedMarker());
            if (!_cache.TryGetValue(key, out var current)
                || !ReferenceEquals(current, win))
            {
                // A stale window can finish its close callback after a new
                // instance has already replaced it. Never let the old event
                // tear down the new entry.
                return;
            }
            if (_stateStore is not null && _stateStore.IsPersisted(key))
            {
                SaveState(win, key, _stateStore);
            }
            _cache.Remove(key);
            entry.SetState(WindowEntryState.Closed);
            _openWindows.Remove(entry);
            AddRecentEntry(entry);
        };
        win.Activated += (_, _) => SetActive(key, true);
        win.Deactivated += (_, _) => SetActive(key, false);

        // P0-5: restore only the global shell geometry here. Workspace-owned
        // surfaces are persisted by the workspace document and must not be
        // written back into the global window-state file.
        if (_stateStore is not null && _stateStore.IsPersisted(key))
        {
            ApplyStoredState(win, key, _stateStore);
        }

        // No IsAlive check on a freshly-built window. A factory may return a
        // window that has not entered the WPF window collection yet. If a
        // factory ever returns an already-closed window, the stale cache entry
        // self-heals on the next Show because the weak Closed marker is set.

        // Owner is centralized here so closing AppShell cascade-closes the
        // secondary window (v3.9.1 Bug #1 pattern). Defensive null/self
        // check: Application.Current is null in unit tests.
        if (Application.Current?.MainWindow is { } owner && owner != win)
        {
            win.Owner = owner;
        }

        return win;
    }

    /// <summary>
    /// P0: atomically resolve the factory, create/reuse the window, show it and
    /// bring it to the foreground. Callers no longer need to reproduce the
    /// fragile Show/Activate split.
    /// </summary>
    public Window Open(WindowKey key, Func<Window> factory)
    {
        var win = Show(key, factory)
            ?? throw new InvalidOperationException($"Unable to create window '{key}'");
        ShowAndActivate(win);
        return win;
    }

    /// <summary>
    /// Bring a cached window to the front. If the user closed it, the last
    /// registered factory is reused so the Window menu remains a real reopen
    /// entry. Unknown keys are a silent no-op for backwards compatibility.
    /// </summary>
    public void Activate(WindowKey key)
    {
        if (!_cache.TryGetValue(key, out var win) || !IsAlive(win))
        {
            if (!_factories.TryGetValue(key, out var factory)) return;
            win = Show(key, factory);
        }

        if (win is null) return;
        ShowAndActivate(win);
    }

    /// <summary>Close a cached window and update its menu lifecycle state.</summary>
    public void Close(WindowKey key)
    {
        if (_cache.TryGetValue(key, out var win) && IsAlive(win))
        {
            win.Close();
            return;
        }

        if (_entries.TryGetValue(key, out var entry))
            entry.SetState(WindowEntryState.Closed);
    }

    /// <summary>P0-5: apply persisted geometry to <paramref name="win"/>,
    /// clamped to the virtual screen (multi-monitor unplug safety). Used by
    /// <see cref="Show"/> for secondary windows and by AppShell at startup.
    /// No-op when the store has no entry for <paramref name="key"/>.</summary>
    public static void ApplyStoredState(Window win, WindowKey key, WindowStateStore store)
    {
        var state = store.Get(key);
        if (state is null) return;
        if (state.Width > 0 && state.Height > 0)
        {
            win.Width = state.Width;
            win.Height = state.Height;
        }
        win.Left = state.Left;
        win.Top = state.Top;
        if (Enum.TryParse<WindowState>(state.State, ignoreCase: true, out var ws)
            && ws != WindowState.Minimized)
        {
            win.WindowState = ws;
        }
        ClampToVirtualScreen(win);
    }

    /// <summary>P0-5: capture <paramref name="win"/>'s current geometry and
    /// persist it under <paramref name="key"/>.</summary>
    public static void SaveState(Window win, WindowKey key, WindowStateStore store) =>
        store.Set(key, new WindowStateDto(
            win.Left, win.Top, win.Width, win.Height, win.WindowState.ToString()));

    private static void ClampToVirtualScreen(Window win)
    {
        var vsLeft = SystemParameters.VirtualScreenLeft;
        var vsTop = SystemParameters.VirtualScreenTop;
        var vsWidth = SystemParameters.VirtualScreenWidth;
        var vsHeight = SystemParameters.VirtualScreenHeight;
        var maxLeft = vsLeft + vsWidth - Math.Min(win.Width, vsWidth);
        var maxTop = vsTop + vsHeight - Math.Min(win.Height, vsHeight);
        if (win.Left < vsLeft || win.Left > maxLeft)
            win.Left = Math.Clamp(win.Left, vsLeft, Math.Max(vsLeft, maxLeft));
        if (win.Top < vsTop || win.Top > maxTop)
            win.Top = Math.Clamp(win.Top, vsTop, Math.Max(vsTop, maxTop));
    }

    /// <summary>Test seam + cross-flow access (e.g. SaveSessionAsync reads the
    /// Trace Viewer window's DataContext): the currently cached window for
    /// <paramref name="key"/>, or null if never opened / already closed.</summary>
    internal Window? GetCached(WindowKey key) =>
        _cache.TryGetValue(key, out var win) ? win : null;

    /// <summary>Test seam for lifecycle reopen assertions.</summary>
    internal Window? GetCachedForTest(WindowKey key) => GetCached(key);

    /// <summary>Test seam + Activated/Deactivated wiring target: flips the
    /// menu entry's check-state. Internal — visible to App.Tests.</summary>
    internal void SetActive(WindowKey key, bool value)
    {
        if (_entries.TryGetValue(key, out var entry))
        {
            if (value)
            {
                entry.SetState(WindowEntryState.Active);
            }
            else if (_cache.TryGetValue(key, out var win) && IsAlive(win))
            {
                entry.SetState(win.IsVisible
                    ? WindowEntryState.Visible
                    : WindowEntryState.Hidden);
            }
            else
            {
                entry.SetState(WindowEntryState.Closed);
            }
        }
    }

    private WindowEntry EnsureEntry(WindowKey key)
    {
        if (_entries.TryGetValue(key, out var entry)) return entry;

        entry = new WindowEntry(this, key, DisplayNameOf(key), "独立窗口", IconGlyphOf(key));
        _entries[key] = entry;
        _knownWindows.Add(entry);
        return entry;
    }

    private void AddOpenEntry(WindowEntry entry)
    {
        if (!_openWindows.Contains(entry)) _openWindows.Add(entry);
    }

    private void AddRecentEntry(WindowEntry entry)
    {
        _recentWindows.Remove(entry);
        _recentWindows.Insert(0, entry);
        while (_recentWindows.Count > MaxRecentWindows)
            _recentWindows.RemoveAt(_recentWindows.Count - 1);
    }

    private static void ShowAndActivate(Window win)
    {
        if (!win.IsVisible) win.Show();
        win.Activate();
    }

    /// <summary>
    /// WPF has no public IsClosed. Closed events mark the instance in a weak
    /// table, so a not-yet-shown window is still treated as alive and closed
    /// windows do not remain strongly referenced by the host.
    /// </summary>
    private bool IsAlive(Window win) => !_closedWindows.TryGetValue(win, out _);

    private sealed class ClosedMarker { }

    private static string DisplayNameOf(WindowKey key) => key switch
    {
        WindowKey.AppShell => "主窗口",
        WindowKey.MultiFrame => "批量发送",
        WindowKey.BenchPanel => "台架面板",
        _ => key.ToString(),
    };

    private static string IconGlyphOf(WindowKey key) => key switch
    {
        WindowKey.AppShell => "\uE713",
        WindowKey.MultiFrame => "\uE710",
        WindowKey.BenchPanel => "\uE8A5",
        _ => "",
    };
}
