using System.Diagnostics;
using System.IO.Pipes;

namespace FitOSC;

/// <summary>
/// Keeps FitOSC to one copy per user. A second launch brings the open window to the front and exits.
/// </summary>
internal sealed class SingleInstance : IDisposable
{
    // Without Global\, .NET on Linux shares a name only within one login session, and desktop launchers start each app
    // in its own. Windows sessions already belong to one user.
    private static readonly string LockName =
        OperatingSystem.IsWindows() ? @"Local\FitOSC.exe" : $@"Global\FitOSC-{Environment.UserName}";

    // Pipe names are shared by everyone on the PC.
    private static readonly string PipeName =
        OperatingSystem.IsWindows() ? $"FitOSC-{Process.GetCurrentProcess().SessionId}" : $"FitOSC-{Environment.UserName}";

    private static readonly TimeSpan ShowTimeout = TimeSpan.FromSeconds(2);

    private readonly Mutex _lock;

    private SingleInstance(Mutex held) => _lock = held;

    /// <summary>Claims the only copy, or shows the window of the one already open and returns null.</summary>
    public static SingleInstance? ClaimOrShowOpenWindow()
    {
        var held = new Mutex(true, LockName, out var first);
        if (first)
            return new SingleInstance(held);

        held.Dispose();
        ShowOpenWindowAsync().GetAwaiter().GetResult();
        return null;
    }

    private static async Task ShowOpenWindowAsync()
    {
#if WINDOWS
        // Only the app the user just started may put a window in front, so that right is passed on.
        WindowsWindow.AllowOthersToTakeFocus();
#endif
        try
        {
            using var timeout = new CancellationTokenSource(ShowTimeout);
            await using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.In,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(timeout.Token);
            // Connecting is the request; the open copy closes the pipe once its window is in front.
            _ = await pipe.ReadAsync(new byte[1], timeout.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            Debug.Print($"The open FitOSC did not answer: {ex.Message}");
        }
    }

    /// <summary>Runs <paramref name="showWindow"/> each time FitOSC is launched again, until the process exits.</summary>
    public async Task ListenAsync(Action showWindow)
    {
        while (true)
        {
            await using var pipe = new NamedPipeServerStream(PipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.WaitForConnectionAsync().ConfigureAwait(false);
            showWindow();
        }
    }

    public void Dispose() => _lock.Dispose();
}
