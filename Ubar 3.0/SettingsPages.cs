using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using UbarShared.Configuration;

namespace Ubar3;

/// <summary>
/// Settings pages other than Bar layout. Every control edits <see cref="_s"/> and saves it (debounced);
/// UiTokens' file watcher then applies the change to the bar live, so the bar itself is the preview.
/// Each setting row has a description (also its tooltip and screen-reader help text), a reset button,
/// and an optional condition that disables it when another setting makes it irrelevant.
/// </summary>
public sealed partial class SettingsWindow
{
    private static readonly GeneralSettings Defaults = new();
    private const long MaxImportBytes = 1024 * 1024;

    private GeneralSettings _s = SettingsStore.LoadGeneralSettings();
    private readonly List<Action> _syncs = new();   // re-read every control from _s (after a reset, import or outside edit)
    private readonly List<SearchEntry> _searchIndex = new();
    private readonly Dictionary<string, (NavigationViewItem Item, FrameworkElement Page)> _pages = new();
    private List<Action>? _sectionResets;
    private string _buildingPage = "";
    private string _section = "";
    private NavigationView _nav = null!;
    private Border _pageHost = null!;
    private InfoBar _status = null!;
    private DispatcherQueueTimer? _saveTimer;
    private bool _syncing;
    private bool _dirty;

    private sealed record SearchEntry(string Page, string Section, string Label, string Description, FrameworkElement Row, Control? Control)
    {
        public override string ToString() => $"{Label}  ·  {Section}";
    }

    // ------------------------------------------------------------------ shell

    private FrameworkElement BuildShell()
    {
        _nav = new NavigationView
        {
            PaneDisplayMode = NavigationViewPaneDisplayMode.Left,
            IsBackButtonVisible = NavigationViewBackButtonVisible.Collapsed,
            IsSettingsVisible = false,
            OpenPaneLength = 220,
        };

        var search = new AutoSuggestBox { PlaceholderText = "Search settings", QueryIcon = new SymbolIcon(Symbol.Find) };
        AutomationProperties.SetName(search, "Search settings");
        search.TextChanged += OnSearchTextChanged;
        search.QuerySubmitted += OnSearchSubmitted;
        _nav.AutoSuggestBox = search;

        _status = new InfoBar { IsOpen = false, Margin = new Thickness(24, 12, 24, 0) };
        _pageHost = new Border();
        var body = new Grid();
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.Children.Add(_status);
        Grid.SetRow(_pageHost, 1);
        body.Children.Add(_pageHost);
        _nav.Content = body;

        AddPage("appearance", "Appearance", "", BuildAppearancePage);
        AddPage("layout", "Bar layout", "", BuildLayoutPage);
        AddPage("modules", "Modules", "", BuildModulesPage);
        AddPage("lyrics", "Lyrics", "", BuildLyricsPage);
        AddPage("profiles", "Profiles and backup", "", BuildProfilesPage);

        _nav.SelectionChanged += (_, e) =>
        {
            if (e.SelectedItemContainer?.Tag is string tag) ShowPage(tag);
        };
        _nav.SelectedItem = _pages["appearance"].Item;
        ShowPage("appearance");

        UiTokens.Changed += OnTokensChanged;
        ProfileService.Applying += FlushSave;          // pending edits land before the switch, not over it
        ProfileService.Applied += OnProfileApplied;
        Closed += (_, _) =>
        {
            UiTokens.Changed -= OnTokensChanged;
            ProfileService.Applying -= FlushSave;
            ProfileService.Applied -= OnProfileApplied;
            FlushSave();
        };

        Sync();
        return _nav;
    }

    private void AddPage(string tag, string title, string glyph, Func<FrameworkElement> build)
    {
        _buildingPage = tag;
        var page = build();
        var item = new NavigationViewItem { Content = title, Tag = tag, Icon = new FontIcon { Glyph = glyph } };
        _nav.MenuItems.Add(item);
        _pages[tag] = (item, page);
    }

    private void ShowPage(string tag) => _pageHost.Child = _pages[tag].Page;

    private FrameworkElement BuildLayoutPage()
    {
        var page = BuildContent();
        _searchIndex.Add(new SearchEntry("layout", "Bar layout", "Module positions",
            "Move, reorder, hide or show modules in the Left, Center and Right zones.", page, null));
        return page;
    }

    // ------------------------------------------------------------------ pages

