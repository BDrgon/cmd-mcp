using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CmdMcp;

/// <summary>
/// Send MCP messages over standard input and output.
/// Run tool calls in order on one worker thread.
/// </summary>
internal sealed class Server
{
    private static readonly string[] SupportedVersions = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];
    public const string ServerName = "windows-terminal";
    public const string ServerVersion = "0.3.0";

    private readonly Stream _stdout;
    private readonly object _writeLock = new();
    private readonly Session _session = new();
    private readonly BlockingCollection<Work> _queue = new();
    private readonly ConcurrentDictionary<string, Work> _pending = new();
    private readonly JsonNode _tools;

    private sealed class Work(JsonNode? id, string name, JsonElement? arguments)
    {
        public JsonNode? Id = id; public string Name = name; public JsonElement? Arguments = arguments;
        public CancellationTokenSource Cancel = new(); public volatile bool Cancelled;
        public TaskCompletionSource<JsonNode>? Completion;
    }

    private static readonly Dictionary<string, ArgSpec[]> Specs = new()
    {
        ["terminal_start"] = [new("argv", Kind.StrList), new("cwd", Kind.Str), new("columns", Kind.Int), new("rows", Kind.Int),
                              new("env", Kind.StrMap), new("visible", Kind.StrictBool)],
        ["terminal_read"] = [new("since", Kind.Int), new("include_cells", Kind.Bool), new("history", Kind.Int), new("region", Kind.StrictIntList)],
        ["terminal_screenshot"] = [new("region", Kind.StrictIntList), new("scale", Kind.StrictInt), new("cursor", Kind.StrictBool)],
        ["terminal_input"] = [new("text", Kind.Str), new("keys", Kind.StrList), new("paste", Kind.Bool), new("events", Kind.EventList)],
        ["terminal_mouse"] = [new("x", Kind.Int, true), new("y", Kind.Int, true), new("action", Kind.Str), new("button", Kind.Str), new("modifiers", Kind.StrList)],
        ["terminal_wait"] = [new("text", Kind.Str), new("timeout_ms", Kind.Int), new("since_revision", Kind.Int), new("idle_ms", Kind.Int), new("exited", Kind.Bool)],
        ["terminal_close"] = [],
    };

    public Server(Stream stdout)
    {
        _stdout = stdout;
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("tools.json")!;
        _tools = JsonNode.Parse(stream)!;
    }

    public int Run(Stream stdin)
    {
        var worker = new Thread(Worker) { IsBackground = true, Name = "tool-queue" };
        worker.Start();
        using var http = HttpBridge.Start(this);
        using var reader = new StreamReader(stdin, new UTF8Encoding(false));
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Length == 0) continue;
            try { Handle(line); }
            catch (Exception ex) { Console.Error.WriteLine($"cmd-mcp: {ex}"); }
        }
        // Stop the worker and close the terminal when the client disconnects.
        _queue.CompleteAdding();
        worker.Join(3000);
        _session.Close();
        return 0;
    }

    private void Handle(string line)
    {
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        string? method = root.TryGetProperty("method", out var m) ? m.GetString() : null;
        JsonNode? id = root.TryGetProperty("id", out var idEl) ? JsonNode.Parse(idEl.GetRawText()) : null;
        bool isRequest = id is not null;
        var parameters = root.TryGetProperty("params", out var p) ? p.Clone() : (JsonElement?)null;

        switch (method)
        {
            case "initialize":
                Reply(id, Initialize(parameters)); break;
            case "ping":
                Reply(id, new JsonObject()); break;
            case "tools/list":
                Reply(id, new JsonObject { ["tools"] = _tools.DeepClone() }); break;
            case "prompts/list":
                Reply(id, new JsonObject { ["prompts"] = new JsonArray() }); break;
            case "resources/list":
                Reply(id, new JsonObject { ["resources"] = new JsonArray() }); break;
            case "resources/templates/list":
                Reply(id, new JsonObject { ["resourceTemplates"] = new JsonArray() }); break;
            case "tools/call":
                Enqueue(id, parameters); break;
            case "notifications/cancelled":
                Cancel(parameters); break;
            case "notifications/initialized":
                break;
            default:
                if (isRequest) Error(id, -32601, $"Method not found: {method}");
                break;
        }
    }

    private static JsonNode Initialize(JsonElement? parameters)
    {
        string version = SupportedVersions[0];
        if (parameters is { } p && p.TryGetProperty("protocolVersion", out var pv) && pv.GetString() is { } asked
            && SupportedVersions.Contains(asked)) version = asked;
        return new JsonObject
        {
            ["protocolVersion"] = version,
            ["capabilities"] = new JsonObject
            {
                ["experimental"] = new JsonObject(),
                ["prompts"] = new JsonObject { ["listChanged"] = false },
                ["resources"] = new JsonObject { ["subscribe"] = false, ["listChanged"] = false },
                ["tools"] = new JsonObject { ["listChanged"] = false },
            },
            ["serverInfo"] = new JsonObject { ["name"] = ServerName, ["version"] = ServerVersion },
        };
    }

    /// <summary>Add an HTTP tool call to the worker queue.</summary>
    public Task<JsonNode> CallToolAsync(string name, JsonElement? arguments)
    {
        if (_queue.IsAddingCompleted)
            return Task.FromResult(TextResult("Server is shutting down", true));
        var tcs = new TaskCompletionSource<JsonNode>(TaskCreationOptions.RunContinuationsAsynchronously);
        var work = new Work(null, name, arguments) { Completion = tcs };
        try { _queue.Add(work); }
        catch (InvalidOperationException) { return Task.FromResult(TextResult("Server is shutting down", true)); }
        return tcs.Task;
    }

    private void Enqueue(JsonNode? id, JsonElement? parameters)
    {
        string name = parameters is { } p && p.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
        JsonElement? args = parameters is { } q && q.TryGetProperty("arguments", out var a) ? a.Clone() : null;
        var work = new Work(id, name, args);
        _pending[id!.ToJsonString()] = work;
        _queue.Add(work);
    }

    private void Cancel(JsonElement? parameters)
    {
        if (parameters is not { } p || !p.TryGetProperty("requestId", out var rid)) return;
        if (_pending.TryGetValue(JsonNode.Parse(rid.GetRawText())!.ToJsonString(), out var work))
        {
            work.Cancelled = true;
            work.Cancel.Cancel(); // a queued call is skipped; a running wait stops early
        }
    }

    private void Worker()
    {
        foreach (var work in _queue.GetConsumingEnumerable())
        {
            try
            {
                if (work.Cancelled) { work.Completion?.TrySetCanceled(); continue; } // cancelled while queued: no response owed
                var result = Execute(work);
                if (!work.Cancelled)
                {
                    if (work.Completion is not null) work.Completion.TrySetResult(result);
                    else Reply(work.Id, result);
                }
                else work.Completion?.TrySetCanceled();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"cmd-mcp: {ex}");
                if (!work.Cancelled)
                {
                    var err = TextResult($"Error executing tool {work.Name}: {ex.Message}", true);
                    if (work.Completion is not null) work.Completion.TrySetResult(err);
                    else Reply(work.Id, err);
                }
            }
            finally { if (work.Id is not null) _pending.TryRemove(work.Id.ToJsonString(), out _); }
        }
    }

    private JsonNode Execute(Work work)
    {
        if (!Specs.TryGetValue(work.Name, out var specs)) return TextResult($"Unknown tool: {work.Name}", true);
        try
        {
            var args = Args.Validate(work.Name, specs, work.Arguments);
            switch (work.Name)
            {
                case "terminal_start": return Json(_session.Start(args));
                case "terminal_read": return Json(_session.Read(args));
                case "terminal_input": return Json(_session.Input(args));
                case "terminal_mouse": return Json(_session.Mouse(args));
                case "terminal_wait": return Json(_session.Wait(args, work.Cancel.Token));
                case "terminal_close": return Json(_session.Close());
                case "terminal_screenshot":
                {
                    var (png, metadata) = _session.Screenshot(args);
                    return new JsonObject
                    {
                        ["content"] = new JsonArray
                        {
                            new JsonObject { ["type"] = "image", ["data"] = Convert.ToBase64String(png), ["mimeType"] = "image/png" },
                            new JsonObject { ["type"] = "text", ["text"] = JsonSerializer.Serialize(metadata) },
                        },
                        ["isError"] = false,
                    };
                }
            }
            return TextResult($"Unknown tool: {work.Name}", true);
        }
        catch (ToolError ex) { return TextResult($"Error executing tool {work.Name}: {ex.Message}", true); }
        catch (FileNotFoundException ex) { return TextResult($"Error executing tool {work.Name}: {ex.Message}", true); }
    }

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static JsonNode Json(object payload) => TextResult(JsonSerializer.Serialize(payload, Indented), false);

    private static JsonNode TextResult(string text, bool isError) => new JsonObject
    {
        ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = text } },
        ["isError"] = isError,
    };

    private void Reply(JsonNode? id, JsonNode result) =>
        Write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["result"] = result });

    private void Error(JsonNode? id, int code, string message) =>
        Write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = new JsonObject { ["code"] = code, ["message"] = message } });

    private void Write(JsonNode message)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(message.ToJsonString(new JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }) + "\n");
        lock (_writeLock) { _stdout.Write(bytes); _stdout.Flush(); }
    }
}
