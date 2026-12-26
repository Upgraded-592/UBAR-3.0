namespace Ubar3;

/// <summary>Turns the printer's stage number (stg_cur) into what it is doing. Numbers as in Bambu Studio's get_stage_string.</summary>
public static class BambuStage
{
    /// <summary>Phase is Printing, Calibrating or Preparing; Step names the stage, or is null when there is none to name.</summary>
    public static (string Phase, string? Step) Describe(string state, int stage, int layer)
    {
        if (Calibration(stage) is string calibration) return ("Calibrating", calibration);
        string? step = Other(stage);
        bool printing = layer > 0 || stage is 0 or -1 or 255; // -1 and 255: no stage
        return (printing && state != "PREPARE" ? "Printing" : "Preparing", step);
    }

    private static string? Calibration(int stage) => stage switch
    {
        1 or 40 => "Bed leveling",
        3 => "Vibration compensation",
        8 => "Dynamic flow",
        9 or 57 => "Scanning bed surface",
        12 or 18 => "Micro lidar",
        19 => "Flow ratio",
        25 => "Motor noise",
        36 or 38 => "Measuring motion accuracy",
        37 => "Improving motion accuracy",
        39 => "Nozzle offset",
        43 => "Laser",
        45 or 46 => "BirdsEye camera",
        47 => "Bed leveling, phase 1",
        48 => "Bed leveling, phase 2",
        51 => "Calibration lines",
        53 => "Live view camera",
        56 => "Cutting module offset",
        60 => "Camera offset",
        61 => "Blade holder position",
        65 => "Nozzle clump detection",
        _ => null,
    };

    private static string? Other(int stage) => stage switch
    {
        2 => "Heating bed",
        4 => "Changing filament",
        7 => "Heating nozzle",
        10 => "Inspecting first layer",
        11 => "Identifying build plate",
        13 => "Homing toolhead",
        14 => "Cleaning nozzle",
        15 => "Checking nozzle temperature",
        22 => "Unloading filament",
        24 => "Loading filament",
        29 => "Cooling chamber",
        49 => "Heating chamber",
        50 => "Adjusting bed temperature",
        54 => "Waiting for bed temperature",
        58 => "Preheating for first layer",
        63 => "Waiting for chamber temperature",
        64 => "Preparing hotend",
        66 => "Purifying chamber air",
        69 => "Cooling nozzle",
        72 => "Detecting hotend type",
        73 => "Checking plate alignment",
        74 or 75 => "Checking bed for objects",
        76 => "Priming nozzle",
        77 => "Preparing AMS",
        82 => "Stabilizing bed temperature",
        _ => null,
    };
}
