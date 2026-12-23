using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;
using Windows.System;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace UbarFlyout;

public sealed partial class MainPage : Page
{
    public event EventHandler? DismissRequested;
    private DateTime _month = new(DateTime.Today.Year, DateTime.Today.Month, 1);
    private DateTime _selected = DateTime.Today;
    private readonly DateTime _today = DateTime.Today;
    private Radio? _radio;
    private DeviceWatcher? _watcher;
    private readonly DispatcherTimer _timer = new();
    private bool _updatingToggle, _initialised, _disposed;
    public ObservableCollection<FlyoutBluetoothDevice> Devices { get; } = new();
    
    private DeviceWatcher? _leWatcher;

    private readonly HashSet<string> _leIds =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string,
        (BluetoothLEDevice Device, GattSession Session)> _leConnections =
            new(StringComparer.OrdinalIgnoreCase);

    private static readonly SolidColorBrush NormalDay = new(ColorHelper.FromArgb(255,42,46,56));
    private static readonly SolidColorBrush SelectedDay = new(ColorHelper.FromArgb(255,46,223,134));
    private static readonly SolidColorBrush TodayDay = new(ColorHelper.FromArgb(255,63,91,79));
    private static readonly SolidColorBrush White = new(Colors.White);
    private static readonly SolidColorBrush Dark = new(ColorHelper.FromArgb(255,20,32,27));

    public MainPage()
    {
        InitializeComponent();
        OverlayRoot.PointerPressed += OverlayRoot_PointerPressed;
        CalendarGrid.Loaded += (_, _) => RenderCalendar();
        RenderCalendar();
        BluetoothDeviceList.ItemsSource = Devices;
        _timer.Interval = TimeSpan.FromSeconds(5);
        _timer.Tick += async (_, _) =>
        {
            if (WifiContent.Visibility == Visibility.Visible) await RefreshWifiAsync();
            else await RefreshDevicesAsync();
        };
        Unloaded += (_, _) => { DisposeBluetooth(); DisposeWifi(); };
    }

    public void SetFlyoutBounds(int x, int y, int width, int height)
    {
        FlyoutPanel.Width = width; FlyoutPanel.Height = height;
        FlyoutPanel.Margin = new Thickness(x, y, 0, 0);
    }

    public void ShowPanel(string flyoutId = "calendar")
    {
        bool bt = flyoutId.Equals("bluetooth", StringComparison.OrdinalIgnoreCase);
        bool wifi = flyoutId.Equals("wifi", StringComparison.OrdinalIgnoreCase);
        CalendarContent.Visibility = bt || wifi ? Visibility.Collapsed : Visibility.Visible;
        BluetoothContent.Visibility = bt ? Visibility.Visible : Visibility.Collapsed;
        WifiContent.Visibility = wifi ? Visibility.Visible : Visibility.Collapsed;
        FlyoutPanel.Visibility = Visibility.Visible;
        if (bt) _ = InitialiseBluetoothAsync();
        else if (wifi) { _ = InitialiseWifiAsync(); _ = RefreshWifiAsync(); }
        else RenderCalendar();
    }
    public void HidePanel() => FlyoutPanel.Visibility = Visibility.Collapsed;