    private FrameworkElement BuildAppearancePage()
    {
        var page = NewPage("Appearance", "Changes show on the bar straight away. Every setting has a reset button on its right.");

        page.Children.Add(BuildPreview());

        Section(page, "Theme");
        ChoiceRow(page, "Theme", "Light or dark controls for the bar menus and this window.",
            new[] { ("System", "Match Windows"), ("Light", "Light"), ("Dark", "Dark") },
            s => s.Theme, v => { _s.Theme = v; ApplyWindowTheme(); });

        Section(page, "Bar");
        SliderRow(page, "Bar height", "Height of the bar in pixels at 100% display scaling. Windows below it move down to make room.",
            24, 200, 1, s => s.BarHeightDip, v => _s.BarHeightDip = (int)v);
        SliderRow(page, "Edge padding", "Space between the screen edges and the first and last module.",
            0, 200, 1, s => s.Appearance.BarPaddingX, v => _s.Appearance.BarPaddingX = v);
        SliderRow(page, "Space between modules", "Gap between modules in the left and right zones.",
            0, 100, 1, s => s.Appearance.ZoneSpacing, v => _s.Appearance.ZoneSpacing = v);
        SliderRow(page, "Space between centre modules", "Gap between modules in the centre zone.",
            0, 100, 1, s => s.Appearance.CenterSpacing, v => _s.Appearance.CenterSpacing = v);
        ColorRow(page, "Bar background", "Colour behind the whole bar. #00000000 is fully transparent.",
            s => s.Appearance.BarBackground, v => _s.Appearance.BarBackground = v);
        ToggleRow(page, "Bar gradient", "Fades the bar background into a second colour.",
            s => s.Appearance.BarGradientEnd.Length > 0,
            v => _s.Appearance.BarGradientEnd = v ? (_s.Appearance.BarGradientEnd.Length > 0 ? _s.Appearance.BarGradientEnd : "#FF0078D4") : "");
        ChoiceRow(page, "Gradient direction", "Which way the colours fade.",
            new[] { ("Horizontal", "Left to right"), ("Vertical", "Top to bottom"), ("Diagonal", "Corner to corner") },
            s => s.Appearance.BarGradientDirection, v => _s.Appearance.BarGradientDirection = v,
            when: () => _s.Appearance.BarGradientEnd.Length > 0);
        ColorRow(page, "Gradient end colour", "Colour at the far end of the bar.",
            s => s.Appearance.BarGradientEnd, v => _s.Appearance.BarGradientEnd = v,
            when: () => _s.Appearance.BarGradientEnd.Length > 0);
        ToggleRow(page, "Move with music", "The gradient shifts on each beat of whatever is playing.",
            s => s.Appearance.BarGradientBeat, v => _s.Appearance.BarGradientBeat = v,
            when: () => _s.Appearance.BarGradientEnd.Length > 0);
        ToggleRow(page, "Middle colour", "Adds a third colour halfway along the gradient.",
            s => s.Appearance.BarGradientMiddle.Length > 0,
            v => _s.Appearance.BarGradientMiddle = v ? (_s.Appearance.BarGradientMiddle.Length > 0 ? _s.Appearance.BarGradientMiddle : "#FF8A2BE2") : "",
            when: () => _s.Appearance.BarGradientEnd.Length > 0);
        ColorRow(page, "Gradient middle colour", "Colour halfway along the bar.",
            s => s.Appearance.BarGradientMiddle, v => _s.Appearance.BarGradientMiddle = v,
            when: () => _s.Appearance.BarGradientEnd.Length > 0 && _s.Appearance.BarGradientMiddle.Length > 0);
        ToggleRow(page, "Bar border", "Thin line along the bottom edge of the bar.",
            s => s.Appearance.ShowBarBorder, v => _s.Appearance.ShowBarBorder = v);
        ToggleRow(page, "Group separators", "Thin line between groups: launchers, system monitors, status icons, time and weather, music.",
            s => s.Appearance.GroupSeparators, v => _s.Appearance.GroupSeparators = v);
        ToggleRow(page, "Running app dots", "Small dot under a launcher whose program is open. Works for launchers that start an .exe.",
            s => s.Appearance.LauncherRunningDots, v => _s.Appearance.LauncherRunningDots = v);
        ToggleRow(page, "Hide for fullscreen apps", "Hides the bar while a game or video is fullscreen on this screen.",
            s => s.AutoHideOnFullscreen, v => _s.AutoHideOnFullscreen = v);

        Section(page, "Text and icons");
        SliderRow(page, "Text size", "Size of module text. Icons and widths grow with it.",
            8, 32, 0.5, s => s.Appearance.TextSize, v => _s.Appearance.TextSize = v);
        ChoiceRow(page, "Font", "Typeface for module text.",
            new[]
            {
                ("", "Windows default"), ("Segoe UI", "Segoe UI"), ("Bahnschrift", "Bahnschrift"),
                ("Cascadia Code", "Cascadia Code"), ("Consolas", "Consolas"), ("Calibri", "Calibri"),
                ("Arial", "Arial"), ("Georgia", "Georgia"),
            },
            s => s.Appearance.FontFamily, v => _s.Appearance.FontFamily = v);
        SliderRow(page, "Icon brightness", "How strongly module icons show. Lower values make them quieter.",
            0.1, 1, 0.05, s => s.Appearance.IconOpacity, v => _s.Appearance.IconOpacity = v);

        Section(page, "Cards");
        SliderRow(page, "Corner rounding", "0 is square corners, 1 is the default, 4 is fully round.",
            0, 4, 0.25, s => s.Appearance.Roundness, v => _s.Appearance.Roundness = v);
        ColorRow(page, "Card colour", "Background of each module card.",
            s => s.Appearance.CardBackground, v => _s.Appearance.CardBackground = v);
        ColorRow(page, "Card text colour", "Text and icon colour on module cards.",
            s => s.Appearance.CardForeground, v => _s.Appearance.CardForeground = v);
        var contrast = InfoRow(page, "Text contrast", "Readability of card text on the card colour (WCAG).");
        _syncs.Add(() => contrast.Text = ContrastText(_s.Appearance.CardForeground, _s.Appearance.CardBackground));

        Section(page, "Accent");
        ToggleRow(page, "Custom accent colour", "Off uses the Windows accent colour.",
            s => s.Appearance.AccentColor.Length > 0,
            v => _s.Appearance.AccentColor = v ? (_s.Appearance.AccentColor.Length > 0 ? _s.Appearance.AccentColor : "#FF0078D4") : "");
        ColorRow(page, "Accent colour", "Highlight colour for icons such as the clock and launcher.",
            s => s.Appearance.AccentColor, v => _s.Appearance.AccentColor = v,
            when: () => _s.Appearance.AccentColor.Length > 0);

        return Scroll(page);
    }

