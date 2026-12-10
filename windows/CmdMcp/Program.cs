using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using static CmdMcp.Native;

namespace CmdMcp;

internal static class Program
{
    public static int Main(string[] args)
    {
        // Use physical pixel coordinates.
        SetProcessDpiAwarenessContext(new IntPtr(-4));

        if (args.Length >= 2 && args[0] == "--keeper")
            return RunKeeper(args[1]);

        return new Server(Console.OpenStandardOutput()).Run(Console.OpenStandardInput());
    }

    /// <summary>
    /// Run the requested program in the visible console. Report its PID and exit status over the pipe.
    /// Keep the console open after the program exits so the client can read or capture its screen.
    /// </summary>
    private static int RunKeeper(string pipeName)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);
            pipe.Connect(10000);
            var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            var reader = new StreamReader(pipe, new UTF8Encoding(false));

            writer.WriteLine(JsonSerializer.Serialize(new { hello = Environment.ProcessId }));
            string? line = reader.ReadLine();
            if (line is null) return 1;

            using var doc = JsonDocument.Parse(line);
            string exe = doc.RootElement.GetProperty("exe").GetString()!;
            string cmdline = doc.RootElement.GetProperty("cmdline").GetString()!;
            string cwd = doc.RootElement.GetProperty("cwd").GetString()!;

            var startup = new StartupInfo { Cb = (uint)Marshal.SizeOf<StartupInfo>() };
            const uint CreateNewProcessGroup = 0x00000200;
            if (!CreateProcessW(exe, new StringBuilder(cmdline), IntPtr.Zero, IntPtr.Zero, false, CreateNewProcessGroup,
                    IntPtr.Zero, cwd, ref startup, out var pi))
            {
                writer.WriteLine(JsonSerializer.Serialize(new { error = $"Could not start {exe} (error {Marshal.GetLastWin32Error()})" }));
                return 1;
            }

            try
            {
                writer.WriteLine(JsonSerializer.Serialize(new { pid = pi.ProcessId }));
                WaitForSingleObject(pi.Process, 0xFFFFFFFF);
                GetExitCodeProcess(pi.Process, out uint exitCode);
                writer.WriteLine(JsonSerializer.Serialize(new { exit = exitCode }));
            }
            finally
            {
                CloseHandle(pi.Thread);
                CloseHandle(pi.Process);
            }

            // Wait until the server closes the pipe.
            while (reader.ReadLine() is not null) { }
            return 0;
        }
        catch
        {
            return 1;
        }
    }
}