    private void PreviousMonthButton_Click(object s, RoutedEventArgs e) { _month = _month.AddMonths(-1); RenderCalendar(); }
    private void NextMonthButton_Click(object s, RoutedEventArgs e) { _month = _month.AddMonths(1); RenderCalendar(); }
    private void RenderCalendar()
    {
        MonthTitle.Text = _month.ToString("MMMM yyyy");
        SelectedDateText.Text = _selected.ToString("ddd, d MMM yyyy");
        CalendarGrid.Children.Clear();
        int offset = ((int)_month.DayOfWeek + 6) % 7;
        for (int day = 1; day <= DateTime.DaysInMonth(_month.Year, _month.Month); day++)
        {
            DateTime date = new(_month.Year, _month.Month, day);
            int pos = offset + day - 1;
            var b = new Button { Content = day.ToString(), Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
                MinWidth = 0, MinHeight = 0, CornerRadius = new CornerRadius(8), Tag = date,
                FontSize = 14, BorderThickness = new Thickness(0) };
            b.Background = date.Date == _selected.Date ? SelectedDay : date.Date == _today.Date ? TodayDay : NormalDay;
            b.Foreground = date.Date == _selected.Date ? Dark : White;
            b.Click += (_, _) => { _selected = date; RenderCalendar(); };
            Grid.SetRow(b, pos / 7); Grid.SetColumn(b, pos % 7); CalendarGrid.Children.Add(b);
        }
    }
    private void DismissButton_Click(object s, RoutedEventArgs e) => DismissRequested?.Invoke(this, EventArgs.Empty);
    private void OverlayRoot_PointerPressed(object s, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(OverlayRoot).Position;
        if (p.X < FlyoutPanel.Margin.Left || p.X > FlyoutPanel.Margin.Left + FlyoutPanel.ActualWidth ||
            p.Y < FlyoutPanel.Margin.Top || p.Y > FlyoutPanel.Margin.Top + FlyoutPanel.ActualHeight)
            DismissRequested?.Invoke(this, EventArgs.Empty);
    }

    private async Task InitialiseBluetoothAsync()
    {
        if (_initialised || _disposed) return;
        _initialised = true;
        try
        {
            _radio = (await Radio.GetRadiosAsync()).FirstOrDefault(r => r.Kind == RadioKind.Bluetooth);
            if (_radio is null) { BluetoothStatusText.Text = "No Bluetooth radio available"; return; }
            _radio.StateChanged += Radio_StateChanged;
            _updatingToggle = true; BluetoothPowerToggle.IsOn = _radio.State == RadioState.On;
            BluetoothPowerToggle.IsEnabled = true; _updatingToggle = false;

            _watcher = DeviceInformation.CreateWatcher(BluetoothDevice.GetDeviceSelectorFromPairingState(true));
            _watcher.Added += Watcher_Added; _watcher.Updated += Watcher_Updated;
            _watcher.Removed += Watcher_Removed; _watcher.EnumerationCompleted += Watcher_Completed;
            _watcher.Start(); _timer.Start();
            await RefreshDevicesAsync();
            _leWatcher = DeviceInformation.CreateWatcher(
                BluetoothLEDevice.GetDeviceSelectorFromPairingState(true));

            _leWatcher.Added += (_, info) =>
                DispatcherQueue.TryEnqueue(() =>
                {
                    _leIds.Add(info.Id);

                    var device = Devices.FirstOrDefault(d => d.Id == info.Id);
                    if (device is not null)
                        device.IsLowEnergy = true;
                });

            _leWatcher.Removed += (_, update) =>
                DispatcherQueue.TryEnqueue(() =>
                {
                    _leIds.Remove(update.Id);

                    var device = Devices.FirstOrDefault(d => d.Id == update.Id);
                    if (device is not null)
                        device.IsLowEnergy = false;
                });

            _leWatcher.Start();
        }
        catch (Exception ex) { _updatingToggle = false; BluetoothStatusText.Text = $"Bluetooth unavailable: {ex.Message}"; }
    }
    private void Radio_StateChanged(Radio r, object a) => DispatcherQueue.TryEnqueue(async () =>
    {
        if (_disposed || _radio is null) return;
        _updatingToggle = true; BluetoothPowerToggle.IsOn = _radio.State == RadioState.On; _updatingToggle = false;
        await RefreshDevicesAsync();
    });
    private void Watcher_Added(DeviceWatcher w, DeviceInformation i) => DispatcherQueue.TryEnqueue(() => Upsert(i));
    private void Watcher_Updated(DeviceWatcher w, DeviceInformationUpdate u) => DispatcherQueue.TryEnqueue(async () =>
    {
        var item = Devices.FirstOrDefault(d => d.Id == u.Id); if (item is not null) await RefreshOneAsync(item);
    });
    private void Watcher_Removed(DeviceWatcher w, DeviceInformationUpdate u) => DispatcherQueue.TryEnqueue(() =>
    {
        var item = Devices.FirstOrDefault(d => d.Id == u.Id); if (item is not null) Devices.Remove(item); UpdateStatus();
    });
    private void Watcher_Completed(DeviceWatcher w, object a) => DispatcherQueue.TryEnqueue(async () => await RefreshDevicesAsync());

