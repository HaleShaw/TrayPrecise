using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using TrayPrecise.Infrastructure.Configuration;

namespace TrayPrecise.UI;

internal static class Program
{
    private const int StandardOutput = -11;
    private const uint ParentProcess = 0xFFFFFFFF;

    private const string Help = """
        TrayPrecise

        -show          打开主窗口，也可唤出已运行的实例。
        -background    启动到托盘，供开机自启使用。
        -safe-mode     打开主窗口，并在本次运行中暂停自动套用规则和重放隐藏记录。
        -help, -h, /?  显示此帮助。
        -version, -v   显示软件版本。
        """;

    [STAThread]
    private static int Main(string[] args)
    {
        var options = new CommandLineOptions(args);
        if (options.HelpRequested) return WriteOutput(Help);
        if (options.VersionRequested) return WriteOutput(CommandLineOptions.VersionOf(typeof(Program).Assembly));

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }

    private static int WriteOutput(string text)
    {
        // Keep stdout supplied by a pipe or file. A GUI app started directly
        // from a terminal may need to attach to its parent's console.
        var stdout = GetStdHandle(StandardOutput);
        if (GetFileType(stdout) == 0)
        {
            if (!AttachConsole(ParentProcess)) return 0;
            stdout = GetStdHandle(StandardOutput);
        }

        var line = text + Environment.NewLine;
        // Write Unicode directly to a console and UTF-8 to redirected streams.
        if (WriteConsoleW(stdout, line, (uint)line.Length, out _, 0)) return 0;
        try
        {
            using var stream = Console.OpenStandardOutput();
            stream.Write(Encoding.UTF8.GetBytes(line));
            return 0;
        }
        catch (IOException)
        {
            return 1;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GetStdHandle(int standardHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(nint file);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WriteConsoleW(nint output, string buffer, uint length, out uint written, nint reserved);
}
