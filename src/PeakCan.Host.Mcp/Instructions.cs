namespace PeakCan.Host.Mcp;

public static class Instructions
{
    public const string Text = """
PeakCan trace analysis server.

Usage order:
1. load_dbc(path)            - absolute path; replaces any previously loaded DBC
2. load_trace(path)          - absolute path; first trace becomes master
3. list_loaded_sources()     - confirm source_id, channels, DBC path and counts
4. Analysis tools: NM tools take source_id / channel; non-NM tools aggregate all loaded sources.

Rules:
- Paths must be absolute; load_trace responses include the resolved path and cwd.
- NM tools (get_nm_*) take an explicit channel when the trace has more than one; NM analysis never mixes channels.
- Non-NM analysis tools aggregate every loaded source and every channel; use signal_key to disambiguate.
- Multiple sources: NM tools require an explicit source_id.
- reset_session() clears everything.
""";
}
