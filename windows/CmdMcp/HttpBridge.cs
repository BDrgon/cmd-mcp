using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CmdMcp;

/// <summary>
/// Loopback-only HTTP endpoint (127.0.0.1 / localhost) sharing the Server's single tool queue.
/// Set CMD_MCP_HTTP_PORT and CMD_MCP_HTTP_TOKEN to enable it.
/// </summary>
internal sealed class HttpBridge : IDisposable
{
    private const int MaxHeaderBytes = 16 * 1024;
    private const int MaxBodyBytes = 1024 * 1024;

    private readonly Server _server;
    private readonly TcpListener _listener;
    private readonly byte[] _tokenHash;
    private readonly SemaphoreSlim _connections = new(16);
    private volatile bool _stopped;

    private HttpBridge(Server server, TcpListener listener, int port, string token)
    {
        _server = server;
        _listener = listener;
        _tokenHash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        Port = port;
        var thread = new Thread(AcceptLoop) { IsBackground = true, Name = "http-bridge" };
        thread.Start();
    }

    public int Port { get; }

    public static HttpBridge? Start(Server server)
    {
        string? raw = Environment.GetEnvironmentVariable("CMD_MCP_HTTP_PORT");
        if (string.IsNullOrWhiteSpace(raw) || raw == "0") return null;
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int port) || port < 1 || port > 65535)
        {
            Console.Error.WriteLine("cmd-mcp: invalid CMD_MCP_HTTP_PORT; HTTP bridge disabled");
            return null;
        }
        string? token = Environment.GetEnvironmentVariable("CMD_MCP_HTTP_TOKEN");
        if (string.IsNullOrWhiteSpace(token) || Encoding.UTF8.GetByteCount(token) < 32)
        {
            Console.Error.WriteLine("cmd-mcp: HTTP bridge requires a token of at least 32 bytes; bridge disabled");
            return null;
        }
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            return new HttpBridge(server, listener, ((IPEndPoint)listener.LocalEndpoint).Port, token);
        }
        catch (SocketException ex)
        {
            Console.Error.WriteLine($"cmd-mcp: HTTP bridge on 127.0.0.1:{port} unavailable ({ex.Message}); continuing stdio-only");
            return null;
        }
    }

    private void AcceptLoop()
    {
        while (!_stopped)
        {
            TcpClient? client = null;
            try { client = _listener.AcceptTcpClient(); }
            catch (SocketException) { break; }
            catch (ObjectDisposedException) { break; }
            if (!_connections.Wait(0)) { client.Dispose(); continue; }
            _ = Task.Run(async () =>
            {
                try { await HandleClient(client); }
                catch (IOException) { }
                catch (OperationCanceledException) { }
                finally { _connections.Release(); }
            });
        }
    }

    private async Task HandleClient(TcpClient client)
    {
        using (client)
        {
            client.ReceiveTimeout = 5000;
            client.SendTimeout = 5000;
            if (client.Client.RemoteEndPoint is not IPEndPoint remote || !IPAddress.IsLoopback(remote.Address))
            {
                await WriteResponse(client.GetStream(), 403, "Forbidden", "text/plain", Encoding.UTF8.GetBytes("Loopback only\n"));
                return;
            }

            using var stream = client.GetStream();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var req = await ReadRequest(stream, timeout.Token);
            if (req is null) return;
            var (method, path, host, authorization, origin, body) = req.Value;

            if (host is null || !IsLoopbackHost(host) || origin is not null)
            {
                await WriteResponse(stream, 403, "Forbidden", "text/plain", Encoding.UTF8.GetBytes("Only localhost or 127.0.0.1 Host allowed\n"));
                return;
            }

            const string prefix = "Bearer ";
            if (authorization is null || !authorization.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                !CryptographicOperations.FixedTimeEquals(_tokenHash, SHA256.HashData(Encoding.UTF8.GetBytes(authorization[prefix.Length..]))))
            {
                await WriteResponse(stream, 401, "Unauthorized", "text/plain", Encoding.UTF8.GetBytes("Unauthorized\n"));
                return;
            }

            try
            {
                if (method == "GET" && path == "/health")
                {
                    var payload = JsonSerializer.SerializeToUtf8Bytes(new { ok = true, server = Server.ServerName, version = Server.ServerVersion, port = Port });
                    await WriteResponse(stream, 200, "OK", "application/json", payload);
                    return;
                }
                if (method == "GET" && path == "/read")
                {
                    var res = await _server.CallToolAsync("terminal_read", null);
                    await WriteToolJson(stream, res);
                    return;
                }
                if (method == "GET" && path == "/screenshot")
                {
                    var res = await _server.CallToolAsync("terminal_screenshot", null);
                    if (res["isError"]?.GetValue<bool>() == true) { await WriteToolJson(stream, res); return; }
                    string? b64 = res["content"]?[0]?["data"]?.GetValue<string>();
                    if (b64 is null) { await WriteToolJson(stream, res); return; }
                    await WriteResponse(stream, 200, "OK", "image/png", Convert.FromBase64String(b64));
                    return;
                }
                if (method == "POST" && path == "/tools/call")
                {
                    using var doc = JsonDocument.Parse(body);
                    var root = doc.RootElement;
                    string name = root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : "";
                    JsonElement? args = root.TryGetProperty("arguments", out var a) ? a.Clone() : null;
                    var res = await _server.CallToolAsync(name, args);
                    await WriteToolJson(stream, res);
                    return;
                }
                await WriteResponse(stream, 404, "Not Found", "application/json",
                    Encoding.UTF8.GetBytes("{\"error\":\"Use GET /health, GET /read, GET /screenshot, or POST /tools/call\"}\n"));
            }
            catch (JsonException ex)
            {
                await WriteResponse(stream, 400, "Bad Request", "application/json",
                    Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { error = ex.Message })));
            }
            catch (Exception ex)
            {
                await WriteResponse(stream, 500, "Internal Server Error", "application/json",
                    Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { error = ex.Message })));
            }
        }
    }

    private static bool IsLoopbackHost(string host)
    {
        string bare = host.Trim();
        int colon = bare.LastIndexOf(':');
        if (colon > 0 && !bare.EndsWith(']')) bare = bare[..colon];
        return bare.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || bare == "127.0.0.1"
            || bare == "[::1]"
            || bare == "::1";
    }

    private static async Task WriteToolJson(NetworkStream stream, JsonNode res)
    {
        bool isError = res["isError"]?.GetValue<bool>() == true;
        byte[] bytes = Encoding.UTF8.GetBytes(res.ToJsonString());
        await WriteResponse(stream, isError ? 400 : 200, isError ? "Bad Request" : "OK", "application/json", bytes);
    }

    private static async Task WriteResponse(NetworkStream stream, int code, string reason, string contentType, byte[] body)
    {
        string head = $"HTTP/1.1 {code} {reason}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
        byte[] headBytes = Encoding.ASCII.GetBytes(head);
        await stream.WriteAsync(headBytes);
        await stream.WriteAsync(body);
        await stream.FlushAsync();
    }

    private static async Task<(string Method, string Path, string? Host, string? Authorization, string? Origin, byte[] Body)?> ReadRequest(NetworkStream stream, CancellationToken cancel)
    {
        var buf = new MemoryStream();
        var chunk = new byte[4096];
        int headerEnd = -1;
        while (buf.Length < MaxHeaderBytes)
        {
            int n = await stream.ReadAsync(chunk, cancel);
            if (n <= 0) break;
            buf.Write(chunk, 0, n);
            headerEnd = IndexOfHeaderEnd(buf.GetBuffer(), (int)buf.Length);
            if (headerEnd >= 0) break;
        }
        if (headerEnd < 0) return null;

        byte[] raw = buf.GetBuffer();
        int total = (int)buf.Length;
        string headerText = Encoding.ASCII.GetString(raw, 0, headerEnd);
        string[] lines = headerText.Split("\r\n");
        string[] reqLine = lines[0].Split(' ', 3);
        if (reqLine.Length < 2) return null;
        string method = reqLine[0].ToUpperInvariant();
        string path = reqLine[1].Split('?', 2)[0];

        int contentLength = 0;
        string? host = null;
        string? authorization = null;
        string? origin = null;
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            string k = lines[i][..colon].Trim();
            string v = lines[i][(colon + 1)..].Trim();
            if (k.Equals("Host", StringComparison.OrdinalIgnoreCase)) host = v;
            else if (k.Equals("Authorization", StringComparison.OrdinalIgnoreCase)) authorization = v;
            else if (k.Equals("Origin", StringComparison.OrdinalIgnoreCase)) origin = v;
            else if (k.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out contentLength);
        }
        if (contentLength < 0 || contentLength > MaxBodyBytes) return null;

        int bodyStart = headerEnd + 4;
        int already = total - bodyStart;
        var body = new byte[contentLength];
        if (already > 0) Buffer.BlockCopy(raw, bodyStart, body, 0, Math.Min(already, contentLength));
        int pos = already;
        while (pos < contentLength)
        {
            int n = await stream.ReadAsync(body.AsMemory(pos, contentLength - pos), cancel);
            if (n <= 0) break;
            pos += n;
        }
        return (method, path, host, authorization, origin, body);
    }

    private static int IndexOfHeaderEnd(byte[] buf, int len)
    {
        for (int i = 0; i <= len - 4; i++)
            if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
                return i;
        return -1;
    }

    public void Dispose()
    {
        _stopped = true;
        try { _listener.Stop(); } catch { }
    }
}
