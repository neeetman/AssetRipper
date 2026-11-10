# AssetRipper MCP server

This local stdio server exposes AssetRipper's load, inspection, search, JSON reading, and export operations to MCP clients. Each client connection has its own loaded game. Use `load_paths` before the inspection and export tools.

## Build

Install the .NET 10 SDK, then run from the repository root. The shared build
configuration supplies Roslyn 5.6 for the solution's source generators:

```powershell
dotnet build Source/AssetRipper.Mcp/AssetRipper.Mcp.csproj -c Release
```

The server is written to `Source/0Bins/AssetRipper.Mcp/Release/AssetRipper.Mcp.dll`.

## Codex configuration

Add this to `~/.codex/config.toml`, replacing both paths with absolute paths on your machine:

```toml
[mcp_servers.assetripper]
command = 'C:\path\to\dotnet.exe'
args = ['D:\path\to\AssetRipper\Source\0Bins\AssetRipper.Mcp\Release\AssetRipper.Mcp.dll']
cwd = 'D:\path\to\AssetRipper'
startup_timeout_sec = 30
tool_timeout_sec = 600
```

Restart the MCP client after changing its configuration. The server uses stdout only for MCP messages; AssetRipper logs go to stderr.

`search_assets` returns collection indexes and path IDs for `read_asset_json`. Indexes remain valid until `load_paths` or `reset` changes the loaded game. JSON reads are paged by character offset. Export tools require an absolute path to a new or empty directory and refuse to overwrite existing files.

For compiled shaders, search with `className="Shader"`, then pass the returned
`collectionIndex` and `PathID` value as the `pathId` argument to
`inspect_shader_bytecode` for DXBC program
hashes and serialized parameter bindings. `extract_shader_bytecode` accepts the
same identifiers plus an absolute new or empty output directory. It writes
validated DXBC files and `manifest.json`. This exposes compiled programs for
analysis; it does not claim to recover ShaderLab or Shader Graph source. Only
Unity 5.5+ LZ4 shader blob layouts and DXBC programs are currently supported.

The AssetRipper web asset viewer also offers a **DXBC** tab on Shader assets.
It downloads the same compiled programs and binding manifest as a ZIP file.
