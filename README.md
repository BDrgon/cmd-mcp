# cmd-mcp

An MCP server for a real, visible Windows terminal. Give an MCP client the
ability to start a console program, send input, read its screen, and capture
the window.

![A terminal window captured by cmd-mcp](assets/terminal-demo.png)

## What it does

- Starts a Windows console program and keeps its window visible.
- Sends text, keys, and mouse events; reads screen text and scrollback.
- Captures the actual terminal window as a PNG.
- Closes the process tree when the session ends.

The server uses standard input and output for MCP. It supports one terminal
session at a time. Windows x64 and .NET 10 are required.

## Build and connect

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0),
then run this from the repository root:

```powershell
dotnet build windows/CmdMcp/CmdMcp.csproj --configuration Release
```

Add the resulting executable to your MCP client's configuration. Replace the
example path with the absolute path on your computer:

```json
{
  "mcpServers": {
    "cmd-mcp": {
      "command": "C:\\path\\to\\cmd-mcp\\windows\\CmdMcp\\bin\\Release\\net10.0-windows\\CmdMcp.exe"
    }
  }
}
```

Client configuration formats and file locations vary. The server runs with
the permissions of the user who starts it. **Only connect trusted clients.**

The tools are `terminal_start`, `terminal_input`, `terminal_read`,
`terminal_wait`, `terminal_mouse`, `terminal_screenshot`, and `terminal_close`.
The server reads the native console buffer; legacy raw ANSI output and mode
reporting are not available.

## Optional HTTP bridge

HTTP access is off by default. To enable it, set `CMD_MCP_HTTP_PORT` to a
local port and `CMD_MCP_HTTP_TOKEN` to a unique, randomly generated secret of
at least 32 bytes before starting the server. Send the secret in an
`Authorization: Bearer <token>` header with every request.

The bridge listens on IPv4 loopback and rejects requests with an `Origin`
header. It offers `GET /health`, `GET /read`, `GET /screenshot`, and
`POST /tools/call`. Keep the token private: anyone with it can control the
terminal and run commands as your user. Local processes running as your user
are within the trust boundary.

## License

[MIT](LICENSE).
