using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using static CmdMcp.Native;

namespace CmdMcp;

/// <summary>
/// Host a program in a visible console window. Keep the console open after the program exits
/// so the client can read the final screen. Attach to the console to send input and read output.
/// </summary>
internal sealed class Session
{
    private const int Scrollback = 2000;
    private readonly object _gate = new();
    private ConsoleCtrlHandler? _ctrlHandler; // Keep the handler alive for the life of the process.

    private bool _started, _closed, _closing;
    private IntPtr _job, _conhost, _conhostThread, _conin, _hwnd;
    private uint _keeperPid;
    private int _columns, _rows;
    private string _cwd = "";
    private long _revision;
    private int _lastHash;
    private ScreenData? _screen;
    private ushort _defaultAttributes = 0x07;
    private int _targetPid;
    private uint? _exitCode;
    private bool _targetExited;
    private string? _readerError;
    private NamedPipeServerStream? _pipe;
    private StreamWriter? _pipeWriter;
    private Thread? _poller, _pipeReader, _watcher;
    private volatile bool _stopThreads;
    private readonly ManualResetEventSlim _launchAck = new(false);
    private string? _launchError;

    private void Require()
    {
        if (!_started) throw new ToolError("No terminal; call terminal_start first");
    }

    // ---------------------------------------------------------------- start

