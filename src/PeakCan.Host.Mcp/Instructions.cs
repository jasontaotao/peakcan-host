namespace PeakCan.Host.Mcp;

public static class Instructions
{
    public const string Text = """
PeakCan trace analysis server.

Usage order:
1. load_dbc(path)            - absolute path; replaces any previously loaded DBC
2. load_trace(path)          - absolute path; first trace becomes master
3. list_loaded_sources()     - confirm source_id, channels, DBC path and counts
4. Analysis tools: NM tools take source_id / channel; sample_signals_at takes one source per key; other non-NM tools aggregate all sources.

Rules:
- Paths must be absolute; load_trace responses include the resolved path and cwd.
- NM tools (get_nm_*) take an explicit channel when the trace has more than one; NM analysis never mixes channels.
- Non-NM analysis tools aggregate every loaded source and channel, except sample_signals_at: with multiple sources each key must carry a .<source_id> suffix, and a multi-channel source needs channels to pin one.
- Multiple sources: NM tools require an explicit source_id.
- reset_session() clears everything.
""";
}