    private void Upsert(DeviceInformation info)
    {
        var item = Devices.FirstOrDefault(d => d.Id == info.Id);
        if (item is null) { item = new FlyoutBluetoothDevice(info.Id, info.Name ?? "Unknown device", info.Pairing.IsPaired); Devices.Add(item); }
        else item.Update(info.Name ?? item.Name, info.Pairing.IsPaired);
        _ = RefreshOneAsync(item); UpdateEmpty();
    }
    private async Task RefreshDevicesAsync()
    {
        if (_disposed) return;
        try
        {
            if (_radio is not null) { _updatingToggle = true; BluetoothPowerToggle.IsOn = _radio.State == RadioState.On; _updatingToggle = false; }
            foreach (var d in Devices.ToArray()) await RefreshOneAsync(d);
            UpdateEmpty(); UpdateStatus();
        }
        catch (Exception ex) { BluetoothStatusText.Text = $"Refresh failed: {ex.Message}"; }
    }
    private async Task RefreshOneAsync(FlyoutBluetoothDevice item)
    {
        try { using var d = await BluetoothDevice.FromIdAsync(item.Id); item.IsConnected = d?.ConnectionStatus == BluetoothConnectionStatus.Connected; }
        catch { item.IsConnected = false; }
    }
    private void UpdateEmpty() => BluetoothEmptyText.Visibility = Devices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    private void UpdateStatus()
    {
        if (_radio is null) { BluetoothStatusText.Text = "No Bluetooth radio available"; return; }
        int n = Devices.Count(d => d.IsConnected);
        BluetoothStatusText.Text = _radio.State != RadioState.On ? "Bluetooth is off" : n == 1 ? "1 device connected" : n > 1 ? $"{n} devices connected" : "Bluetooth is on";
    }
    private async void BluetoothPowerToggle_Toggled(object s, RoutedEventArgs e)
    {
        if (_updatingToggle || _radio is null) return;
        bool desired = BluetoothPowerToggle.IsOn;
        try
        {
            var result = await _radio.SetStateAsync(desired ? RadioState.On : RadioState.Off);
            if (result != RadioAccessStatus.Allowed) BluetoothStatusText.Text = $"Windows denied the radio change ({result})";
            await RefreshDevicesAsync();
        }
        catch (Exception ex)
        {
            _updatingToggle = true; BluetoothPowerToggle.IsOn = _radio.State == RadioState.On; _updatingToggle = false;
            BluetoothStatusText.Text = $"Could not change Bluetooth: {ex.Message}";
        }
    }
    private async void BluetoothRefreshButton_Click(object s, RoutedEventArgs e)
    {
        BluetoothRefreshButton.IsEnabled = false;
        try { await RefreshDevicesAsync(); if (_watcher?.Status == DeviceWatcherStatus.Started) { _watcher.Stop(); _watcher.Start(); } }
        finally { BluetoothRefreshButton.IsEnabled = true; }
    }
    private async void BluetoothDeviceAction_Click(object s, RoutedEventArgs e)
    {
        if (s is not Button { Tag: FlyoutBluetoothDevice d }) return;
        if (d.IsConnected) { await MessageAsync("Windows has no universal API for disconnecting every Bluetooth profile. Disconnect this device through Windows Settings."); return; }
        try
        {
            using var device = await BluetoothDevice.FromIdAsync(d.Id);
            if (device is null) { await MessageAsync("Windows could not open this device."); return; }
            var access = await device.RequestAccessAsync(); await RefreshOneAsync(d);
            if (!d.IsConnected) await MessageAsync(access == DeviceAccessStatus.Allowed
                ? "Access was granted, but Windows did not establish a connection. Try Windows Settings."
                : $"Windows denied device access ({access}).");
        }
        catch (Exception ex) { await MessageAsync($"Could not access device: {ex.Message}"); }
        UpdateStatus();
    }
    private async void BluetoothRename_Click(object s, RoutedEventArgs e)
    {
        if (s is not Button { Tag: FlyoutBluetoothDevice d }) return;
        var box = new TextBox { Text = d.Name, MaxLength = 64, PlaceholderText = "Display name" };
        var dialog = new ContentDialog { Title = "Rename device (local only)", Content = box,
            PrimaryButtonText = "Save", CloseButtonText = "Cancel", XamlRoot = XamlRoot };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(box.Text)) d.Name = box.Text.Trim();
    }
    private async void BluetoothForget_Click(object s, RoutedEventArgs e)
    {
        if (s is not Button { Tag: FlyoutBluetoothDevice d }) return;
        var dialog = new ContentDialog { Title = "Forget device?", Content = $"Unpair {d.Name} from Windows?",
            PrimaryButtonText = "Forget", CloseButtonText = "Cancel", XamlRoot = XamlRoot };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        try
        {
            var info = await DeviceInformation.CreateFromIdAsync(d.Id); if (info is null) return;
            var result = await info.Pairing.UnpairAsync();
            if (result.Status is DeviceUnpairingResultStatus.Unpaired or DeviceUnpairingResultStatus.AlreadyUnpaired) Devices.Remove(d);
            else await MessageAsync($"Windows could not unpair the device ({result.Status}).");
        }
        catch (Exception ex) { await MessageAsync($"Could not forget device: {ex.Message}"); }
        UpdateEmpty(); UpdateStatus();
    }
    private async Task MessageAsync(string text, string title = "Bluetooth")
    {
        var dialog = new ContentDialog { Title = title, Content = text, CloseButtonText = "OK", XamlRoot = XamlRoot };
        await dialog.ShowAsync();
    }
    private void DisposeBluetooth()
    {
        if (_disposed) return; _disposed = true; _timer.Stop();
        if (_watcher is not null)
        {
            _watcher.Added -= Watcher_Added; _watcher.Updated -= Watcher_Updated;
            _watcher.Removed -= Watcher_Removed; _watcher.EnumerationCompleted -= Watcher_Completed;
            try { _watcher.Stop(); } catch { } _watcher = null;
        }
        if (_radio is not null) { _radio.StateChanged -= Radio_StateChanged; _radio = null; }
    }

    #region Wi-Fi

    private NativeWifi? _wifi;
    private Radio? _wifiRadio;
    private bool _wifiInitialised, _wifiUpdatingToggle, _wifiBusy;
    public ObservableCollection<WifiNetworkItem> WifiNetworks { get; } = new();

    private async Task InitialiseWifiAsync()
    {
        if (_wifiInitialised || _disposed) return;
        _wifiInitialised = true;
        WifiNetworkList.ItemsSource = WifiNetworks;
        try
        {
            _wifiRadio = (await Radio.GetRadiosAsync()).FirstOrDefault(r => r.Kind == RadioKind.WiFi);
            if (_wifiRadio is null) { WifiStatusText.Text = "No Wi-Fi radio available"; return; }
            _wifiRadio.StateChanged += WifiRadio_StateChanged;
            _wifi = new NativeWifi();
            _timer.Start();
            await RefreshWifiAsync();
        }
        catch (Exception ex) { WifiStatusText.Text = $"Wi-Fi unavailable: {ex.Message}"; }
    }

    private void WifiRadio_StateChanged(Radio r, object a) => DispatcherQueue.TryEnqueue(async () =>
    {
        if (!_disposed) await RefreshWifiAsync();
    });

    private async Task RefreshWifiAsync()
    {
        if (_disposed || _wifi is null) return;
        try
        {
            if (_wifiRadio is not null)
            {
                _wifiUpdatingToggle = true;
                WifiPowerToggle.IsEnabled = true;
                WifiPowerToggle.IsOn = _wifiRadio.State == RadioState.On;
                _wifiUpdatingToggle = false;
            }

            WifiNetworks.Clear();
            if (_wifiRadio is { State: RadioState.On })
            {
                var networks = _wifi.GetNetworks(includeHidden: true);
                foreach (var group in networks.GroupBy(
                    n => n.Ssid.Length > 0 ? n.Ssid : "\u0000" + n.ProfileName,
                    StringComparer.OrdinalIgnoreCase))
                {
                    var best = group
                        .OrderByDescending(n => n.HasProfile)
                        .ThenByDescending(n => n.SignalQuality)
                        .First();
                    WifiNetworks.Add(new WifiNetworkItem(best));
                }
            }
            WifiEmptyText.Text = _wifiRadio is { State: RadioState.On }
                ? "No Wi-Fi networks found."
                : "Wi-Fi is turned off.";
            UpdateWifiEmpty();
            UpdateWifiStatus();
        }
        catch (Exception ex) { WifiStatusText.Text = $"Wi-Fi refresh failed: {ex.Message}"; }
    }

    private void UpdateWifiEmpty() => WifiEmptyText.Visibility = WifiNetworks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void UpdateWifiStatus()
    {
        if (_wifiRadio is null) { WifiStatusText.Text = "No Wi-Fi radio available"; return; }
        if (_wifiRadio.State != RadioState.On) { WifiStatusText.Text = "Wi-Fi is off"; return; }
        var connected = WifiNetworks.FirstOrDefault(n => n.IsConnected);
        if (connected is not null) { WifiStatusText.Text = $"Connected to {connected.DisplayName}"; return; }
        WifiStatusText.Text = WifiNetworks.Count == 0
            ? "Wi-Fi is on — no networks found"
            : $"{WifiNetworks.Count} network(s) available";
    }

    private async void WifiPowerToggle_Toggled(object s, RoutedEventArgs e)
    {
        if (_wifiUpdatingToggle || _wifiRadio is null) return;
        bool desired = WifiPowerToggle.IsOn;
        try
        {
            var result = await _wifiRadio.SetStateAsync(desired ? RadioState.On : RadioState.Off);
            if (result != RadioAccessStatus.Allowed) WifiStatusText.Text = $"Windows denied the radio change ({result})";
            await Task.Delay(500);
            await RefreshWifiAsync();
        }
        catch (Exception ex)
        {
            _wifiUpdatingToggle = true; WifiPowerToggle.IsOn = _wifiRadio.State == RadioState.On; _wifiUpdatingToggle = false;
            WifiStatusText.Text = $"Could not change Wi-Fi: {ex.Message}";
        }
    }

    private async void WifiRefreshButton_Click(object s, RoutedEventArgs e)
    {
        if (_wifi is null || _wifiBusy) return;
        WifiRefreshButton.IsEnabled = false;
        try
        {
            _wifi.Scan();
            await Task.Delay(1500);
            await RefreshWifiAsync();
        }
        finally { WifiRefreshButton.IsEnabled = true; }
    }

    private async void WifiConnect_Click(object s, RoutedEventArgs e)
    {
        if (s is not Button { Tag: WifiNetworkItem item } || _wifi is null || _wifiBusy) return;
        _wifiBusy = true;
        try
        {
            if (item.IsConnected)
            {
                WifiStatusText.Text = $"Disconnecting from {item.DisplayName}…";
                _wifi.Disconnect();
                await Task.Delay(800);
                await RefreshWifiAsync();
                return;
            }

            if (item.IsEnterprise)
            {
                await MessageAsync($"{item.DisplayName} uses enterprise (802.1X) authentication. Connect to it from Windows Settings.", "Wi-Fi");
                return;
            }

            string? password = null;
            if (item.SecurityEnabled && !item.HasProfile)
            {
                password = await PromptForPasswordAsync(item.DisplayName);
                if (password is null) return;
            }

            WifiStatusText.Text = $"Connecting to {item.DisplayName}…";
            if (!item.HasProfile)
            {
                string xml = NativeWifi.BuildProfileXml(item.Ssid, item.ProfileAuth, item.ProfileEncryption, password);
                string fallback = item.ProfileAuth == "WPA3SAE"
                    ? NativeWifi.BuildProfileXml(item.Ssid, "WPA2PSK", "AES", password)
                    : string.Empty;
                _wifi.SetProfile(xml, fallback);
            }

            bool connected = await ConnectAndWaitAsync(item.Ssid, item.ProfileName);
            if (!connected)
                await MessageAsync(
                    $"Windows could not connect to {item.DisplayName}. Check the password and try again. " +
                    "If the password changed, forget the network first.",
                    "Wi-Fi");
            await RefreshWifiAsync();
        }
        catch (Exception ex)
        {
            await MessageAsync(ex.Message, "Wi-Fi");
            await RefreshWifiAsync();
        }
        finally { _wifiBusy = false; }
    }

    private async Task<bool> ConnectAndWaitAsync(string ssid, string profileName)
    {
        try { _wifi!.Connect(ssid, profileName); }
        catch (Exception ex) { WifiStatusText.Text = ex.Message; return false; }

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(12);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(500);
            var current = _wifi!.GetConnectedNetwork();
            if (current is null) continue;
            if (ssid.Length > 0 && current.Ssid.Equals(ssid, StringComparison.OrdinalIgnoreCase)) return true;
            if (!string.IsNullOrEmpty(profileName) && current.ProfileName.Equals(profileName, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private async void WifiForget_Click(object s, RoutedEventArgs e)
    {
        if (s is not Button { Tag: WifiNetworkItem item } || _wifi is null || _wifiBusy) return;
        string extra = item.IsConnected ? " You will be disconnected." : string.Empty;
        var dialog = new ContentDialog
        {
            Title = "Forget network?",
            Content = $"Remove {item.DisplayName} from your saved Wi-Fi networks?{extra}",
            PrimaryButtonText = "Forget",
            CloseButtonText = "Cancel",
            XamlRoot = XamlRoot
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        _wifiBusy = true;
        try
        {
            _wifi.DeleteProfile(string.IsNullOrEmpty(item.ProfileName) ? item.Ssid : item.ProfileName);
            WifiStatusText.Text = $"Forgot {item.DisplayName}";
            await Task.Delay(600);
            await RefreshWifiAsync();
        }
        catch (Exception ex) { await MessageAsync(ex.Message, "Wi-Fi"); }
        finally { _wifiBusy = false; }
    }

    private async void WifiHiddenNetwork_Click(object s, RoutedEventArgs e)
    {
        if (_wifi is null || _wifiBusy) return;
        var ssidBox = new TextBox { PlaceholderText = "Network name (SSID)", MaxLength = 32 };
        var pwdBox = new PasswordBox { PlaceholderText = "Password (leave empty for open networks)" };
        var panel = new StackPanel { Spacing = 10, Children = { ssidBox, pwdBox } };
        var dialog = new ContentDialog
        {
            Title = "Connect to hidden network",
            Content = panel,
            PrimaryButtonText = "Connect",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        string ssid = ssidBox.Text.Trim();
        if (ssid.Length == 0) { await MessageAsync("Enter the hidden network's name first.", "Wi-Fi"); return; }
        _wifiBusy = true;
        try
        {
            string password = pwdBox.Password;
            string xml = password.Length > 0
                ? NativeWifi.BuildProfileXml(ssid, "WPA2PSK", "AES", password, hidden: true)
                : NativeWifi.BuildProfileXml(ssid, "open", "none", null, hidden: true);
            _wifi.SetProfile(xml);
            WifiStatusText.Text = $"Connecting to {ssid}…";
            bool connected = await ConnectAndWaitAsync(ssid, ssid);
            if (!connected) await MessageAsync($"Windows could not connect to {ssid}. Check the name and password.", "Wi-Fi");
            await RefreshWifiAsync();
        }
        catch (Exception ex) { await MessageAsync(ex.Message, "Wi-Fi"); }
        finally { _wifiBusy = false; }
    }

    private async Task<string?> PromptForPasswordAsync(string networkName)
    {
        var hint = new TextBlock
        {
            Text = $"Enter the password for {networkName}",
            FontSize = 12,
            Opacity = 0.8,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        };
        var pwdBox = new PasswordBox { PlaceholderText = "Network password" };
        var panel = new StackPanel { Spacing = 4, Children = { hint, pwdBox } };
        var dialog = new ContentDialog
        {
            Title = "Network password",
            Content = panel,
            PrimaryButtonText = "Connect",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary ? pwdBox.Password : null;
    }

    private void DisposeWifi()
    {
        if (_wifiRadio is not null) { _wifiRadio.StateChanged -= WifiRadio_StateChanged; _wifiRadio = null; }
        if (_wifi is not null) { _wifi.Dispose(); _wifi = null; }
    }

    #endregion
}

public sealed class FlyoutBluetoothDevice : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    private string _name;
    private bool _connected, _paired;
    public string Id { get; }
    public string Name { get => _name; set { if (_name == value) return; _name = value; Changed(); } }
    public bool IsConnected { get => _connected; set { if (_connected == value) return; _connected = value; Changed(); Changed(nameof(Status)); Changed(nameof(ActionText)); } }
    public Visibility PairedVisibility => _paired ? Visibility.Visible : Visibility.Collapsed;
    public string Status => IsConnected ? "Connected" : _paired ? "Paired" : "Available";
    public string ActionText => IsConnected ? "Disconnect" : "Connect";
    public FlyoutBluetoothDevice(string id, string name, bool paired) { Id = id; _name = name; _paired = paired; }
    public void Update(string name, bool paired) { Name = name; _paired = paired; Changed(nameof(PairedVisibility)); Changed(nameof(Status)); }
    private void Changed([CallerMemberName] string? p = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
    private bool _isLowEnergy;

    public bool IsLowEnergy
    {
        get => _isLowEnergy;
        set
        {
            if (_isLowEnergy == value) return;
            _isLowEnergy = value;
            Changed();
        }
    }
}

/// <summary>View model for one Wi-Fi network row in the flyout list.</summary>
public sealed class WifiNetworkItem : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public string Ssid { get; }
    public string DisplayName { get; }
    public string ProfileAuth { get; private set; } = "";
    public string ProfileEncryption { get; private set; } = "";
    public bool SecurityEnabled { get; private set; }
    public bool IsPersonal { get; private set; }
    public bool IsEnterprise => SecurityEnabled && !IsPersonal;

    private string _profileName;
    private bool _connected, _hasProfile;

    public string ProfileName => _profileName;
    public bool IsConnected => _connected;
    public bool HasProfile => _hasProfile;
    public string SignalGlyph { get; private set; } = "\uE701";
    public string Status { get; private set; } = "";
    public string ConnectText => _connected ? "Disconnect" : "Connect";
    public Visibility ForgetVisibility => _hasProfile ? Visibility.Visible : Visibility.Collapsed;

    public WifiNetworkItem(WifiNetworkInfo info)
    {
        Ssid = info.Ssid;
        DisplayName = info.Ssid.Length > 0
            ? info.Ssid
            : string.IsNullOrEmpty(info.ProfileName) ? "(Hidden network)" : $"{info.ProfileName} (hidden)";
        _profileName = info.ProfileName;
        Update(info);
    }

    public void Update(WifiNetworkInfo info)
    {
        _profileName = info.ProfileName;
        SecurityEnabled = info.SecurityEnabled;
        ProfileAuth = info.ProfileAuth;
        ProfileEncryption = info.ProfileEncryption;
        IsPersonal = info.IsPersonal;
        _connected = info.IsConnected;
        _hasProfile = info.HasProfile;
        SignalGlyph = GlyphFor(info.SignalQuality);
        Status = _connected
            ? "Connected"
            : IsEnterprise ? "Enterprise (802.1X)"
            : _hasProfile ? "Saved"
            : info.SecurityEnabled ? $"{info.AuthName} · {info.CipherName}"
            : "Open";
        Changed(nameof(SignalGlyph));
        Changed(nameof(Status));
        Changed(nameof(ConnectText));
        Changed(nameof(ForgetVisibility));
    }

    private static string GlyphFor(uint quality)
    {
        int bars = Math.Clamp((int)Math.Ceiling(quality / 20.0), 1, 5);
        return bars switch
        {
            1 => "\uE706",
            2 => "\uE707",
            3 => "\uE708",
            4 => "\uE709",
            _ => "\uE70A",
        };
    }

    private void Changed([CallerMemberName] string? property = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}
