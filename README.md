# McpHub

[![CI](https://github.com/MaTaOCNX/mcp_hub/actions/workflows/ci.yml/badge.svg)](https://github.com/MaTaOCNX/mcp_hub/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

One local [MCP](https://modelcontextprotocol.io) server that connects Claude to many remote ones. Written in C# on .NET 10, with no third-party runtime packages, and published as a single native executable.

I built it for my home lab, where each tool server (Proxmox, SSH, Kubernetes and others) runs on its own address. Claude needs only one entry; McpHub connects to every upstream server over **Streamable HTTP**, merges their tools, and exposes them as `<prefix>_<tool>`.

```mermaid
flowchart LR
    C[Claude Desktop or Claude Code] -- stdio --> H[McpHub]
    H -- Streamable HTTP --> A[Proxmox MCP server]
    H -- Streamable HTTP --> B[SSH MCP server]
    H -- HTTPS + bearer token --> D[Cloud MCP server]
```

## Features

- Aggregates any number of remote MCP servers behind one stdio server
- Tools are namespaced by prefix (e.g. `pve_list_vms`, `ssh_exec`)
- Merges upstream `instructions` into the hub's `initialize` response
- Handles JSON and SSE (`text/event-stream`) responses, batches, and paginated `tools/list`
- Forwards cancellation, progress and log notifications
- Reconnects automatically when an upstream session expires (HTTP 404)
- If an upstream is down at startup, its tools are left out and the client is told to reload (`tools/list_changed`) once it comes back
- Native AOT build: one small self-contained executable, no .NET runtime required

## Usage

```
McpHub prefix=url [prefix=url ...]
```

- `prefix`: letters, digits and `-` only; must be unique
- `url`: the upstream's Streamable HTTP MCP endpoint

Examples:

Windows:

```
McpHub.exe pve=http://192.168.1.10:3001/mcp ssh=http://192.168.1.10:3002/mcp
```

macOS / Linux:

```
./McpHub pve=http://192.168.1.10:3001/mcp ssh=http://192.168.1.10:3002/mcp
```

### Upstreams that need a token

A bearer token comes from the hub's environment, never from an argument (arguments show in process lists):

| Variable | Meaning |
|---|---|
| `MCPHUB_TOKEN_FILE_<PREFIX>` | Path of a file holding the token. Read for each request, so a new token needs no restart |
| `MCPHUB_TOKEN_<PREFIX>` | The token itself; wins over the file |

`<PREFIX>` is the upstream's prefix in upper case, with `-` written as `_`. The token goes out as
`Authorization: Bearer ...`, only to that upstream, and only over HTTPS or to this machine: the hub refuses to
start with a token on a plain `http://` LAN address. OAuth sign-in is not supported.

Example, Cloudflare's own MCP server with a [Cloudflare API token](https://dash.cloudflare.com/profile/api-tokens):

```json
"args": ["cf=https://mcp.cloudflare.com/mcp"],
"env": { "MCPHUB_TOKEN_FILE_CF": "C:\\Users\\<you>\\.mcphub\\cf.token" }
```

stdout carries JSON-RPC only; all diagnostics go to stderr (visible in Claude's MCP log).

## Claude Desktop configuration

Add to `claude_desktop_config.json`:

| OS      | Config file location                                              |
|---------|-------------------------------------------------------------------|
| Windows | `%APPDATA%\Claude\claude_desktop_config.json`                     |
| macOS   | `~/Library/Application Support/Claude/claude_desktop_config.json` |
| Linux   | `~/.config/Claude/claude_desktop_config.json`                     |

Windows:

```json
{
  "mcpServers": {
    "hub": {
      "command": "C:\\Tools\\McpHub\\McpHub.exe",
      "args": [
        "pve=http://192.168.1.10:3001/mcp",
        "ssh=http://192.168.1.10:3002/mcp"
      ]
    }
  }
}
```

macOS / Linux (use an absolute path; `~` is not expanded):

```json
{
  "mcpServers": {
    "hub": {
      "command": "/usr/local/bin/McpHub",
      "args": [
        "pve=http://192.168.1.10:3001/mcp",
        "ssh=http://192.168.1.10:3002/mcp"
      ]
    }
  }
}
```

### Claude Code

```
claude mcp add hub -- /usr/local/bin/McpHub pve=http://192.168.1.10:3001/mcp ssh=http://192.168.1.10:3002/mcp
```

## Building

Requires the .NET 10 SDK plus the native toolchain for AOT:

- Windows: Visual Studio C++ build tools
- macOS: Xcode command line tools (`xcode-select --install`)
- Linux: `clang` and `zlib1g-dev` (Debian/Ubuntu: `sudo apt install clang zlib1g-dev`; Fedora: `sudo dnf install clang zlib-devel`)

Native AOT does not cross-compile between operating systems, so build on the OS you are targeting.

```
# Windows
dotnet publish -c Release -r win-x64

# macOS (Apple Silicon / Intel)
dotnet publish -c Release -r osx-arm64
dotnet publish -c Release -r osx-x64

# Linux (x64 / ARM64)
dotnet publish -c Release -r linux-x64
dotnet publish -c Release -r linux-arm64
```

Output: `bin/Release/net10.0/<rid>/publish/McpHub` (`McpHub.exe` on Windows).

Install on macOS / Linux:

```
sudo install -m 755 bin/Release/net10.0/linux-x64/publish/McpHub /usr/local/bin/McpHub
```

On macOS, a binary downloaded from elsewhere may be quarantined; clear it with `xattr -d com.apple.quarantine /usr/local/bin/McpHub`.

Or use the included publish profile (Windows, `win-x64`):

```
dotnet publish -p:PublishProfile=FolderProfile
```

Output: `bin/Release/net10.0/publish/win-x64/McpHub.exe`

For a quick debug run without AOT:

```
dotnet run -- pve=http://localhost:3001/mcp
```

## Design choices

- **One server failing must not break the rest.** An upstream that is down is left out of the tool list, checked again every 30 seconds, and announced to the client when it comes back.
- **Retry only when it is safe.** An expired session (HTTP 404) is renewed and the call is sent again, because the server never ran it. After a network error the call is not repeated, because it may already have run.
- **Tokens stay private.** They come from the environment or a file, never from arguments. Each goes only to its own upstream, and the hub refuses to start if a token would travel over plain HTTP to another machine.
- **Small and quick to start.** Native AOT gives one executable that needs no .NET runtime.

## Tests

```
dotnet test tests/McpHub.Tests
```

The tests start the real program, talk to it over stdio as an MCP client does, and connect it to fake upstream servers over HTTP. They cover routing, JSON and event-stream replies, unavailable servers, expired sessions and token handling. CI runs them on every push to `main` and every pull request, together with a Native AOT build.

## Notes

- System proxies are bypassed (intended for LAN servers).
- Server-to-client requests other than `ping` (sampling, elicitation, roots) are answered with "method not found".
- Tool calls have no hub-side timeout; they end when the upstream replies or the client cancels.

## How it was built

I wrote this with an AI coding agent (Claude Code): I set the requirements and use the hub in my home lab.

## License

[MIT](LICENSE)
