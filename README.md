# cmd-mcp

An MCP server for a real, visible Windows terminal. For when the agent needs to drive a tui.

## What it does

An agent can:

- Start `cmd.exe` in a visible window by default, or launch a console program
  directly, such as PowerShell, Git Bash, or a TUI.
- Send text, keys, and mouse events.
- Read the terminal buffer and scrollback. Vision-capable agents can also view a screenshot of the window.
- Close the terminal and its process tree.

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
the permissions of the user who starts it. **Only connect trusted clients.**\n