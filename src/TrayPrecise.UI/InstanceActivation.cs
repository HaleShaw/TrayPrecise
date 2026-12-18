using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TrayPrecise.UI;

internal enum ActivationRequest : byte
{
    None,
    Show,
    SafeMode,
}

/// <summary>Delivers window activation requests to the current user's desktop session.</summary>
internal sealed class InstanceActivation : IDisposable
{
    private const byte Accepted = 1;
    private const PipeOptions LocalUserOnly = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
    private static readonly int SessionId = Process.GetCurrentProcess().SessionId;
    private readonly CancellationTokenSource _stop = new();

    public InstanceActivation(string instanceName, Func<ActivationRequest, CancellationToken, Task> activate, Action<Exception> reportError)
    {
        _ = ListenAsync(PipeName(instanceName), activate, reportError, _stop.Token);
    }

    private static string PipeName(string instanceName) => $"{instanceName}.Activation.{SessionId}";

    public static async Task<bool> SendAsync(string instanceName, ActivationRequest request)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var pipe = new NamedPipeClientStream(".", PipeName(instanceName), PipeDirection.InOut, LocalUserOnly);
        try
        {
            await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
            // Windows gives a launcher in the foreground permission to pass
            // activation to the running instance that owns the window.
            if (GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var processId))
                AllowSetForegroundWindow(processId);
            await pipe.WriteAsync(new byte[] { (byte)request }, timeout.Token).ConfigureAwait(false);
            var response = new byte[1];
            return await pipe.ReadAsync(response, timeout.Token).ConfigureAwait(false) == 1 && response[0] == Accepted;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static async Task ListenAsync(string pipeName, Func<ActivationRequest, CancellationToken, Task> activate,
        Action<Exception> reportError, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, LocalUserOnly);
                await pipe.WaitForConnectionAsync(stop).ConfigureAwait(false);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                timeout.CancelAfter(TimeSpan.FromSeconds(4));
                var buffer = new byte[1];
                if (await pipe.ReadAsync(buffer, timeout.Token).ConfigureAwait(false) != 1) continue;
                var request = (ActivationRequest)buffer[0];
                if (request is not (ActivationRequest.Show or ActivationRequest.SafeMode)) continue;
                await activate(request, timeout.Token).ConfigureAwait(false);
                await pipe.WriteAsync(new byte[] { Accepted }, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                if (stop.IsCancellationRequested) return;
                reportError(ex);
                // Yield even when creating a listener failed before the first await.
                await Task.Delay(200).ConfigureAwait(false);
            }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);
}
