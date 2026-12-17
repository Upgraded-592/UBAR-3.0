using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using UbarShared.Configuration;

namespace Ubar3;

public sealed class WeatherModule : IUbarModule
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private ModuleContext? _ctx;
    private DispatcherQueue? _uiDispatcher;
    private Border? _host;
    private TextBlock? _tempText;
    private FontIcon? _icon;
    private DispatcherTimer? _timer;
    private GeneralSettings? _settings;

    public string Id => "weather";
    public string DisplayName => "Weather";
    public string Glyph => "\uE97E";
    public ModuleAlignment DefaultAlignment => ModuleAlignment.Right;
    public int DefaultOrder => 2;

    public FrameworkElement Initialize(ModuleContext ctx)
    {
        _ctx = ctx;
        _uiDispatcher = DispatcherQueue.GetForCurrentThread();
        _settings = SettingsStore.LoadGeneralSettings();

        var backgroundBrush = UiTokens.CardBackground;
        var textBrush = UiTokens.CardForeground;

        _host = UiTokens.Round(new Border
        {
            Background = backgroundBrush,
            Padding = new Thickness(10, 6, 10, 6),
            VerticalAlignment = VerticalAlignment.Center,
        }, 12);

        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };

        _icon = UiTokens.Icon(new FontIcon
        {
            Glyph = "\u2600", // ☀ default sunny
            FontFamily = new FontFamily("Segoe UI Symbol"), // monochrome, consistent with the temp modules
            Foreground = textBrush,
            VerticalAlignment = VerticalAlignment.Center,
        }, 3);
        panel.Children.Add(_icon);

        _tempText = UiTokens.Text(new TextBlock
        {
            Text = "--°",
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = textBrush,
            VerticalAlignment = VerticalAlignment.Center,
        });
        panel.Children.Add(_tempText);

        _host.Child = panel;

        var intervalMinutes = _settings?.WeatherRefreshInterval > 0 ? _settings.WeatherRefreshInterval : 15;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(intervalMinutes) };
        _timer.Tick += async (_, _) => await FetchWeatherAsync();
        UiTokens.Changed += OnSettingsChanged; // timer and first fetch start in OnEnabled

        return _host;
    }

    // Settings window edits arrive through the live reload; refetch only when a weather field changed.
    private void OnSettingsChanged()
    {
        var s = UiTokens.General;
        if (_settings != null && WeatherKey(s) == WeatherKey(_settings)) return;
        _settings = s;
        if (_timer != null)
            _timer.Interval = TimeSpan.FromMinutes(s.WeatherRefreshInterval > 0 ? s.WeatherRefreshInterval : 15);
        if (_enabled) _ = FetchWeatherAsync(); // a disabled module only remembers the new settings
    }

    private bool _enabled, _fetching, _refetch;

    private static string WeatherKey(GeneralSettings s) => FormattableString.Invariant(
        $"{s.WeatherLocationMode}|{s.WeatherCityName}|{s.WeatherLatitude}|{s.WeatherLongitude}|{s.WeatherUnits}|{s.WeatherRefreshInterval}|{s.WeatherShowForecast}|{s.WeatherApiKey}");

    private async Task FetchWeatherAsync()
    {
        if (!_enabled) return;
        if (_fetching) { _refetch = true; return; } // one request at a time; rerun once with the latest settings
        _fetching = true;
        try
        {
            await FetchWeatherCoreAsync();
        }
        finally
        {
            _fetching = false;
        }
        if (_refetch && _enabled) { _refetch = false; await FetchWeatherAsync(); }
    }

    private async Task FetchWeatherCoreAsync()
    {
        Logger.Log("[WeatherModule] Fetching weather");
        try
        {
            if (_settings == null) _settings = SettingsStore.LoadGeneralSettings();
            
            // Check environment variable first, then fall back to settings
            string apiKey = Environment.GetEnvironmentVariable("TOMORROW_API_KEY") 
                ?? _settings.WeatherApiKey;
            
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                UpdateUI("--°", "\u2600", "No API key configured (set TOMORROW_API_KEY env var or in settings)");
                return;
            }

            string query;
            string? city = null;

            if (_settings.WeatherLocationMode == "manual" &&
                (_settings.WeatherLatitude != 0 || _settings.WeatherLongitude != 0))
            {
                // Invariant culture: some locales format decimals with commas
                query = FormattableString.Invariant($"{_settings.WeatherLatitude},{_settings.WeatherLongitude}");
            }
            else if (_settings.WeatherLocationMode == "manual" && !string.IsNullOrWhiteSpace(_settings.WeatherCityName))
            {
                query = Uri.EscapeDataString(_settings.WeatherCityName);
                city = _settings.WeatherCityName;
            }
            else
            {
                // Automatic: Windows location service (WiFi triangulation) when
                // allowed, otherwise IP geolocation; last resort auto:ip.
                var loc = await LocationService.GetLocationAsync();
                if (loc is { } l)
                {
                    query = FormattableString.Invariant($"{l.Lat:F4},{l.Lon:F4}");
                    city = l.City;
                }
                else
                {
                    query = "auto:ip";
                }
            }

            string units = _settings.WeatherUnits == "imperial" ? "imperial" : "metric";
            string url = $"https://api.tomorrow.io/v4/weather/realtime?location={query}&apikey={Uri.EscapeDataString(apiKey)}&units={units}";

            var response = await _http.GetStringAsync(url);
            using var doc = JsonDocument.Parse(response);

            var data = doc.RootElement.GetProperty("data");
            var values = data.GetProperty("values");
            double temp = values.GetProperty("temperature").GetDouble();
            int weatherCode = values.GetProperty("weatherCode").GetInt32();
            string conditionText = GetConditionText(weatherCode);

            string iconGlyph = MapConditionToGlyph(weatherCode, conditionText);
            string unitSymbol = units == "imperial" ? "°F" : "°C";
            string tooltip = string.IsNullOrWhiteSpace(city) ? conditionText : $"{conditionText} — {city}";
            if (_settings.WeatherShowForecast)
                tooltip += await ForecastTextAsync(query, apiKey, units, unitSymbol);

            UpdateUI($"{temp:F0}{unitSymbol}", iconGlyph, tooltip);
        }
        catch (HttpRequestException ex)
        {
            Logger.Log($"[WeatherModule] Network error: {ex.Message}");
            UpdateUI("--°", "\u2600", "Network error");
        }
        catch (JsonException ex)
        {
            Logger.Log($"[WeatherModule] JSON parse error: {ex.Message}");
            UpdateUI("--°", "\u2600", "Parse error");
        }
        catch (Exception ex)
        {
            Logger.Log($"[WeatherModule] Unexpected error: {ex.Message}");
            UpdateUI("--°", "\u2600", "Error");
        }
    }

    // Next three days for the tooltip. A second API call, so a failure here keeps the current weather.
    private async Task<string> ForecastTextAsync(string query, string apiKey, string units, string unitSymbol)
    {
        try
        {
            var json = await _http.GetStringAsync(
                $"https://api.tomorrow.io/v4/weather/forecast?location={query}&timesteps=1d&apikey={Uri.EscapeDataString(apiKey)}&units={units}");
            using var doc = JsonDocument.Parse(json);
            var lines = new List<string>();
            foreach (var day in doc.RootElement.GetProperty("timelines").GetProperty("daily").EnumerateArray().Take(3))
            {
                var v = day.GetProperty("values");
                var date = day.GetProperty("time").GetDateTimeOffset().LocalDateTime.Date;
                string name = date == DateTime.Today ? "Today" : date.ToString("ddd");
                string cond = v.TryGetProperty("weatherCodeMax", out var c) ? GetConditionText(c.GetInt32()) : "";
                lines.Add($"{name}  {v.GetProperty("temperatureMax").GetDouble():F0}{unitSymbol} / {v.GetProperty("temperatureMin").GetDouble():F0}{unitSymbol}  {cond}");
            }
            return lines.Count == 0 ? "" : "\n\n" + string.Join("\n", lines);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException or TaskCanceledException or FormatException)
        {
            Logger.Log($"[WeatherModule] Forecast failed: {ex.GetType().Name}");
            return "";
        }
    }

    private void UpdateUI(string temp, string iconGlyph, string tooltip)
    {
        if (_uiDispatcher == null) return;
        _uiDispatcher.TryEnqueue(() =>
        {
            if (_tempText != null) _tempText.Text = temp;
            if (_icon != null) _icon.Glyph = iconGlyph;
            if (_host != null) ToolTipService.SetToolTip(_host, tooltip);
        });
    }

    // Tomorrow.io v4 weatherCode → condition name.
    // Reference: https://docs.tomorrow.io/reference/weather-codes
    // (realtime returns the compact 4-digit codes, not the 5-digit day/night ones)
    private static string GetConditionText(int weatherCode)
    {
        return weatherCode switch
        {
            1000 => "Clear, Sunny",
            1100 => "Mostly Clear",
            1101 => "Partly Cloudy",
            1102 => "Mostly Cloudy",
            1001 => "Cloudy",
            2000 => "Fog",
            2100 => "Light Fog",
            3000 => "Light Wind",
            3001 => "Wind",
            3002 => "Strong Wind",
            4000 => "Drizzle",
            4001 => "Rain",
            4200 => "Light Rain",
            4201 => "Heavy Rain",
            5000 => "Snow",
            5001 => "Flurries",
            5100 => "Light Snow",
            5101 => "Heavy Snow",
            6000 => "Freezing Drizzle",
            6001 => "Freezing Rain",
            6200 => "Light Freezing Rain",
            6201 => "Heavy Freezing Rain",
            7000 => "Ice Pellets",
            7101 => "Heavy Ice Pellets",
            7102 => "Light Ice Pellets",
            8000 => "Thunderstorm",
            _ => "Unknown"
        };
    }

    // Tomorrow.io weatherCode → monochrome Segoe UI Symbol glyph.
    // Supplementary-plane escapes MUST use \U with 8 hex digits (\u is exactly 4).
    private static string MapConditionToGlyph(int code, string text)
    {
        return code switch
        {
            1000 => "\u2600",       // ☀ Clear
            1100 => "\U0001F325",   // 🌤 Mostly Clear
            1101 => "\u26C5",       // ⛅ Partly Cloudy
            1102 => "\u2601",       // ☁ Mostly Cloudy
            1001 => "\u2601",       // ☁ Cloudy
            2000 => "\U0001F32B",   // 🌫 Fog
            2100 => "\U0001F32B",   // 🌫 Light Fog
            3000 => "\U0001F32C",   // 🌬 Light Wind
            3001 => "\U0001F32C",   // 🌬 Wind
            3002 => "\U0001F32C",   // 🌬 Strong Wind
            4000 => "\U0001F327",   // 🌧 Drizzle
            4001 => "\U0001F327",   // 🌧 Rain
            4200 => "\U0001F327",   // 🌧 Light Rain
            4201 => "\U0001F327",   // 🌧 Heavy Rain
            5000 => "\u2744",       // ❄ Snow
            5001 => "\u2744",       // ❄ Flurries
            5100 => "\u2744",       // ❄ Light Snow
            5101 => "\U0001F328",   // 🌨 Heavy Snow
            6000 => "\U0001F328",   // 🌨 Freezing Drizzle
            6001 => "\U0001F328",   // 🌨 Freezing Rain
            6200 => "\U0001F328",   // 🌨 Light Freezing Rain
            6201 => "\U0001F328",   // 🌨 Heavy Freezing Rain
            7000 => "\U0001F328",   // 🌨 Ice Pellets
            7101 => "\U0001F328",   // 🌨 Heavy Ice Pellets
            7102 => "\U0001F328",   // 🌨 Light Ice Pellets
            8000 => "\u26C8",       // ⛈ Thunderstorm
            _ => "\u2600"           // ☀ Default
        };
    }

    public void OnEnabled()
    {
        _enabled = true;
        _timer?.Start();
        _ = FetchWeatherAsync();
    }

    public void OnDisabled()
    {
        _enabled = false;
        _refetch = false;
        _timer?.Stop();
    }

    public void Dispose()
    {
        _enabled = false;
        UiTokens.Changed -= OnSettingsChanged;
        _timer?.Stop();
        _timer = null;
        _http.Dispose();
    }
}