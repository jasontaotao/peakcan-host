namespace PeakCan.Host.Mcp;

public static class Instructions
{
    public const string Text = """
PeakCan trace analysis server.

Usage order:
1. load_dbc(path)            - absolute path; replaces any previously loaded DBC
2. load_trace(path)          - absolute path; first trace becomes master
3. list_loaded_sources()     - confirm source_id, channels, DBC path and counts
4. Analysis tools: NM tools take source_id / channel; signal tools (sample_signals_at, get_signal_overview, search_signal_trace) accept optional channels pin arrays and refuse to mix channels when unpinned.
5. query_evidence(kind, ...) - paginated evidence summaries (frames etc.); pass source_id + revision together for a specific source version (headless sources always use revision 0).

Rules:
- Paths must be absolute; load_trace responses include the resolved path and cwd.
- NM tools (get_nm_*) take an explicit channel when the trace has more than one; NM analysis never mixes channels.
- Non-NM analysis tools aggregate every loaded source. Signal tools (sample_signals_at, get_signal_overview, search_signal_trace) never mix channels: pass the optional channels array (parallel to signal_keys) to pin a channel; without a pin, a key whose matched frames span multiple channels returns an error. With multiple sources sample_signals_at also requires each key to carry a .<source_id> suffix.
- Multiple sources: NM tools require an explicit source_id.
- reset_session() clears everything.
""";
}
