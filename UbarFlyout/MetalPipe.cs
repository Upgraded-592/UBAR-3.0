//IMPORTANT, BEFORE READING, DO NOT DROP ME ON YOUR FOOT OR ON SOLID GROUND, IT WILL HURT YOUR FOOT OR EARS

using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace UbarFlyout;

public sealed record FlyoutCommand(
    string Action,
    string FlyoutId,
    int ScreenX,
    int ScreenY,
    int ScreenLeft,
    int ScreenTop,
    int ScreenRight,
    int ScreenBottom
);
public sealed class FlyoutPipeServer : IDisposable
{
    public event Action<FlyoutCommand>? CommandReceived;
    private const string PipeName = "UBAR3.FlyoutHost";

    private readonly CancellationTokenSource _cts = new();
    private Task? _serverTask;

    private static readonly string LogPath =
        Path.Combine(Path.GetTempPath(), "UbarFlyout.log");

    private static void Log(string message)
    {
        try
        {
            File.AppendAllText(
                LogPath,
                $"[{DateTime.Now:HH:mm:ss.fff}] {message}{Environment.NewLine}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error message {ex}");
            // Logging must not crash the pipe server.
        }
    }

    public void Start()
    {
        //Log($"[UbarFlyout] Starting pipe server: {PipeName}");

        _serverTask ??= Task.Run(() => ListenAsync(_cts.Token));
    }

    private async Task ListenAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(
                    PipeName,
                    PipeDirection.In,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);
                
                //Log("Waiting for my demise");
                await pipe.WaitForConnectionAsync(cancellationToken);
                //Log("OH SHIT, DEMISE");

                using var reader = new StreamReader(
                    pipe, Encoding.UTF8, leaveOpen: true);

                string? line = await reader.ReadLineAsync(cancellationToken);
                
                if (string.IsNullOrWhiteSpace(line)){
                    Log(":|");
                    continue;
                }

                //Log($"We want to contact you about your car's extended warranty. If not, would you like to help poor children in this totally not scam charity :|... oh yeah and {line}");

                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;

                string action = root.TryGetProperty("Action", out var a)
                    ? a.GetString() ?? "unknown"
                    : "unknown";

                string flyoutId = root.TryGetProperty("FlyoutId", out var f)
                    ? f.GetString() ?? string.Empty
                    : string.Empty;

                int screenX = root.TryGetProperty("ScreenX", out var x)
                    ? x.GetInt32()
                    : 0;

                int screenY = root.TryGetProperty("ScreenY", out var y)
                    ? y.GetInt32()
                    : 0;
                int screenLeft = root.TryGetProperty("ScreenLeft", out var left)
                    ? left.GetInt32()
                    : screenX;

                int screenTop = root.TryGetProperty("ScreenTop", out var top)
                    ? top.GetInt32()
                    : screenY;

                int screenRight = root.TryGetProperty("ScreenRight", out var right)
                    ? right.GetInt32()
                    : screenX;

                int screenBottom = root.TryGetProperty("ScreenBottom", out var bottom)
                    ? bottom.GetInt32()
                    : screenY;

                var command = new FlyoutCommand(
                    action,
                    flyoutId,
                    screenX,
                    screenY,
                    screenLeft,
                    screenTop,
                    screenRight,
                    screenBottom
                );

                //Log(
                //    $"Command: {command.Action} | " +
                //    $"Flyout: {command.FlyoutId} | " +
                //    $"Position: ({command.ScreenX}, {command.ScreenY}) | " +
                //    $"Bounds: ({command.ScreenLeft}, {command.ScreenTop}) - " +
                //    $"({command.ScreenRight}, {command.ScreenBottom})");
                CommandReceived?.Invoke(command);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Log($"[UbarFlyout] Pipe error: {ex.Message}");
                await Task.Delay(250, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
    }
}