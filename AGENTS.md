# Project Guidelines: AgentSwitcher (C-2026-ai)

## Codebase Memory MCP

This project is indexed with `codebase-memory-mcp` (Project ID: `C-2026-ai`).

### Quick Reference:
- **Index path**: `c:/2026/ai`
- **Binary**: `C:\Users\Administrator\AppData\Local\Programs\codebase-memory-mcp\codebase-memory-mcp.exe`
- **MCP Configuration**: Defined in `.agents/plugins/codebase-memory/mcp_config.json`
- **Capabilities**:
  - `get_architecture`: High-level code architecture, clusters, and entry points.
  - `search_graph`: Symbol and AST node search.
  - `query_graph`: Graph relational queries (callers, callees, hierarchy).
  - `trace_path`: Tracing invocation paths between components.
  - `get_code_snippet`: Focused extraction of symbols without reading whole files.
  - `detect_changes` / `index_repository`: Refreshing the knowledge graph.