    private FrameworkElement BuildModulesPage()
    {
        var page = NewPage("Modules", "Options for individual modules. To move or hide modules, use Bar layout.");

        Section(page, "Clock");
        ToggleRow(page, "Show seconds", "Off shows hours and minutes only.",
            s => s.ShowClockSeconds, v => _s.ShowClockSeconds = v);
        TextRow(page, "World clocks", "Time zones shown in the clock tooltip, separated by commas, for example UTC, Tokyo Standard Time.",
            s => string.Join(", ", s.WorldClockZones),
            v => _s.WorldClockZones = SplitList(v),
            validate: v =>
            {
                var bad = SplitList(v).Where(id => !TimeZoneInfo.TryFindSystemTimeZoneById(id, out _)).ToList();
                return bad.Count == 0 ? null : $"Unknown time zone: {string.Join(", ", bad)}";
            });

        Section(page, "Weather");
        ChoiceRow(page, "Units", "Temperature and wind units.",
            new[] { ("metric", "Celsius (metric)"), ("imperial", "Fahrenheit (imperial)") },
            s => s.WeatherUnits, v => _s.WeatherUnits = v);
        ChoiceRow(page, "Location", "Automatic uses your network location. Manual uses the city or coordinates below.",
            new[] { ("auto", "Automatic"), ("manual", "Manual") },
            s => s.WeatherLocationMode, v => _s.WeatherLocationMode = v);
        TextRow(page, "City", "Used when Location is Manual and no coordinates are set.",
            s => s.WeatherCityName, v => _s.WeatherCityName = v.Trim(),
            when: () => _s.WeatherLocationMode == "manual");
        NumberRow(page, "Latitude", "Used when Location is Manual. 0 and 0 means use the city instead.",
            -90, 90, s => s.WeatherLatitude, v => _s.WeatherLatitude = v,
            when: () => _s.WeatherLocationMode == "manual");
        NumberRow(page, "Longitude", "Used when Location is Manual. 0 and 0 means use the city instead.",
            -180, 180, s => s.WeatherLongitude, v => _s.WeatherLongitude = v,
            when: () => _s.WeatherLocationMode == "manual");
        SliderRow(page, "Refresh every (minutes)", "How often the weather is fetched.",
            5, 120, 5, s => s.WeatherRefreshInterval, v => _s.WeatherRefreshInterval = (int)v);
        ToggleRow(page, "Forecast in tooltip", "Adds the next three days to the weather tooltip. Uses a second API call per refresh.",
            s => s.WeatherShowForecast, v => _s.WeatherShowForecast = v);
        var key = InfoRow(page, "Tomorrow.io API key", "Set it in the TOMORROW_API_KEY environment variable. The key itself is never shown here.");
        _syncs.Add(() => key.Text = HasValue("TOMORROW_API_KEY") || _s.WeatherApiKey.Length > 0 ? "Set" : "Not set: weather cannot load");

        Section(page, "Sensors");
        SliderRow(page, "Refresh every (seconds)", "How often CPU, RAM, GPU, network and temperatures update. Longer uses less power.",
            1, 10, 1, s => s.MetricsRefreshSeconds, v => _s.MetricsRefreshSeconds = (int)v);

        Section(page, "Warning colours");
        void Levels(string what, string unit, double max, Func<MetricAlerts, double> warn, Action<double> setWarn,
            Func<MetricAlerts, double> critical, Action<double> setCritical)
        {
            SliderRow(page, $"{what}: warning ({unit})", $"{what} turns orange-red at or above this.",
                0, max, 1, s => warn(s.Alerts), setWarn);
            SliderRow(page, $"{what}: critical ({unit})", $"{what} turns red at or above this. Below the warning level, the warning level counts.",
                0, max, 1, s => critical(s.Alerts), setCritical);
        }
        Levels("CPU usage", "%", 100, a => a.CpuUsageWarn, v => _s.Alerts.CpuUsageWarn = v, a => a.CpuUsageCritical, v => _s.Alerts.CpuUsageCritical = v);
        Levels("RAM usage", "%", 100, a => a.RamUsageWarn, v => _s.Alerts.RamUsageWarn = v, a => a.RamUsageCritical, v => _s.Alerts.RamUsageCritical = v);
        Levels("GPU usage", "%", 100, a => a.GpuUsageWarn, v => _s.Alerts.GpuUsageWarn = v, a => a.GpuUsageCritical, v => _s.Alerts.GpuUsageCritical = v);
        Levels("VRAM usage", "%", 100, a => a.VramUsageWarn, v => _s.Alerts.VramUsageWarn = v, a => a.VramUsageCritical, v => _s.Alerts.VramUsageCritical = v);
        Levels("CPU temperature", "°C", 110, a => a.CpuTempWarn, v => _s.Alerts.CpuTempWarn = v, a => a.CpuTempCritical, v => _s.Alerts.CpuTempCritical = v);
        Levels("GPU temperature", "°C", 110, a => a.GpuTempWarn, v => _s.Alerts.GpuTempWarn = v, a => a.GpuTempCritical, v => _s.Alerts.GpuTempCritical = v);

        Section(page, "3D printer");
        TextRow(page, "Printer IP address", "Local IP address of the Bambu Lab printer. Applies when UBAR restarts.",
            s => s.BambuPrinterIp, v => _s.BambuPrinterIp = v.Trim(),
            validate: v => v.Trim().Length == 0 || IPAddress.TryParse(v.Trim(), out _) ? null : "Not an IP address");
        PasswordRow(page, "Printer serial number", "Serial number of the printer. Hidden on screen. Applies when UBAR restarts. "
            + "The access code is kept in Windows Credential Manager, not here.",
            s => s.BambuSerial, v => _s.BambuSerial = v.Trim());
        ActionRow(page, "Trust printer again", "UBAR remembers the printer's security certificate from the first connection and "
            + "refuses a different one, so nobody on the network can pose as the printer. After a printer reset or replacement, "
            + "click this so the next connection trusts its new certificate.", "Trust again", () =>
            {
                bool forgot = CertPins.Forget(BambuMqtt.PinFile, _s.BambuSerial);
                ShowStatus(InfoBarSeverity.Success, forgot ? "Printer certificate forgotten" : "No certificate was remembered",
                    forgot ? "The next connection, within 30 seconds, remembers the printer's current certificate." : "");
                return System.Threading.Tasks.Task.CompletedTask;
            });

        return Scroll(page);
    }

