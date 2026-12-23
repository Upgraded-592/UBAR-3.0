
namespace UbarFlyout.Protocol;

public sealed class FlyoutMessage
{
    public string Type { get; set; } = "Command";
    public string Action { get; set; } = "";
    public string FlyoutId { get; set; } = "";

    public string RequestId { get; set; } = "";
    public string? Payload { get; set; }

    public int ScreenX { get; set; }
    public int ScreenY { get; set; }
    public int ScreenLeft { get; set; }
    public int ScreenTop { get; set; }
    public int ScreenRight { get; set; }
    public int ScreenBottom { get; set; }
}

public sealed class BluetoothDeviceDto
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Status { get; set; } = "";
    public bool IsConnected { get; set; }
    public bool IsPaired { get; set; }
    public bool CanConnect { get; set; }
}

public sealed class BluetoothStateDto
{
    public bool RadioAvailable { get; set; }
    public bool RadioOn { get; set; }
    public string Status { get; set; } = "";
    public List<BluetoothDeviceDto> Devices { get; set; } = new();
}

public sealed class BluetoothActionDto
{
    public string DeviceId { get; set; } = "";
    public string? Name { get; set; }
    public bool? Enabled { get; set; }
}

public sealed class BluetoothResultDto
{
    public bool Success { get; set; }
    public string Message { get; set; } = "";
    public BluetoothStateDto? State { get; set; }
}
