using System.ComponentModel;
using System.Diagnostics;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class ReplayViewModel
{
    // Flow B: PlaybackEvents (v1.4.0 MINOR Task 4 + v1.4.2 PATCH Item 3 + v3.7.0 MINOR Chunk 2 + v3.9.2 PATCH H1 + v3.14.0 MINOR A2/A3 + earlier).
    // 5 IReplayService event handlers (FrameEmitted / PlaybackEnded / LoopRewound + 2 derived)
    // + 1 IDisposable.Dispose + 1 RecentSessionsService INPC handler.
    // All share SynchronizationContext-marshalling pattern (event arrives on timer thread,
    // posted to UI thread) plus Dispose unsubscribes the same handlers. Sister of W14 D2
    // lifecycle-cluster pattern (lifecycle primitives stay coupled in one partial).
    //
    // Cross-flow callers (partial-class visible):
    //   - OnFrameEmitted/OnPlaybackEnded/OnLoopRewound reassign CurrentTimestamp/ErrorMessage/StatusMessage
    //     ([ObservableProperty] fields in main, CommunityToolkit.Mvvm source generator emits setters)
    //   - OnPlaybackEnded invokes IsPlaying ([ObservableProperty] field in main)
    //   - ApplyPlaybackEnded reads e.Error (PlaybackEndedEventArgs arg)
    //   - Dispose unsubscribes _service.LoopRewound/FrameEmitted/PlaybackEnded + _recentSessions.PropertyChanged
    //     (all 3 fields are in main, partial-class visible)

    /// <summary>
    /// v3.14.0 MINOR A3: handler for <see cref="RecentSessionsService"/>'s
    /// INPC. Promoted from a lambda in the ctor so Dispose can cancel
    /// the subscription. Lambdas are not referenceable from -= and
    /// would otherwise pin this VM to the singleton's lifetime.
    /// </summary>
    private void OnRecentSessionsPropertyChanged(object? sender, PropertyChangedEventArgs e)
        => RefreshRecentEntries();

    /// <summary>
    /// FrameEmitted is invoked on the timer callback thread. We Post the
    /// timestamp update to the captured <see cref="SynchronizationContext"/>
    /// so the binding writes occur on the UI thread. Without this, WPF
    /// throws on cross-thread collection / DP access.
    /// <para>
    /// v3.18.1 PATCH (BLF playback UI freeze fix): a real Vector BLF emits
    /// ~742 frames/s (high-load CAN). Posting once per frame drowns the
    /// UI dispatcher in CurrentTimestamp rewrites (742 slider redraws/s)
    /// and the app freezes ~0.26s in. Now the latest timestamp is tracked
    /// in <c>_latestFrameTimestamp</c> (no INPC) and the UI marshal is
    /// coalesced to ~30fps via a <see cref="Stopwatch"/> tick window. The
    /// final position still lands via <see cref="ApplyPlaybackEnded"/>'s
    /// flush on EOF, so the slider thumb ends at the true last frame.
    /// </para>
    /// </summary>
    private void OnFrameEmitted(ReplayFrame frame)
    {
        _outputSession?.OnFrameEmitted(frame);
        _latestFrameTimestamp = frame.Timestamp;
        if (_syncContext is not null)
        {
            // v3.18.1: throttle. Coalesce Posts to ~UiUpdateFps. The first
            // Post always fires (_lastUiPostTicks starts at 0); subsequent
            // ones within the window are dropped — the next frame outside
            // the window carries the freshest _latestFrameTimestamp, so no
            // position is lost, only intermediate redraws.
            long now = Stopwatch.GetTimestamp();
            long interval = (long)(Stopwatch.Frequency / UiUpdateFps);
            if (now - _lastUiPostTicks < interval)
            {
                return;
            }
            _lastUiPostTicks = now;
            _syncContext.Post(_ => CurrentTimestamp = _latestFrameTimestamp, null);
        }
        else
        {
            // Test path: no SynchronizationContext. Direct set is safe
            // because tests don't pump the dispatcher — they assert on
            // the value immediately after raising the event. Still bypass
            // the throttle (tests need every value observable).
            CurrentTimestamp = frame.Timestamp;
        }
    }

    /// <summary>
    /// v1.4.2 PATCH Item 3: invoked on the timer callback thread when
    /// playback ends (EOF or sink failure). Surfaces sink failures in
    /// <see cref="ErrorMessage"/>; on normal EOF, just resets
    /// <see cref="IsPlaying"/>. Marshals to the captured
    /// <see cref="SynchronizationContext"/> like <see cref="OnFrameEmitted"/>.
    /// </summary>
    private void OnPlaybackEnded(object? sender, PlaybackEndedEventArgs e)
    {
        if (sender is IReplayService source && !ReferenceEquals(source, _service)) return;
        if (e.Error is null) _outputSession?.CompletePlayback();
        else _outputSession?.Revoke(notifyFailure: false);
        if (_syncContext is not null)
        {
            _syncContext.Post(_ => ApplyPlaybackEnded(e), null);
        }
        else
        {
            // Test path: no SynchronizationContext. Direct call is safe
            // because tests assert on the state immediately after the event.
            ApplyPlaybackEnded(e);
        }
    }

    private void ApplyPlaybackEnded(PlaybackEndedEventArgs e)
    {
        if (e.Error is not null)
        {
            ErrorMessage = $"Replay aborted: {e.Error.Message}";
        }
        // v3.18.1 PATCH: flush the throttled timestamp on end so the slider
        // thumb lands at the true final position even if the last emitted
        // frame was inside a throttle drop window (would otherwise leave the
        // cursor mid-way on EOF).
        CurrentTimestamp = _latestFrameTimestamp;
        // Whether the end was normal (EOF) or error, stop playing.
        IsPlaying = false;
    }

    /// <summary>
    /// v3.9.2 PATCH H1: handler for
    /// <see cref="IReplayService.LoopRewound"/>. Surfaced via
    /// <see cref="StatusMessage"/> so the user sees the rewind happen
    /// during A/B loop playback. Fired on the timer-callback thread —
    /// marshal to <see cref="SynchronizationContext"/> like the
    /// sibling <see cref="OnFrameEmitted"/> / <see cref="OnPlaybackEnded"/>
    /// handlers.
    /// </summary>
    private void OnLoopRewound(object? sender, LoopRegionRewoundEventArgs e)
    {
        if (_syncContext is not null)
        {
            _syncContext.Post(_ => StatusMessage = $"Rewind: loop region ({e.Start:F2}s - {e.End:F2}s)", null);
        }
        else
        {
            // Test path: no SynchronizationContext. Direct call is safe
            // because tests assert on the state immediately after the event.
            StatusMessage = $"Rewind: loop region ({e.Start:F2}s - {e.End:F2}s)";
        }
    }

    /// <summary>
    /// Task 6 (工作区 staged 恢复): 单一订阅点。构造与 CommitStaged 都调用它，
    /// 保证 swap 后三个事件恰好各订阅一次。
    /// </summary>
    private void AttachServiceEvents(IReplayService service)
    {
        service.FrameEmitted += OnFrameEmitted;
        service.PlaybackEnded += OnPlaybackEnded;
        service.LoopRewound += OnLoopRewound;
    }

    /// <summary>
    /// Task 6: 单一退订点。Dispose 与 CommitStaged 都调用它；Dispose 退订的是
    /// 当时的 <c>_service</c>（swap 后即新服务），不会漏掉已订阅的实例。
    /// </summary>
    private void DetachServiceEvents(IReplayService service)
    {
        service.FrameEmitted -= OnFrameEmitted;
        service.PlaybackEnded -= OnPlaybackEnded;
        service.LoopRewound -= OnLoopRewound;
    }

    /// <summary>
    /// Unsubscribe from <see cref="IReplayService.FrameEmitted"/> and
    /// stop playback. Safe to call multiple times - the service is
    /// thread-safe and <see cref="ReplayService.Stop"/> is idempotent.
    /// <para>
    /// v3.14.0 MINOR A2: cancel the v3.9.0 MINOR P1 LoopRewound subscription.
    /// <see cref="IReplayService"/> is a DI singleton, so without the -=
    /// the closure chain singleton -> old-VM -> old-frames prevents
    /// old-VM GC.
    /// </para>
    /// <para>
    /// v3.14.0 MINOR A3: cancel the <see cref="RecentSessionsService"/>
    /// PropertyChanged subscription. The lambda in the ctor was promoted
    /// to <see cref="OnRecentSessionsPropertyChanged"/> so Dispose can
    /// -= it (lambdas can't be -=ed by reference). RecentSessionsService
    /// is a DI singleton so without the -= the closure chain pins the VM.
    /// </para>
    /// </summary>
    public void Dispose()
    {
        DetachServiceEvents(_service);
        DetachOutputSession();
        _outputSession?.Revoke(notifyFailure: false);
        // v3.14.0 MINOR A3: cancel the RecentSessionsService.PropertyChanged
        // subscription. Matches the += in the ctor (promoted from lambda).
        _recentSessions.PropertyChanged -= OnRecentSessionsPropertyChanged;
        _service.Stop();
        GC.SuppressFinalize(this);
    }
}
