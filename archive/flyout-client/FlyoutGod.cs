using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace Ubar3;

/// <summary>
/// Controls the persistent external WinUI flyout host.
/// </summary>
public static class FlyoutGod
{
    private const string PipeName = "UBAR3.FlyoutHost";
    private const string HostExecutable = "UbarFlyout.exe";

    private static readonly SemaphoreSlim RequestLock = new(1, 1);

    private static Process? _hostProcess;

    public static async Task ShowAsync(
        string flyoutId,
        int screenX,
        int screenY,
        CancellationToken cancellationToken = default)
    {
        await SendRequestAsync(
            new FlyoutRequest("show", flyoutId, screenX, screenY),
            startHost: true,
            cancellationToken);
    }

    public static async Task HideAsync(
        CancellationToken cancellationToken = default)
    {
        await SendRequestAsync(
            new FlyoutRequest("hide", string.Empty, 0, 0),
            startHost: false,
            cancellationToken);
    }

    /// <summary>
    /// Stops the flyout host when UBAR is closing.
    /// </summary>
    public static async Task ShutdownAsync(
        CancellationToken cancellationToken = default)
    {
        await SendRequestAsync(
            new FlyoutRequest("shutdown", string.Empty, 0, 0),
            startHost: false,
            cancellationToken);

        if (_hostProcess is not null)
        {
            try
            {
                await _hostProcess.WaitForExitAsync(cancellationToken);
            }
            catch (InvalidOperationException)
            {
                // The process has already exited.
            }
            finally
            {
                _hostProcess.Dispose();
                _hostProcess = null;
            }
        }
    }

    private static async Task SendRequestAsync(
        FlyoutRequest request,
        bool startHost,
        CancellationToken cancellationToken)
    {
        await RequestLock.WaitAsync(cancellationToken);

        try
        {
            if (startHost)
            {
                EnsureHostStarted();
            }
            else if (_hostProcess is null || _hostProcess.HasExited)
            {
                return;
            }
            using var pipe = new NamedPipeClientStream(
                ".",
                PipeName,
                PipeDirection.Out,
                PipeOptions.Asynchronous);

            await pipe.ConnectAsync(3000, cancellationToken);

            await using var writer = new StreamWriter(
                pipe,
                new UTF8Encoding(false),
                leaveOpen: true);

            await writer.WriteLineAsync(
                JsonSerializer.Serialize(request).AsMemory(),
                cancellationToken);

            await writer.FlushAsync(cancellationToken);
        }
        finally
        {
            RequestLock.Release();
        }
    }

    /// <summary>
    /// Starts the flyout host if it is not already running. Safe to call at UBAR
    /// startup and repeatedly afterwards — it never throws.
    /// </summary>
    public static void StartHost()
    {
        try
        {
            EnsureHostStarted();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[FlyoutGod] Could not start flyout host: {ex.Message}");
        }
    }

    private static void EnsureHostStarted()
    {
        if (_hostProcess is { HasExited: false })
            return;

        string? executablePath = LocateHostExecutable();

        if (executablePath is null)
        {
            throw new FileNotFoundException(
                "The flyout host executable was not found. Build the UbarFlyout project so " +
                "UbarFlyout.exe sits beside UBAR, under an \"UbarFlyout\" folder next to " +
                "Ubar 3.0.exe, or in ..\\UbarFlyout\\bin of the solution folder.");
        }

        _hostProcess = Process.Start(new ProcessStartInfo
        {
            FileName = executablePath,
            WorkingDirectory = Path.GetDirectoryName(executablePath)!,
            UseShellExecute = false,
            CreateNoWindow = true
        });

        if (_hostProcess is null)
        {
            throw new InvalidOperationException(
                "Failed to start the UBAR flyout host.");
        }
    }

    /// <summary>
    /// Finds UbarFlyout.exe only inside UBAR's own folder: beside the app, or in its "UbarFlyout"
    /// subfolder (see the StageUbarFlyoutHost build target). Folders above the app are never
    /// searched in a release build, because any user can create e.g. C:\UbarFlyout\bin and plant
    /// an exe there. Debug builds may also use the UbarFlyout project's own bin output.
    /// </summary>
    private static string? LocateHostExecutable()
    {
        if (_hostExecutablePath is { } cached && File.Exists(cached))
            return cached;

        foreach (var path in new[]
        {
            Path.Combine(AppContext.BaseDirectory, HostExecutable),
            Path.Combine(AppContext.BaseDirectory, "UbarFlyout", HostExecutable),
        })
        {
            if (File.Exists(path)) return _hostExecutablePath = path;
        }

#if DEBUG
        // Developer builds only: the solution's UbarFlyout\bin, found by walking up to the solution root.
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (int depth = 0; depth < 8 && directory is not null; depth++, directory = directory.Parent)
        {
            if (!File.Exists(Path.Combine(directory.FullName, "UbarModern.slnx"))) continue;
            string flyoutBin = Path.Combine(directory.FullName, "UbarFlyout", "bin");
            if (!Directory.Exists(flyoutBin)) return null;
            return _hostExecutablePath = Directory
                .GetFiles(flyoutBin, HostExecutable, SearchOption.AllDirectories)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
#endif
        return null;
    }

    private static string? _hostExecutablePath;

    private sealed record FlyoutRequest(
        string Action,
        string FlyoutId,
        int X,
        int Y);
}