    public Dictionary<string, object?> Start(Args a)
    {
        if (!a.Bool("visible", true)) throw new ToolError("Headless mode has been removed; visible must be true");
        long columns = a.Int("columns") ?? 100, rows = a.Int("rows") ?? 30;
        if (columns is < 1 or > 500 || rows is < 1 or > 200) throw new ToolError("columns must be 1..500 and rows 1..200");
        lock (_gate)
        {
            if (_started && !_closed) throw new ToolError("Terminal already exists; close it before starting another");
        }

        var argv = a.StrList("argv");
        if (argv is null || argv.Count == 0)
            argv = [Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe", "/d", "/q"];

        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
            environment[(string)e.Key] = (string?)e.Value ?? "";
        environment["TERM"] = "xterm-256color";
        environment["COLORTERM"] = "truecolor";
        if (a.StrMap("env") is { } overlay) foreach (var kv in overlay) environment[kv.Key] = kv.Value;
        environment.Remove("CMD_MCP_HTTP_TOKEN");

        string directory = Path.GetFullPath(a.Str("cwd") ?? Directory.GetCurrentDirectory());
        if (!Directory.Exists(directory)) throw new ToolError($"Not a directory: {directory}");
        string? executable = Which(argv[0], environment, directory);
        if (executable is null) throw new FileNotFoundException(argv[0]);

        foreach (var thread in new[] { _poller, _watcher, _pipeReader })
            if (thread is not null && thread != Thread.CurrentThread && !thread.Join(3000))
                throw new ToolError("The previous terminal session is still closing");

        ResetState((int)columns, (int)rows, directory);
        try
        {
            LaunchWindow(environment, directory);
            AttachAndSize(executable);
            RunTarget(executable, argv, directory);
        }
        catch
        {
            CloseInternal();
            _started = false;
            throw;
        }
        lock (_gate) { _started = true; }
        StartThreads();
        return new Dictionary<string, object?>
        {
            ["pid"] = _targetPid, ["columns"] = _columns, ["rows"] = _rows, ["cwd"] = _cwd, ["visible"] = true,
        };
    }

    private void ResetState(int columns, int rows, string directory)
    {
        lock (_gate)
        {
            _closed = false; _closing = false; _started = false; _columns = columns; _rows = rows; _cwd = directory;
            _revision = 0; _lastHash = 0; _screen = null; _targetPid = 0; _exitCode = null; _targetExited = false;
            _readerError = null; _stopThreads = false; _launchError = null; _launchAck.Reset();
            _hwnd = IntPtr.Zero; _conin = IntPtr.Zero; _job = IntPtr.Zero; _conhost = IntPtr.Zero;
        }
    }

    /// <summary>Create the job and console host before the host runs.</summary>
    private void LaunchWindow(Dictionary<string, string> environment, string directory)
    {
        string pipeName = "cmd-mcp-" + Guid.NewGuid().ToString("N");
        _pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        _job = CreateJobObjectW(IntPtr.Zero, null);
        var limits = new JobExtendedLimit();
        limits.Basic.LimitFlags = JobObjectLimitKillOnJobClose;
        if (_job == IntPtr.Zero || !SetInformationJobObject(_job, JobObjectExtendedLimitInformation, ref limits, Marshal.SizeOf<JobExtendedLimit>()))
            throw new ToolError($"Could not create the terminal job object (error {Marshal.GetLastWin32Error()})");

        string conhost = Path.Combine(Environment.SystemDirectory, "conhost.exe");
        string self = Environment.ProcessPath ?? throw new ToolError("Cannot locate the server executable");
        var command = new StringBuilder(Quote(conhost) + " " + Quote(self));
        if (Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            command.Append(' ').Append(Quote(Path.ChangeExtension(typeof(Session).Assembly.Location, ".dll")));
        command.Append(" --keeper ").Append(pipeName);

        IntPtr envBlock = BuildEnvironmentBlock(environment);
        try
        {
            var startup = new StartupInfo { Cb = (uint)Marshal.SizeOf<StartupInfo>() };
            if (!CreateProcessW(conhost, command, IntPtr.Zero, IntPtr.Zero, false, CreateSuspended | CreateUnicodeEnvironment,
                    envBlock, directory, ref startup, out var pi))
                throw new ToolError($"Could not start the console host (error {Marshal.GetLastWin32Error()})");
            _conhost = pi.Process; _conhostThread = pi.Thread;
            // Assign the host to the job before it runs.
            if (!AssignProcessToJobObject(_job, _conhost))
            {
                int error = Marshal.GetLastWin32Error();
                TerminateProcess(_conhost, 1);
                throw new ToolError($"Could not contain the terminal process (error {error})");
            }
            ResumeThread(_conhostThread);
        }
        finally { Marshal.FreeHGlobal(envBlock); }

        var connect = _pipe.WaitForConnectionAsync();
        if (!connect.Wait(15000)) throw new ToolError("Timed out opening the visible terminal window (the console host did not start)");
        _pipeWriter = new StreamWriter(_pipe, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        var reader = new StreamReader(_pipe, new UTF8Encoding(false));
        string? hello = reader.ReadLine();
        if (hello is null) throw new ToolError("The console host closed during startup");
        using (var doc = JsonDocument.Parse(hello)) _keeperPid = doc.RootElement.GetProperty("hello").GetUInt32();
        _pipeReaderSource = reader;
    }

    private StreamReader? _pipeReaderSource;

    private void AttachAndSize(string executable)
    {
        FreeConsole();
        if (!AttachConsole(_keeperPid))
            throw new ToolError($"Could not attach to the terminal console (error {Marshal.GetLastWin32Error()})");
        _ctrlHandler ??= type => type is 0 or 1; // Ignore Ctrl+C and Ctrl+Break sent to the console process group.
        SetConsoleCtrlHandler(_ctrlHandler, true);

        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (true)
        {
            _hwnd = GetConsoleWindow();
            if (_hwnd != IntPtr.Zero && IsWindow(_hwnd) && IsWindowVisible(_hwnd) && ClassName(_hwnd) == "ConsoleWindowClass") break;
            if (DateTime.UtcNow > deadline)
                throw new ToolError("An interactive, visible native console window is required");
            Thread.Sleep(25);
        }
        SetConsoleTitleW($"cmd-mcp - {Path.GetFileName(executable)}");
        _conin = CreateFileW("CONIN$", GenericRead | GenericWrite, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (_conin == new IntPtr(-1)) throw new ToolError($"Could not open the console input (error {Marshal.GetLastWin32Error()})");
        // Quick Edit pauses the console when the user clicks it. Keep keyboard input active.
        const uint enableQuickEdit = 0x0040, enableExtendedFlags = 0x0080;
        if (!GetConsoleMode(_conin, out uint inputMode) ||
            !SetConsoleMode(_conin, (inputMode | enableExtendedFlags) & ~enableQuickEdit))
            throw new ToolError($"Could not set the console input mode (error {Marshal.GetLastWin32Error()})");

        IntPtr output = ConsoleScreen.OpenOutput();
        try
        {
            if (GetConsoleMode(output, out uint outMode))
                SetConsoleMode(output, outMode | 0x0001 | 0x0004); // ENABLE_PROCESSED_OUTPUT | ENABLE_VIRTUAL_TERMINAL_PROCESSING
            if (GetConsoleScreenBufferInfo(output, out var info)) _defaultAttributes = info.Attributes;
            // Shrink the window before the buffer, then grow the window. Otherwise Windows limits its size.
            // Start the buffer at the window height. Refresh() grows it as output arrives.
            var smallest = new SmallRect();
            SetConsoleWindowInfo(output, true, ref smallest);
            bool bufferOk = SetConsoleScreenBufferSize(output, new Coord((short)_columns, (short)_rows));
            var rect = new SmallRect { Left = 0, Top = 0, Right = (short)(_columns - 1), Bottom = (short)(_rows - 1) };
            bool windowOk = SetConsoleWindowInfo(output, true, ref rect);
            if (!(bufferOk && windowOk))
                _readerError = "Native console could not fit requested dimensions; the view may be clipped.";
            if (GetConsoleScreenBufferInfo(output, out info))
            {
                _columns = info.Window.Right - info.Window.Left + 1;
                _rows = info.Window.Bottom - info.Window.Top + 1;
            }
        }
        finally { CloseHandle(output); }
    }

    private void RunTarget(string executable, List<string> argv, string directory)
    {
        var commandLine = ListToCommandLine(new[] { executable }.Concat(argv.Skip(1)));
        _pipeReader = new Thread(PipeLoop) { IsBackground = true, Name = "keeper-pipe" };
        _pipeReader.Start();
        _pipeWriter!.WriteLine(JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["exe"] = executable, ["cmdline"] = commandLine, ["cwd"] = directory,
        }));
        if (!_launchAck.Wait(15000)) throw new ToolError("Timed out starting the program in the terminal");
        if (_launchError is not null) throw new ToolError(_launchError);
    }

    private void PipeLoop()
    {
        try
        {
            string? line;
            while ((line = _pipeReaderSource!.ReadLine()) is not null)
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                lock (_gate)
                {
                    if (root.TryGetProperty("pid", out var pid)) { _targetPid = pid.GetInt32(); _launchAck.Set(); }
                    else if (root.TryGetProperty("error", out var err)) { _launchError = err.GetString(); _launchAck.Set(); }
                    else if (root.TryGetProperty("exit", out var code)) { _exitCode = code.GetUInt32(); _targetExited = true; }
                    Monitor.PulseAll(_gate);
                }
            }
        }
        catch (Exception) { /* Handle a closed pipe below. */ }
        finally { if (!_launchAck.IsSet) { _launchError ??= "The terminal host closed during startup"; _launchAck.Set(); } }
    }

    private void StartThreads()
    {
        _poller = new Thread(PollLoop) { IsBackground = true, Name = "screen-poll" };
        _poller.Start();
        _watcher = new Thread(WatchLoop) { IsBackground = true, Name = "window-watch" };
        _watcher.Start();
    }

    /// <summary>Increase the revision when the visible screen or cursor changes.</summary>
    private void PollLoop()
    {
        while (!_stopThreads)
        {
            Refresh();
            Thread.Sleep(20);
        }
    }

    private ScreenData? Refresh()
    {
        ScreenData? screen;
        lock (_gate) { if (_closed || _closing) return _screen; }
        screen = ConsoleScreen.Read(_defaultAttributes);
        if (screen is null) return _screen;
        int cursorRow = screen.Window.Top + screen.CursorY;
        if (screen.BufferSize.Y < _rows + Scrollback && cursorRow >= screen.BufferSize.Y - 1)
        {
            short nextHeight = (short)Math.Min(_rows + Scrollback, cursorRow + 2);
            if (nextHeight > screen.BufferSize.Y)
            {
                IntPtr output = ConsoleScreen.OpenOutput();
                if (output != IntPtr.Zero && output != new IntPtr(-1))
                {
                    try { SetConsoleScreenBufferSize(output, new Coord((short)screen.Columns, nextHeight)); }
                    finally { CloseHandle(output); }
                }
            }
        }
        lock (_gate)
        {
            if (_closed || _closing) return _screen;
            if (_screen is null || screen.Hash != _lastHash)
            {
                _lastHash = screen.Hash;
                _revision++;
                Monitor.PulseAll(_gate);
            }
            _screen = screen;
            return screen;
        }
    }

    /// <summary>End the session if the console host exits.</summary>
    private void WatchLoop()
    {
        IntPtr host = _conhost;
        while (!_stopThreads)
        {
            if (WaitForSingleObject(host, 100) == 0)
            {
                bool wasClosing;
                lock (_gate) { wasClosing = _closing || _closed; }
                if (!wasClosing) CloseInternal();
                return;
            }
        }
    }

    // ---------------------------------------------------------------- read / wait

    public Dictionary<string, object?> Read(Args a) => Snapshot(a.Int("since"), a.Bool("include_cells", false), (int)(a.Int("history") ?? 0), a.IntList("region"));

    private Dictionary<string, object?> Snapshot(long? since = null, bool includeCells = false, int history = 0, List<long>? region = null)
    {
        Require();
        var screen = _closed ? _screen : Refresh() ?? _screen;
        lock (_gate)
        {
            if (since is not null && since != 0) throw new ToolError("since must be 0..0");
            if (history is < 0 or > 2000) throw new ToolError("history must be 0..2000");
            if (screen is null) throw new ToolError("The visible terminal window is not available");
            int x = 0, y = 0, width = screen.Columns, height = screen.Rows;
            if (region is not null)
            {
                if (region.Count != 4) throw new ToolError("region must be [x,y,width,height] integers");
                x = (int)region[0]; y = (int)region[1]; width = (int)region[2]; height = (int)region[3];
                if (x < 0 || y < 0 || width < 1 || height < 1 || x + width > screen.Columns || y + height > screen.Rows)
                    throw new ToolError("region must be inside the screen, with positive dimensions");
            }
            string[] lines;
            if (region is null) lines = ConsoleScreen.Lines(screen.Cells, screen.Columns, screen.Rows);
            else
            {
                var sub = new CharInfo[width * height];
                for (int r = 0; r < height; r++) Array.Copy(screen.Cells, (y + r) * screen.Columns + x, sub, r * width, width);
                lines = ConsoleScreen.Lines(sub, width, height);
            }
            bool alive = !_closed && !_targetExited;
            var result = new Dictionary<string, object?>
            {
                ["text"] = string.Join("\n", lines), ["lines"] = lines,
                ["cursor"] = new Dictionary<string, object?> { ["x"] = screen.CursorX, ["y"] = screen.CursorY, ["visible"] = screen.CursorVisible },
                ["columns"] = screen.Columns, ["rows"] = screen.Rows, ["revision"] = _revision,
                ["alive"] = alive, ["exit_code"] = _exitCode, ["eof"] = _targetExited || _closed, ["closed"] = _closed,
                ["reader_error"] = _readerError,
                // The console does not provide the raw ANSI stream used by version 0.2.
                ["raw"] = "", ["raw_start"] = 0, ["next_offset"] = 0, ["raw_end"] = 0, ["truncated"] = false, ["more"] = false,
                ["alternate_screen"] = false, ["modes"] = Array.Empty<int>(),
            };
            if (region is not null)
                result["region"] = new Dictionary<string, object?> { ["x"] = x, ["y"] = y, ["width"] = width, ["height"] = height };
            if (includeCells) result["cells"] = ConsoleScreen.CellRows(screen, x, y, width, height);
            if (history > 0)
                result["history"] = _closed ? Array.Empty<string>() : ConsoleScreen.History(screen, history);
            return result;
        }
    }

    public Dictionary<string, object?> Wait(Args a, CancellationToken cancel)
    {
        string? text = a.Str("text");
        long timeout = a.Int("timeout_ms") ?? 5000;
        long? sinceRevision = a.Int("since_revision"), idle = a.Int("idle_ms");
        bool exited = a.Bool("exited", false);
        if (timeout is < 0 or > 60000 || (idle is not null && (idle < 0 || idle > 10000)))
            throw new ToolError("timeout_ms: 0..60000; idle_ms: 0..10000");
        if (text is null && sinceRevision is null && idle is null && !exited)
            throw new ToolError("Supply text, since_revision, idle_ms or exited");
        Require();
        var deadline = DateTime.UtcNow.AddMilliseconds(timeout);
        long lastRevision = -1;
        var stableSince = DateTime.UtcNow;
        while (true)
        {
            var snap = Snapshot();
            var now = DateTime.UtcNow;
            long revision = (long)snap["revision"]!;
            if (revision != lastRevision) { lastRevision = revision; stableSince = now; }
            bool matched = (text is null || ((string)snap["text"]!).Contains(text, StringComparison.Ordinal))
                && (sinceRevision is null || revision > sinceRevision)
                && (idle is null || (now - stableSince).TotalMilliseconds >= idle)
                && (!exited || (!(bool)snap["alive"]! && (bool)snap["eof"]!));
            if (matched || now >= deadline || cancel.IsCancellationRequested)
                return new Dictionary<string, object?> { ["matched"] = matched, ["timed_out"] = !matched, ["snapshot"] = snap };
            lock (_gate) Monitor.Wait(_gate, (int)Math.Max(1, Math.Min(20, (deadline - now).TotalMilliseconds)));
        }
    }

    // ---------------------------------------------------------------- input

    public Dictionary<string, object?> Input(Args a)
    {
        Require();
        lock (_gate) { if (_closed || _targetExited) throw new ToolError("Terminal has exited or is closed"); }
        string? text = a.Str("text"); var keys = a.StrList("keys"); var events = a.Events("events");
        if ((text is not null ? 1 : 0) + (keys is not null ? 1 : 0) + (events is not null ? 1 : 0) != 1)
            throw new ToolError("Supply exactly one of text, keys or events");

        // Validate and encode all input before writing it.
        var plan = new List<object>(); // Each item is an InputRecord array or the string "interrupt".
        if (events is not null)
        {
            if (events.Count is < 1 or > 1000) throw new ToolError("events must contain 1..1000 Windows key records");
            plan.Add(KeyEncoder.FromEvents(events));
        }
        else if (keys is not null)
        {
            if (keys.Count is < 1 or > 1000) throw new ToolError("keys must contain 1..1000 key names");
            GetConsoleMode(_conin, out uint inMode);
            bool processedInput = (inMode & 0x0001) != 0; // ENABLE_PROCESSED_INPUT
            var pending = new List<InputRecord>();
            foreach (var key in keys)
            {
                if (KeyEncoder.IsInterrupt(key) && processedInput)
                {
                    if (pending.Count > 0) { plan.Add(pending.ToArray()); pending.Clear(); }
                    plan.Add("interrupt");
                }
                else pending.AddRange(KeyEncoder.FromKey(key));
            }
            if (pending.Count > 0) plan.Add(pending.ToArray());
        }
        else
        {
            if (text!.Length > 65536) throw new ToolError("text must be a string of at most 65536 characters");
            plan.Add(KeyEncoder.FromText(text));
        }

        uint written = 0;
        foreach (var step in plan)
        {
            if (step is string)
            {
                // Send CTRL_BREAK to the child process group.
                if (!GenerateConsoleCtrlEvent(CtrlBreakEvent, (uint)_targetPid)
                    && !GenerateConsoleCtrlEvent(CtrlBreakEvent, 0))
                    throw new ToolError($"Could not send the interrupt (error {Marshal.GetLastWin32Error()})");
                written++;
            }
            else written += WriteRecords((InputRecord[])step);
        }
        return new Dictionary<string, object?> { ["written"] = written };
    }

    private uint WriteRecords(InputRecord[] records)
    {
        uint total = 0;
        for (int offset = 0; offset < records.Length;)
        {
            var chunk = records.Skip(offset).Take(256).ToArray();
            if (!WriteConsoleInputW(_conin, chunk, (uint)chunk.Length, out uint n))
                throw new ToolError($"Could not write console input (error {Marshal.GetLastWin32Error()})");
            if (n == 0) throw new ToolError("Console input made no progress");
            total += n;
            offset += (int)n;
        }
        return total;
    }

    public Dictionary<string, object?> Mouse(Args a)
    {
        long x = a.Int("x")!.Value, y = a.Int("y")!.Value;
        string action = a.Str("action") ?? "press", button = a.Str("button") ?? "left";
        var modifiers = a.StrList("modifiers");
        Require();
        var screen = Refresh() ?? _screen ?? throw new ToolError("The visible terminal window is not available");
        lock (_gate) { if (_closed || _targetExited) throw new ToolError("Terminal has exited or is closed"); }
        if (x < 1 || x > screen.Columns || y < 1 || y > screen.Rows)
            throw new ToolError("Mouse coordinates are one-based and must be in the screen");
        if (action is not ("press" or "release" or "move" or "wheel")) throw new ToolError("action: press, release, move, wheel");
        var buttons = new Dictionary<string, uint> { ["left"] = 0x1, ["right"] = 0x2, ["middle"] = 0x4, ["none"] = 0, ["up"] = 0, ["down"] = 0 };
        if (!buttons.ContainsKey(button)) throw new ToolError("button: left, middle, right, none, up, down");
        if ((action == "wheel") != (button is "up" or "down"))
            throw new ToolError("wheel requires button up/down; other actions require left/middle/right/none");
        if (action is "press" or "release" && button == "none") throw new ToolError("press/release requires left/middle/right");
        var mods = new HashSet<string>(modifiers ?? []);
        if (!mods.IsSubsetOf(new[] { "shift", "alt", "ctrl" })) throw new ToolError("modifiers: shift, alt, ctrl");

        uint control = (mods.Contains("shift") ? 0x10u : 0) | (mods.Contains("ctrl") ? 0x08u : 0) | (mods.Contains("alt") ? 0x02u : 0);
        short bx = (short)(screen.Window.Left + x - 1), by = (short)(screen.Window.Top + y - 1);
        InputRecord record = action switch
        {
            "press" => KeyEncoder.Mouse(bx, by, buttons[button], control, 0),
            "release" => KeyEncoder.Mouse(bx, by, 0, control, 0),
            "move" => KeyEncoder.Mouse(bx, by, buttons[button], control, 0x1),
            _ => KeyEncoder.Mouse(bx, by, button == "up" ? 120u << 16 : unchecked((uint)(-120 << 16)), control, 0x4),
        };
        return new Dictionary<string, object?> { ["written"] = WriteRecords([record]) };
    }

    // ---------------------------------------------------------------- close

    public Dictionary<string, object?> Close()
    {
        lock (_gate)
        {
            if (!_started || _closed) return new Dictionary<string, object?> { ["closed"] = true };
        }
        int pid = _targetPid;
        CloseInternal();
        return new Dictionary<string, object?> { ["closed"] = true, ["pid"] = pid, ["exit_code"] = _exitCode ?? 1 };
    }

    private void CloseInternal()
    {
        lock (_gate)
        {
            if (_closing)
            {
                while (_closing) Monitor.Wait(_gate);
                return;
            }
            if (_closed) return;
            _closing = true;
        }
        try
        {
            // Keep the last frame so the client can read it after close.
            var last = ConsoleScreen.Read(_defaultAttributes);
            lock (_gate)
            {
                if (last is not null) _screen = last;
                _stopThreads = true;
                if (_job != IntPtr.Zero) { TerminateJobObject(_job, 1); CloseHandle(_job); _job = IntPtr.Zero; }
            }
            if (_conin != IntPtr.Zero && _conin != new IntPtr(-1)) { CloseHandle(_conin); _conin = IntPtr.Zero; }
            if (_conhost != IntPtr.Zero) { WaitForSingleObject(_conhost, 2000); CloseHandle(_conhost); _conhost = IntPtr.Zero; }
            if (_conhostThread != IntPtr.Zero) { CloseHandle(_conhostThread); _conhostThread = IntPtr.Zero; }
            try { _pipe?.Dispose(); } catch { }
            _pipe = null; _pipeWriter = null;
            FreeConsole();
        }
        finally
        {
            lock (_gate)
            {
                _closed = true; _closing = false; _targetExited = true;
                Monitor.PulseAll(_gate);
            }
        }
    }

    // ---------------------------------------------------------------- screenshot

    public (byte[] Png, Dictionary<string, object?> Metadata) Screenshot(Args a)
    {
        if (!a.Bool("cursor", true)) throw new ToolError("Cursor overrides have been removed; captures show the native cursor as drawn");
        Require();
        var region = a.IntList("region");
        long scale = a.Int("scale") ?? 1;
        ScreenData screen;
        lock (_gate)
        {
            Capture.Validate(_columns, _rows, region, scale);
            if (_closed || _hwnd == IntPtr.Zero || _screen is null) throw new ToolError("The visible terminal window is not available");
            screen = _screen;
        }
        var fresh = Refresh() ?? screen;
        long revision; lock (_gate) revision = _revision;
        IntPtr output = ConsoleScreen.OpenOutput();
        try { return Capture.Take(_hwnd, output, fresh.Columns, fresh.Rows, region, (int)scale, revision); }
        finally { CloseHandle(output); }
    }

    // ---------------------------------------------------------------- helpers

    private static string Quote(string s) => "\"" + s + "\"";

    /// <summary>Quote arguments with the Windows list2cmdline rules.</summary>
    public static string ListToCommandLine(IEnumerable<string> args)
    {
        var sb = new StringBuilder();
        foreach (var arg in args)
        {
            if (sb.Length > 0) sb.Append(' ');
            bool needQuote = arg.Length == 0 || arg.Contains(' ') || arg.Contains('\t');
            if (needQuote) sb.Append('"');
            int backslashes = 0;
            foreach (char c in arg)
            {
                if (c == '\\') backslashes++;
                else if (c == '"') { sb.Append('\\', backslashes * 2 + 1).Append('"'); backslashes = 0; }
                else { sb.Append('\\', backslashes).Append(c); backslashes = 0; }
            }
            sb.Append('\\', backslashes);
            if (needQuote) { sb.Append('\\', backslashes).Append('"'); }
        }
        return sb.ToString();
    }

    /// <summary>Find an executable in the current directory or PATH using PATHEXT.</summary>
    private static string? Which(string command, Dictionary<string, string> environment, string directory)
    {
        var pathext = (environment.GetValueOrDefault("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries);
        IEnumerable<string> Variants(string basePath)
        {
            if (pathext.Any(e => basePath.EndsWith(e, StringComparison.OrdinalIgnoreCase))) yield return basePath;
            else { foreach (var e in pathext) yield return basePath + e; yield return basePath; }
        }
        bool hasDirectory = command.Contains('\\') || command.Contains('/') || Path.IsPathRooted(command);
        var directories = hasDirectory ? new[] { "" }
            : new[] { directory }.Concat((environment.GetValueOrDefault("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries));
        foreach (var dir in directories)
        {
            string candidate = Path.GetFullPath(dir.Length == 0 ? command : Path.Combine(dir.Trim('"'), command), directory);
            foreach (var variant in Variants(candidate))
                if (File.Exists(variant)) return Path.GetFullPath(variant);
        }
        return null;
    }

    private static IntPtr BuildEnvironmentBlock(Dictionary<string, string> environment)
    {
        var sorted = environment.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase);
        string block = string.Concat(sorted.Select(kv => $"{kv.Key}={kv.Value}\0")) + "\0";
        return Marshal.StringToHGlobalUni(block);
    }
}