    private FrameworkElement BuildLyricsPage()
    {
        var page = NewPage("Lyrics", "The music flyout runs the Upgraded Lyrics player, which has its own settings.");

        Section(page, "Upgraded Lyrics player", resettable: false);
        var player = InfoRow(page, "Player", "Needs the Microsoft Edge WebView2 runtime. Without it the music flyout uses the basic lyrics view.");
        _syncs.Add(() => player.Text = LyricsWebWindow.IsAvailable() ? "Available" : "Not available: WebView2 runtime missing");
        InfoRow(page, "Player settings",
            "About 120 options (fonts, glow, timing, sources, dots, background) live in the player itself: open the music flyout and "
            + "choose Settings at the top right. Export and import for them are on the same panel.").Text = "In the music flyout";
        var spicy = InfoRow(page, "Spicy Lyrics API key", "Set it in the SPICY_LYRICS_API_KEY environment variable. The key itself is never shown here.");
        _syncs.Add(() => spicy.Text = HasValue("SPICY_LYRICS_API_KEY") ? "Set" : "Not set: Spicy Lyrics is skipped");

        return Scroll(page);
    }

    private FrameworkElement BuildProfilesPage()
    {
        var page = NewPage("Profiles and backup", "Switch between saved setups, save your settings to a file, or start over. "
            + "Launcher apps are not part of a profile or an export.");

        Section(page, "Workspace profiles", resettable: false);
        BuildWorkspaceProfiles(page);

        Section(page, "Profiles", resettable: false);
        ActionRow(page, "Export settings", "Saves appearance and module settings to a .json file. Secrets (API key, printer serial) are left out.",
            "Export…", ExportAsync);
        ActionRow(page, "Import settings", "Loads a .json file exported from UBAR. It is checked first; a bad file changes nothing. "
            + "Your current settings are backed up before anything is replaced.", "Import…", ImportAsync);

        Section(page, "Backup and reset", resettable: false);
        ActionRow(page, "Open settings folder", $"Settings files and backups live in {SettingsStore.GetLocalStatePath()}.",
            "Open folder", () =>
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{SettingsStore.GetLocalStatePath()}\"") { UseShellExecute = true });
                return System.Threading.Tasks.Task.CompletedTask;
            });
        ActionRow(page, "Reset all settings", "Puts every appearance and module setting back to its default. "
            + "A backup is saved first. Secrets and the bar layout are kept.", "Reset all…", ResetAllAsync);

        return Scroll(page);
    }

    private FrameworkElement BuildPreview()
    {
        var accent = UiTokens.Bind(new Ellipse { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center },
            e => e.Fill = UiTokens.AccentBrush);
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        content.Children.Add(UiTokens.Icon(new FontIcon
        {
            Glyph = "",
            Foreground = UiTokens.CardForeground,
            VerticalAlignment = VerticalAlignment.Center,
        }));
        content.Children.Add(UiTokens.Text(new TextBlock
        {
            Text = "12:34  Preview",
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = UiTokens.CardForeground,
            VerticalAlignment = VerticalAlignment.Center,
        }));
        content.Children.Add(accent);

        var card = UiTokens.Round(new Border
        {
            Background = UiTokens.CardBackground,
            Padding = new Thickness(10, 6, 10, 6),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = content,
        }, 12);

        var strip = new Border
        {
            Background = UiTokens.BarBackground,
            BorderBrush = Res("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16, 12, 16, 12),
            Margin = new Thickness(0, 4, 0, 0),
            Child = card,
        };
        AutomationProperties.SetName(strip, "Live preview of a bar module");
        return strip;
    }

    // ------------------------------------------------------------------ rows

    private static StackPanel NewPage(string title, string intro)
    {
        var page = new StackPanel { Spacing = 4, Padding = new Thickness(24, 16, 24, 32), MaxWidth = 960 };
        var heading = new TextBlock { Text = title, Style = (Style)Application.Current.Resources["TitleTextBlockStyle"] };
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level1);
        page.Children.Add(heading);
        page.Children.Add(new TextBlock { Text = intro, TextWrapping = TextWrapping.Wrap, Foreground = Res("TextFillColorSecondaryBrush") });
        return page;
    }

    private static ScrollViewer Scroll(StackPanel page) => new() { Content = page, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

    private void Section(StackPanel page, string title, bool resettable = true)
    {
        var resets = new List<Action>();
        _sectionResets = resets;
        _section = title;

        var header = new Grid { Margin = new Thickness(0, 20, 0, 4) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = new TextBlock
        {
            Text = title,
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetHeadingLevel(text, AutomationHeadingLevel.Level2);
        header.Children.Add(text);

        if (resettable)
        {
            var reset = new HyperlinkButton { Content = "Reset section" };
            AutomationProperties.SetName(reset, $"Reset the {title} section to defaults");
            ToolTipService.SetToolTip(reset, $"Reset every {title} setting to its default");
            reset.Click += (_, _) =>
            {
                foreach (var r in resets) r();
                SaveAndSync();
            };
            Grid.SetColumn(reset, 1);
            header.Children.Add(reset);
        }
        page.Children.Add(header);
    }

    /// <summary>One setting: label and description on the left, its control, then a reset button.</summary>
    private void Row(StackPanel page, string label, string description, FrameworkElement element, Control control,
        Action reset, Func<bool>? when)
    {
        AutomationProperties.SetName(control, label);
        AutomationProperties.SetHelpText(control, description);
        ToolTipService.SetToolTip(control, description);

        var resetButton = new Button
        {
            Content = new FontIcon { Glyph = "", FontSize = 14 },
            Padding = new Thickness(8),
            Background = null,
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(resetButton, $"Reset {label} to default");
        ToolTipService.SetToolTip(resetButton, "Reset to default");
        resetButton.Click += (_, _) =>
        {
            reset();
            SaveAndSync();
        };

        var text = LabelBlock(label, description);
        var row = RowFrame(text, element, resetButton);
        page.Children.Add(row);

        _sectionResets?.Add(reset);
        if (when != null)
        {
            _syncs.Add(() =>
            {
                bool on = when();
                control.IsEnabled = on;
                resetButton.IsEnabled = on;
                text.Opacity = on ? 1 : 0.5;
            });
        }
        _searchIndex.Add(new SearchEntry(_buildingPage, _section, label, description, row, control));
    }

    /// <summary>A read-only line (status or pointer); its value text is returned for the caller to fill.</summary>
    private TextBlock InfoRow(StackPanel page, string label, string description)
    {
        var value = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 280,
            IsTextSelectionEnabled = true,
        };
        AutomationProperties.SetName(value, label);
        var row = RowFrame(LabelBlock(label, description), value, null);
        page.Children.Add(row);
        _searchIndex.Add(new SearchEntry(_buildingPage, _section, label, description, row, null));
        return value;
    }

    private void ActionRow(StackPanel page, string label, string description, string buttonText, Func<System.Threading.Tasks.Task> run)
    {
        var button = new Button { Content = buttonText, MinWidth = 120 };
        button.Click += async (_, _) =>
        {
            button.IsEnabled = false;
            try { await run(); }
            catch (Exception ex)
            {
                Logger.Log($"[SettingsWindow] {label} failed: {ex}");
                ShowStatus(InfoBarSeverity.Error, $"{label} failed", ex.Message);
            }
            finally { button.IsEnabled = true; }
        };
        AutomationProperties.SetName(button, label);
        AutomationProperties.SetHelpText(button, description);
        var row = RowFrame(LabelBlock(label, description), button, null);
        page.Children.Add(row);
        _searchIndex.Add(new SearchEntry(_buildingPage, _section, label, description, row, button));
    }

    private static StackPanel LabelBlock(string label, string description)
    {
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap });
        text.Children.Add(new TextBlock
        {
            Text = description,
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = Res("TextFillColorSecondaryBrush"),
        });
        return text;
    }

    private static Border RowFrame(FrameworkElement text, FrameworkElement element, FrameworkElement? trailing)
    {
        var grid = new Grid { ColumnSpacing = 16 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
        grid.Children.Add(text);
        element.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(element, 1);
        grid.Children.Add(element);
        if (trailing != null)
        {
            Grid.SetColumn(trailing, 2);
            grid.Children.Add(trailing);
        }
        return new Border
        {
            Padding = new Thickness(16, 10, 8, 10),
            CornerRadius = new CornerRadius(6),
            Background = Res("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = Res("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            Child = grid,
        };
    }

    // ------------------------------------------------------------------ controls

    private void SliderRow(StackPanel page, string label, string description, double min, double max, double step,
        Func<GeneralSettings, double> get, Action<double> set, Func<bool>? when = null)
    {
        var slider = new Slider { Minimum = min, Maximum = max, StepFrequency = step, SmallChange = step, LargeChange = step * 5, Width = 260 };
        _syncs.Add(() => slider.Value = get(_s));
        slider.ValueChanged += (_, e) =>
        {
            if (_syncing || e.NewValue == get(_s)) return;
            set(e.NewValue);
            QueueSave();
        };
        Row(page, label, description, slider, slider, () => set(get(Defaults)), when);
    }

    private void ToggleRow(StackPanel page, string label, string description,
        Func<GeneralSettings, bool> get, Action<bool> set, Func<bool>? when = null)
    {
        var toggle = new ToggleSwitch { MinWidth = 0 };
        _syncs.Add(() => toggle.IsOn = get(_s));
        toggle.Toggled += (_, _) =>
        {
            if (_syncing || toggle.IsOn == get(_s)) return;
            set(toggle.IsOn);
            SaveAndSync(); // other rows may depend on it
        };
        Row(page, label, description, toggle, toggle, () => set(get(Defaults)), when);
    }

    private void ChoiceRow(StackPanel page, string label, string description, (string Value, string Text)[] options,
        Func<GeneralSettings, string> get, Action<string> set, Func<bool>? when = null)
    {
        var box = new ComboBox { MinWidth = 220 };
        foreach (var o in options) box.Items.Add(o.Text);
        _syncs.Add(() => box.SelectedIndex = Math.Max(0,
            Array.FindIndex(options, o => string.Equals(o.Value, get(_s), StringComparison.OrdinalIgnoreCase))));
        box.SelectionChanged += (_, _) =>
        {
            if (_syncing || box.SelectedIndex < 0 || options[box.SelectedIndex].Value == get(_s)) return;
            set(options[box.SelectedIndex].Value);
            SaveAndSync();
        };
        Row(page, label, description, box, box, () => set(get(Defaults)), when);
    }

    private void ColorRow(StackPanel page, string label, string description,
        Func<GeneralSettings, string> get, Action<string> set, Func<bool>? when = null)
    {
        var swatch = new Border
        {
            Width = 28,
            Height = 28,
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            BorderBrush = Res("ControlStrokeColorDefaultBrush"),
        };
        var box = new TextBox { Width = 150, PlaceholderText = "#AARRGGBB" };
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        panel.Children.Add(swatch);
        panel.Children.Add(box);

        void Paint(string text) => swatch.Background = AppearanceSettings.TryParseColor(text, out var c)
            ? new SolidColorBrush(Windows.UI.Color.FromArgb(c.A, c.R, c.G, c.B))
            : null;

        _syncs.Add(() =>
        {
            if (box.Text != get(_s)) box.Text = get(_s);
            box.Description = null;
            Paint(get(_s));
        });
        box.TextChanged += (_, _) =>
        {
            string text = box.Text.Trim();
            if (_syncing || text == get(_s)) return;
            if (!AppearanceSettings.TryParseColor(text, out _))
            {
                box.Description = "Use #RRGGBB or #AARRGGBB";
                return;
            }
            box.Description = null;
            Paint(text);
            set(text);
            QueueSave();
        };
        Row(page, label, description, panel, box, () => set(get(Defaults)), when);
    }

    private void TextRow(StackPanel page, string label, string description,
        Func<GeneralSettings, string> get, Action<string> set, Func<string, string?>? validate = null, Func<bool>? when = null)
    {
        var box = new TextBox { Width = 300 };
        _syncs.Add(() =>
        {
            if (box.Text != get(_s)) box.Text = get(_s);
            box.Description = null;
        });
        box.TextChanged += (_, _) =>
        {
            if (_syncing || box.Text == get(_s)) return;
            string? error = validate?.Invoke(box.Text);
            box.Description = error;
            if (error != null) return;
            set(box.Text);
            QueueSave();
        };
        Row(page, label, description, box, box, () => set(get(Defaults)), when);
    }

    private void NumberRow(StackPanel page, string label, string description, double min, double max,
        Func<GeneralSettings, double> get, Action<double> set, Func<bool>? when = null)
    {
        var box = new NumberBox
        {
            Minimum = min,
            Maximum = max,
            SmallChange = 0.1,
            Width = 160,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            ValidationMode = NumberBoxValidationMode.InvalidInputOverwritten,
        };
        _syncs.Add(() => box.Value = get(_s));
        box.ValueChanged += (_, e) =>
        {
            if (_syncing || double.IsNaN(e.NewValue) || e.NewValue == get(_s)) return;
            set(e.NewValue);
            QueueSave();
        };
        Row(page, label, description, box, box, () => set(get(Defaults)), when);
    }

    private void PasswordRow(StackPanel page, string label, string description,
        Func<GeneralSettings, string> get, Action<string> set, Func<bool>? when = null)
    {
        var box = new PasswordBox { Width = 300 };
        _syncs.Add(() =>
        {
            if (box.Password != get(_s)) box.Password = get(_s);
        });
        box.PasswordChanged += (_, _) =>
        {
            if (_syncing || box.Password == get(_s)) return;
            set(box.Password);
            QueueSave();
        };
        Row(page, label, description, box, box, () => set(get(Defaults)), when);
    }

    // ------------------------------------------------------------------ saving

    private void QueueSave()
    {
        _dirty = true;
        if (_saveTimer == null)
        {
            _saveTimer = DispatcherQueue.CreateTimer();
            _saveTimer.Interval = TimeSpan.FromMilliseconds(150);
            _saveTimer.IsRepeating = false;
            _saveTimer.Tick += (_, _) => FlushSave();
        }
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void FlushSave()
    {
        _saveTimer?.Stop();
        if (!_dirty) return;
        _dirty = false;
        if (!SettingsStore.SaveGeneralSettings(_s))
        {
            ShowStatus(InfoBarSeverity.Error, "Settings not saved",
                $"{SettingsStore.GeneralSettingsPath} is locked or read-only. The change will be lost when this window closes.");
        }
    }

    private void SaveAndSync()
    {
        Sync();
        QueueSave();
    }

    private void Sync()
    {
        _syncing = true;
        try
        {
            foreach (var sync in _syncs) sync();
        }
        finally
        {
            _syncing = false;
        }
    }

    // A profile was just applied (from here or the bar menu): reload now rather than after the file
    // watcher's delay, so an edit in that gap changes the new settings instead of saving the old ones.
    private void OnProfileApplied()
    {
        _saveTimer?.Stop();
        _dirty = false;
        _s = SettingsStore.LoadGeneralSettings();
        Sync();
        ApplyWindowTheme();
    }

    // The settings file changed (our own save, or an edit outside this window): follow it unless we have unsaved edits.
    private void OnTokensChanged()
    {
        if (_dirty) return;
        string live = SettingsStore.SerializeGeneralSettings(UiTokens.General);
        if (live == SettingsStore.SerializeGeneralSettings(_s)) return;
        SettingsStore.TryParseGeneralSettings(live, out _s, out _);
        Sync();
    }

    private void ApplyWindowTheme() => _nav.RequestedTheme = _s.Theme switch
    {
        "Light" => ElementTheme.Light,
        "Dark" => ElementTheme.Dark,
        _ => ElementTheme.Default,
    };

    private void ShowStatus(InfoBarSeverity severity, string title, string message)
    {
        _status.Severity = severity;
        _status.Title = title;
        _status.Message = message;
        _status.IsOpen = true;
    }

    // ------------------------------------------------------------------ profiles

    // Named profiles of settings plus bar layout; also listed in the bar's right-click menu.
    private void BuildWorkspaceProfiles(StackPanel page)
    {
        const string saveLabel = "Save as profile";
        const string saveHelp = "Stores the current settings and bar layout under a name, for example Gaming or Minimal. "
            + "Saving with an existing name updates it. Secrets and the printer address are not stored.";
        var nameBox = new TextBox { PlaceholderText = "Profile name", MinWidth = 200 };
        AutomationProperties.SetName(nameBox, "New profile name");
        var saveButton = new Button { Content = "Save current", MinWidth = 120 };
        AutomationProperties.SetName(saveButton, saveLabel);
        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        controls.Children.Add(nameBox);
        controls.Children.Add(saveButton);
        var saveRow = RowFrame(LabelBlock(saveLabel, saveHelp), controls, null);
        page.Children.Add(saveRow);
        _searchIndex.Add(new SearchEntry(_buildingPage, _section, saveLabel, saveHelp, saveRow, nameBox));

        var list = new StackPanel();
        page.Children.Add(list);

        void Refresh()
        {
            list.Children.Clear();
            var names = ProfileService.List();
            if (names.Count == 0)
                list.Children.Add(new TextBlock { Text = "No profiles yet.", Opacity = 0.7, Margin = new Thickness(0, 4, 0, 0) });
            foreach (var name in names)
            {
                var switchButton = new Button { Content = "Switch", MinWidth = 90 };
                AutomationProperties.SetName(switchButton, $"Switch to profile {name}");
                switchButton.Click += (_, _) =>
                {
                    FlushSave();
                    string? error = ProfileService.Apply(name);
                    if (error != null) ShowStatus(InfoBarSeverity.Error, "Profile not applied", error);
                    else ShowStatus(InfoBarSeverity.Success, $"Switched to {name}",
                        name == ProfileService.UndoName ? "" : $"To go back, switch to \"{ProfileService.UndoName}\".");
                    Refresh();
                };
                var deleteButton = new Button { Content = "Delete", MinWidth = 90 };
                AutomationProperties.SetName(deleteButton, $"Delete profile {name}");
                deleteButton.Click += async (_, _) =>
                {
                    var dialog = new ContentDialog
                    {
                        XamlRoot = Content.XamlRoot,
                        Title = $"Delete profile \"{name}\"?",
                        Content = "The profile file is removed. Your current settings are not changed.",
                        PrimaryButtonText = "Delete",
                        CloseButtonText = "Cancel",
                        DefaultButton = ContentDialogButton.Close,
                    };
                    if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
                    if (ProfileService.Delete(name) is string deleteError)
                        ShowStatus(InfoBarSeverity.Error, $"Profile \"{name}\" not deleted", deleteError);
                    Refresh();
                };
                var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                buttons.Children.Add(switchButton);
                buttons.Children.Add(deleteButton);
                list.Children.Add(RowFrame(LabelBlock(name, name == ProfileService.UndoName
                    ? "Your settings and bar layout from just before the last switch."
                    : "Settings and bar layout."), buttons, null));
            }
        }

        saveButton.Click += (_, _) =>
        {
            string name = nameBox.Text.Trim();
            string? invalid = ProfileService.ValidateName(name);
            if (invalid != null)
            {
                ShowStatus(InfoBarSeverity.Error, "Profile not saved", invalid);
                return;
            }
            FlushSave();
            bool exists = ProfileService.List().Contains(name, StringComparer.OrdinalIgnoreCase);
            try { ProfileService.Save(name, _s); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ShowStatus(InfoBarSeverity.Error, "Profile not saved", ex.Message);
                return;
            }
            nameBox.Text = "";
            Refresh();
            ShowStatus(InfoBarSeverity.Success, exists ? "Profile updated" : "Profile saved", name);
        };
        Refresh();
    }

    private async System.Threading.Tasks.Task ExportAsync()
    {
        FlushSave();
        var picker = new Windows.Storage.Pickers.FileSavePicker { SuggestedFileName = "ubar-settings" };
        picker.FileTypeChoices.Add("UBAR settings", new List<string> { ".json" });
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var file = await picker.PickSaveFileAsync();
        if (file == null) return;

        SettingsStore.TryParseGeneralSettings(SettingsStore.SerializeGeneralSettings(_s), out var copy, out _);
        copy.WeatherApiKey = string.Empty; // secrets stay on this PC
        copy.BambuSerial = string.Empty;
        await File.WriteAllTextAsync(file.Path, SettingsStore.SerializeGeneralSettings(copy));
        ShowStatus(InfoBarSeverity.Success, "Settings exported", file.Path);
    }

    private async System.Threading.Tasks.Task ImportAsync()
    {
        var picker = new Windows.Storage.Pickers.FileOpenPicker();
        picker.FileTypeFilter.Add(".json");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var file = await picker.PickSingleFileAsync();
        if (file == null) return;

        if (new FileInfo(file.Path).Length > MaxImportBytes)
        {
            ShowStatus(InfoBarSeverity.Error, "Not imported", "The file is larger than 1 MB, so it is not a UBAR settings file.");
            return;
        }
        string json = await File.ReadAllTextAsync(file.Path);
        if (!SettingsStore.TryParseGeneralSettings(json, out var imported, out string error))
        {
            ShowStatus(InfoBarSeverity.Error, "Not imported: the file is not valid UBAR settings", error);
            return;
        }
        var bad = imported.WorldClockZones.Where(id => !TimeZoneInfo.TryFindSystemTimeZoneById(id, out _)).ToList();
        imported.WorldClockZones.RemoveAll(bad.Contains);

        // Always keep this PC's secrets and printer address: a shared file must not point the
        // printer connection (and its access code) at another host. Same rule as ProfileService.Apply.
        imported.WeatherApiKey = _s.WeatherApiKey;
        imported.BambuSerial = _s.BambuSerial;
        imported.BambuPrinterIp = _s.BambuPrinterIp;

        FlushSave();
        string? backup = BackupSettings();
        _s = imported;
        SaveAndSync();
        FlushSave();
        ApplyWindowTheme();
        ShowStatus(InfoBarSeverity.Success, "Settings imported",
            (backup != null ? $"Previous settings saved as {System.IO.Path.GetFileName(backup)}." : "")
            + (bad.Count > 0 ? $" Unknown time zones dropped: {string.Join(", ", bad)}." : ""));
    }

    private async System.Threading.Tasks.Task ResetAllAsync()
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = "Reset all settings?",
            Content = "Every appearance and module setting goes back to its default. Your current settings are saved as a backup file "
                    + "first. Secrets and the bar layout are kept.",
            PrimaryButtonText = "Reset all",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        FlushSave();
        string? backup = BackupSettings();
        _s = new GeneralSettings
        {
            WeatherApiKey = _s.WeatherApiKey,
            BambuPrinterIp = _s.BambuPrinterIp,
            BambuSerial = _s.BambuSerial,
        };
        SaveAndSync();
        FlushSave();
        ApplyWindowTheme();
        ShowStatus(InfoBarSeverity.Success, "Settings reset",
            backup != null ? $"Previous settings saved as {System.IO.Path.GetFileName(backup)}." : "");
    }

    private static string? BackupSettings()
    {
        string path = SettingsStore.GeneralSettingsPath;
        if (!File.Exists(path)) return null;
        string backup = $"{path}.backup-{DateTime.Now:yyyyMMdd-HHmmss}";
        File.Copy(path, backup, overwrite: true);
        return backup;
    }

    // ------------------------------------------------------------------ search

    private void OnSearchTextChanged(AutoSuggestBox box, AutoSuggestBoxTextChangedEventArgs e)
    {
        if (e.Reason == AutoSuggestionBoxTextChangeReason.UserInput) box.ItemsSource = Search(box.Text);
    }

    private void OnSearchSubmitted(AutoSuggestBox box, AutoSuggestBoxQuerySubmittedEventArgs e)
    {
        var hit = e.ChosenSuggestion as SearchEntry ?? Search(e.QueryText).FirstOrDefault();
        if (hit == null)
        {
            ShowStatus(InfoBarSeverity.Informational, "No setting found", $"Nothing matches \"{e.QueryText}\".");
            return;
        }
        _status.IsOpen = false;
        _nav.SelectedItem = _pages[hit.Page].Item;
        ShowPage(hit.Page);
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            hit.Row.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0.25, AnimationDesired = true });
            hit.Control?.Focus(FocusState.Programmatic);
        });
    }

    /// <summary>Settings whose label, description or section contain every word of the query.</summary>
    private List<SearchEntry> Search(string query)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0) return new();
        return _searchIndex
            .Where(e => words.All(w => $"{e.Label} {e.Description} {e.Section}".Contains(w, StringComparison.OrdinalIgnoreCase)))
            .Take(12)
            .ToList();
    }

    // ------------------------------------------------------------------ helpers

    private static Brush Res(string key) => (Brush)Application.Current.Resources[key];

    private static List<string> SplitList(string text) =>
        text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private static bool HasValue(string envVar) =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(envVar)) ||
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(envVar, EnvironmentVariableTarget.User));

    private static string ContrastText(string foreground, string background)
    {
        double ratio = ContrastRatio(foreground, background);
        if (ratio <= 0) return "Unknown";
        string verdict = ratio >= 7 ? "passes AAA" : ratio >= 4.5 ? "passes AA" : "below AA (4.5:1): text may be hard to read";
        return $"{ratio:0.0}:1, {verdict}";
    }

    /// <summary>WCAG 2 contrast ratio of two colours (alpha ignored); 0 when either does not parse.</summary>
    internal static double ContrastRatio(string foreground, string background)
    {
        if (!AppearanceSettings.TryParseColor(foreground, out var f) || !AppearanceSettings.TryParseColor(background, out var b))
            return 0;
        static double Channel(byte v)
        {
            double s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        static double Luminance((byte A, byte R, byte G, byte B) c) =>
            0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
        double l1 = Luminance(f), l2 = Luminance(b);
        return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
    }
}
