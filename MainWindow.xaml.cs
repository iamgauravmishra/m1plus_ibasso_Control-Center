using System.IO;
using System.Text.Json;
using Microsoft.Win32;
using System.Diagnostics;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;
using MediaColor = System.Windows.Media.Color;
using MediaBrushes = System.Windows.Media.Brushes;
using IOPath = System.IO.Path;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Buffers.Binary;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Shapes;
using System.Windows.Threading;
using System.Runtime.InteropServices;
using System.Management;
using NAudio.CoreAudioApi;
using HidSharp;

namespace DC07Pro.Wpf;

public partial class MainWindow : Window
{
    private readonly Dc07Controller _controller = new();
    private bool _loadedState;
    private bool _updatingUi;
    private readonly DispatcherTimer _dc07ApplyTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly DispatcherTimer _dc07VolumeTimer = new() { Interval = TimeSpan.FromMilliseconds(12) };
    private readonly DispatcherTimer _shanlingApplyTimer = new() { Interval = TimeSpan.FromMilliseconds(25) };
    private readonly DispatcherTimer _deviceDetectTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private bool _dc07Present;
    private bool _detectingDc07;
    private bool _shanlingConnected;
    private bool _autoConnecting;
    private DateTime _lastShanlingProbeUtc = DateTime.MinValue;
    private LowLevelKeyboardHook? _keyboardHook;
    private bool _shanlingLineOut;
    private string? _shanlingHost;
    private int _dc07SettingsRevision;
    private int _shanlingVolumeRevision;
    private bool _closing;
    private bool _applyingProfile;
    private DateTime _lastDc07VolumeReadUtc = DateTime.MinValue;
    private HwndSource? _windowSource;
    private readonly DispatcherTimer _deviceChangeTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly VolumeOsdWindow _volumeOsd = new();
    private readonly SemaphoreSlim _dc07IoLock = new(1, 1);
    private readonly SemaphoreSlim _shanlingApplyLock = new(1, 1);
    private readonly Forms.NotifyIcon _trayIcon = new();
    private AppSettings _settings = AppSettings.Load();
    private bool _loadingSettings = true;
    private bool _allowClose;
    private readonly bool _launchBackground = Environment.GetCommandLineArgs().Any(a => a.Equals("--background", StringComparison.OrdinalIgnoreCase));

    public MainWindow()
    {
        InitializeComponent();
        InitializeTrayIcon();
        LoadSettingsIntoUi();
        RunAtStartupCheck.Checked += (_, _) => SaveSettingsFromUi();
        RunAtStartupCheck.Unchecked += (_, _) => SaveSettingsFromUi();
        MinimizeToTrayCheck.Checked += (_, _) => SaveSettingsFromUi();
        MinimizeToTrayCheck.Unchecked += (_, _) => SaveSettingsFromUi();
        ShowOnDeviceCheck.Checked += (_, _) => SaveSettingsFromUi();
        ShowOnDeviceCheck.Unchecked += (_, _) => SaveSettingsFromUi();
        ThemeChoice.SelectionChanged += (_, _) =>
        {
            if (_loadingSettings || ThemeChoice.SelectedItem is not ListBoxItem { Tag: string mode }) return;
            ThemeManager.Apply(mode);
            _settings = _settings with { Theme = mode };
            SaveSettings();
        };
        StateChanged += (_, _) =>
        {
            MaximizeWindowButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
            MaximizeWindowButton.ToolTip = WindowState == WindowState.Maximized ? "Restore" : "Maximize";
            // A maximized chrome-less window extends past the screen by the resize border; pad it back in.
            RootLayout.Margin = WindowState == WindowState.Maximized
                ? SystemParameters.WindowResizeBorderThickness
                : new Thickness(0);
            if (WindowState == WindowState.Minimized && MinimizeToTrayCheck.IsChecked == true)
                HideToTray();
        };

        VolumeSlider.ValueChanged += (_, _) =>
        {
            VolumeValue.Text = FormatDc07Volume((int)VolumeSlider.Value);
            if (!_updatingUi && _loadedState && !_dc07VolumeTimer.IsEnabled) _dc07VolumeTimer.Start();
        };
        BalanceSlider.ValueChanged += (_, _) =>
        {
            int balance = (int)BalanceSlider.Value;
            BalanceValue.Text = FormatBalance(balance);
            if (!_loadedState || _updatingUi) return;

            _settings = _settings with { Dc07Balance = balance };
            QueueSettingsSave();
            ScheduleDc07Apply();
        };
        FilterCombo.SelectionChanged += (_, _) => ScheduleDc07Apply();
        GainCombo.SelectionChanged += (_, _) => ScheduleDc07Apply();
        TimeoutCombo.SelectionChanged += (_, _) => ScheduleDc07Apply();
        HpFilterCheck.Checked += (_, _) => ScheduleDc07Apply();
        HpFilterCheck.Unchecked += (_, _) => ScheduleDc07Apply();
        SpdifCheck.Checked += (_, _) => ScheduleDc07Apply();
        SpdifCheck.Unchecked += (_, _) => ScheduleDc07Apply();
        RotationCheck.Checked += (_, _) => ScheduleDc07Apply();
        RotationCheck.Unchecked += (_, _) => ScheduleDc07Apply();
        HardwareKeysCheck.Checked += (_, _) => ScheduleDc07Apply();
        HardwareKeysCheck.Unchecked += (_, _) => ScheduleDc07Apply();

        ShanlingVolumeSlider.ValueChanged += (_, _) =>
        {
            ShanlingVolumeValue.Text = $"{(int)ShanlingVolumeSlider.Value}";
            if (!_updatingUi && _shanlingConnected && !_shanlingLineOut)
            {
                _shanlingVolumeRevision++;
                if (!_shanlingApplyTimer.IsEnabled) _shanlingApplyTimer.Start();
            }
        };
        _saveTimer.Tick += (_, _) => SaveSettings();
        _dc07ApplyTimer.Tick += async (_, _) => { _dc07ApplyTimer.Stop(); await ApplyDc07ChangesAsync(); };
        _dc07VolumeTimer.Tick += async (_, _) => { _dc07VolumeTimer.Stop(); await ApplyDc07VolumeFastAsync(); };
        _shanlingApplyTimer.Tick += async (_, _) => { _shanlingApplyTimer.Stop(); await ApplyShanlingVolumeAsync(); };
        _deviceDetectTimer.Tick += async (_, _) => await DetectDevicesAsync();
        _deviceChangeTimer.Tick += async (_, _) =>
        {
            _deviceChangeTimer.Stop();
            await DetectDevicesAsync(forceProbe: true);
        };
        SourceInitialized += (_, _) =>
        {
            _windowSource = PresentationSource.FromVisual(this) as HwndSource;
            _windowSource?.AddHook(OnDeviceMessage);
            ThemeManager.ApplyWindowFrame(this);
        };
        Loaded += async (_, _) =>
        {
            try { _keyboardHook = new LowLevelKeyboardHook(HandleVolumeKey); }
            catch (System.ComponentModel.Win32Exception ex)
            {
                StatusText.Text = $"Volume key control unavailable: {ex.Message}";
            }
            if (_launchBackground && MinimizeToTrayCheck.IsChecked == true)
                HideToTray();
            _deviceDetectTimer.Start();
            await DetectDevicesAsync(forceProbe: true);
        };
        ShanlingIpText.TextChanged += (_, _) =>
        {
            if (_shanlingConnected && ShanlingIpText.Text.Trim() != _shanlingHost)
                SetShanlingDisconnected("Connect to confirm the new IP address");
        };
        Closing += MainWindow_Closing;
        Closed += (_, _) =>
        {
            _closing = true;
            if (_saveTimer.IsEnabled) SaveSettings();
            _windowSource?.RemoveHook(OnDeviceMessage);
            _deviceChangeTimer.Stop();
            _deviceDetectTimer.Stop();
            _dc07ApplyTimer.Stop();
            _dc07VolumeTimer.Stop();
            _shanlingApplyTimer.Stop();
            _keyboardHook?.Dispose();
            _volumeOsd.Close();
            _ = Task.Run(ShanlingClient.Disconnect);
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        };
    }

    private IntPtr OnDeviceMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int deviceChange = 0x0219;
        const int powerBroadcast = 0x0218;
        const int resumeAutomatic = 0x0012;
        if (message == deviceChange || (message == powerBroadcast && wParam.ToInt32() == resumeAutomatic))
        {
            _deviceChangeTimer.Stop();
            _deviceChangeTimer.Start();
        }
        return IntPtr.Zero;
    }

    private Task DetectDevicesAsync(bool forceProbe = false) =>
        Task.WhenAll(DetectDc07Async(), DetectShanlingAsync(forceProbe));

    private void InitializeTrayIcon()
    {
        var menu = new Forms.ContextMenuStrip { Renderer = new TrayMenuRenderer() };
        menu.Items.Add("Open DAC Control Center", null, (_, _) => RestoreFromTray());
        AddTrayVolume(menu, "iBasso DC07 Pro", VolumeSlider);
        AddTrayVolume(menu, "Shanling M1 Plus", ShanlingVolumeSlider);
        var target = new Forms.ToolStripMenuItem("Volume keys");
        foreach (var choice in new[] { ("Automatic", "auto"), ("iBasso DC07 Pro", "dc07"), ("Shanling M1 Plus", "shanling"), ("Windows volume", "windows") })
        {
            var item = new Forms.ToolStripMenuItem(choice.Item1);
            item.Click += (_, _) =>
            {
                _settings = _settings with { VolumeKeyTarget = choice.Item2 };
                SaveSettings();
            };
            target.DropDownOpening += (_, _) => item.Checked = (_settings.VolumeKeyTarget ?? "auto") == choice.Item2;
            target.DropDownItems.Add(item);
        }
        menu.Items.Add(target);
        menu.Items.Add("Copy diagnostics", null, (_, _) => CopyDiagnostics());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => { _allowClose = true; Close(); });
        _trayIcon.Text = "DAC Control Center";
        _trayIcon.Icon = Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? Drawing.SystemIcons.Application;
        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();
        _trayIcon.Visible = false;
    }

    private static void AddTrayVolume(Forms.ContextMenuStrip menu, string name, Slider slider)
    {
        var item = new Forms.ToolStripMenuItem();
        item.DropDownItems.Add("Volume up", null, (_, _) => AdjustVolume(slider, 1));
        item.DropDownItems.Add("Volume down", null, (_, _) => AdjustVolume(slider, -1));
        menu.Opening += (_, _) =>
        {
            item.Enabled = slider.IsEnabled;
            item.Text = slider.IsEnabled ? $"{name} · {(int)slider.Value}/{(int)slider.Maximum}" : $"{name} · Unavailable";
        };
        menu.Items.Add(item);
    }

    private void CopyDiagnostics()
    {
        string version = typeof(MainWindow).Assembly.GetName().Version?.ToString() ?? "Unknown";
        string sh = !_shanlingConnected ? "Unavailable" : _shanlingLineOut ? "Line Out" : "Connected";
        try
        {
            System.Windows.Clipboard.SetText($"DAC Control Center {version}\nDC07 Pro: {ConnectionText.Text}; {FirmwareText.Text}\nM1 Plus: {sh}\nLast app status: {StatusText.Text}");
        }
        catch (ExternalException) { StatusText.Text = "Clipboard unavailable. Try again."; }
    }

    private void LoadSettingsIntoUi()
    {
        RunAtStartupCheck.IsChecked = _settings.RunAtStartup;
        MinimizeToTrayCheck.IsChecked = _settings.MinimizeToTray;
        ShowOnDeviceCheck.IsChecked = _settings.ShowOnDeviceDetected;
        ThemeChoice.SelectedItem = ThemeChoice.Items.OfType<ListBoxItem>()
            .FirstOrDefault(item => (string)item.Tag == ThemeManager.Mode) ?? ThemeChoice.Items[0];
        // 9.7.4 shipped 192.168.1.16 as the default; keep it for upgrades with no saved address.
        ShanlingIpText.Text = _settings.ShanlingHost ?? "192.168.1.16";
        VolumeSlider.Maximum = _settings.Dc07VolumeLimit is >= 1 and <= 100 ? _settings.Dc07VolumeLimit.Value : 100;
        ProfileList.ItemsSource = _settings.Dc07Profiles ?? [];
        _loadingSettings = false;
        UpdateStartupRegistration(_settings.RunAtStartup);
    }

    private void SaveSettingsFromUi()
    {
        if (_loadingSettings) return;
        _settings = _settings with
        {
            RunAtStartup = RunAtStartupCheck.IsChecked == true,
            MinimizeToTray = MinimizeToTrayCheck.IsChecked == true,
            ShowOnDeviceDetected = ShowOnDeviceCheck.IsChecked == true
        };
        SaveSettings();
        UpdateStartupRegistration(_settings.RunAtStartup);
        if (!_settings.MinimizeToTray) _trayIcon.Visible = false;
    }

    private void QueueSettingsSave()
    {
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void SaveSettings()
    {
        _saveTimer.Stop();
        try { _settings.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText.Text = $"Could not save settings: {ex.Message}";
        }
    }

    private async void ConnectShanling_Click(object sender, RoutedEventArgs e) =>
        await DetectShanlingAsync(forceProbe: true);

    private string FormatDc07Volume(int volume) =>
        VolumeSlider.Maximum < 100 ? $"{volume} / 100 · app limit {(int)VolumeSlider.Maximum}" : $"{volume} / 100";

    private static string FormatBalance(int balance) => balance switch
    {
        < 10 => $"{10 - balance} left",
        > 10 => $"{balance - 10} right",
        _ => "Center"
    };

    private void CenterBalance_Click(object sender, RoutedEventArgs e)
    {
        BalanceSlider.Value = 10;
    }

    private static void UpdateStartupRegistration(bool enabled)
    {
        const string runKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string appValue = "DAC Control Center";
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(runKey, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(runKey, writable: true)
                ?? throw new InvalidOperationException("Could not open the Windows startup registry key.");
            if (!enabled) { key.DeleteValue(appValue, throwOnMissingValue: false); return; }
            string exe = IOPath.Combine(AppContext.BaseDirectory, "DAC Control Center.exe");
            if (!File.Exists(exe)) exe = Environment.ProcessPath ?? string.Empty;
            if (string.IsNullOrWhiteSpace(exe)) return;
            key.SetValue(appValue, $"\"{exe}\" --background");
        }
        catch { /* Startup registration is optional; app remains usable without it. */ }
    }

    private void HideToTray()
    {
        if (!MinimizeToTrayCheck.IsChecked.GetValueOrDefault()) return;
        _trayIcon.Visible = true;
        Hide();
        WindowState = WindowState.Normal;
    }

    private void RestoreFromTray()
    {
        _trayIcon.Visible = false;
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    /// <summary>Called when the app is launched again while already running.</summary>
    internal void BringToFront()
    {
        RestoreFromTray();
        // Briefly topmost so the window comes forward even if Windows blocks a plain Activate.
        Topmost = true;
        Topmost = false;
        Focus();
    }

    private void ShowWhenDeviceAppears()
    {
        if (ShowOnDeviceCheck.IsChecked == true && !IsVisible)
            RestoreFromTray();
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_allowClose && MinimizeToTrayCheck.IsChecked == true)
        {
            e.Cancel = true;
            HideToTray();
        }
    }

    private void SaveProfile_Click(object sender, RoutedEventArgs e)
    {
        string name = ProfileName.Text.Trim();
        int? limit = null;
        if (ProfileLimit.Text.Trim().Length > 0)
        {
            if (!int.TryParse(ProfileLimit.Text, out int value) || value is < 1 or > 100)
            {
                StatusText.Text = "Enter a profile volume limit from 1 to 100, or leave it blank.";
                return;
            }
            limit = value;
        }
        if (name.Length == 0)
        {
            StatusText.Text = "Enter a name for the headphone profile.";
            return;
        }
        if (!_dc07Present || _applyingProfile || FilterCombo.SelectedIndex < 0 || GainCombo.SelectedIndex < 0) return;
        var profile = new HeadphoneProfile(name, FilterCombo.SelectedIndex, HpFilterCheck.IsChecked == true,
            GainCombo.SelectedIndex, (int)BalanceSlider.Value, limit);
        var profiles = (_settings.Dc07Profiles ?? []).Where(p => !string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            .Append(profile).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        _settings = _settings with { Dc07Profiles = profiles };
        ProfileList.ItemsSource = profiles;
        ProfileList.SelectedItem = profile;
        StatusText.Text = $"Saved headphone profile · {name}";
        SaveSettings();
    }

    private void DeleteProfile_Click(object sender, RoutedEventArgs e)
    {
        if (ProfileList.SelectedItem is not HeadphoneProfile profile) return;
        var profiles = (_settings.Dc07Profiles ?? []).Where(p => p != profile).ToArray();
        _settings = _settings with { Dc07Profiles = profiles };
        ProfileList.ItemsSource = profiles;
        SaveSettings();
    }

    private async void ApplyProfile_Click(object sender, RoutedEventArgs e)
    {
        if (!_dc07Present || _applyingProfile || ProfileList.SelectedItem is not HeadphoneProfile profile) return;
        if (_dc07ApplyTimer.IsEnabled || _dc07IoLock.CurrentCount == 0)
        {
            StatusText.Text = "Wait for the current DAC adjustment to finish, then apply the profile.";
            return;
        }
        _applyingProfile = true;
        Dc07Controls.IsEnabled = false;
        _dc07VolumeTimer.Stop();
        _dc07SettingsRevision++;
        int revision = _dc07SettingsRevision;
        await _dc07IoLock.WaitAsync();
        try
        {
            StatusText.Text = $"Applying headphone profile · {profile.Name}";
            var state = await Task.Run(() => _controller.ApplyProfile(profile));
            if (_closing || !_dc07Present || revision != _dc07SettingsRevision) return;
            _settings = _settings with { Dc07Balance = profile.Balance, Dc07VolumeLimit = profile.VolumeLimit };
            _updatingUi = true;
            try { VolumeSlider.Maximum = profile.VolumeLimit ?? 100; }
            finally { _updatingUi = false; }
            ShowState(state);
            StatusText.Text = $"Headphone profile applied · {profile.Name}";
            SaveSettings();
        }
        catch (Exception ex)
        {
            _dc07Present = false;
            _loadedState = false;
            SetConnected(false);
            StatusText.Text = $"Profile could not be applied: {ex.Message}. Reconnecting to read the DAC state.";
        }
        finally
        {
            _dc07IoLock.Release();
            _applyingProfile = false;
            Dc07Controls.IsEnabled = _dc07Present;
        }
    }

    private static void AdjustVolume(Slider slider, int delta)
    {
        if (slider.IsEnabled) slider.Value = Math.Clamp(slider.Value + delta, slider.Minimum, slider.Maximum);
    }

    private bool HandleVolumeKey(bool up, bool alt)
    {
        bool dc = _dc07Present && VolumeSlider.IsEnabled;
        bool sh = _shanlingConnected && ShanlingVolumeSlider.IsEnabled;
        string? target = _settings.VolumeKeyTarget;
        if (_closing || target == "windows") return false;
        if (target == "dc07") sh = false;
        if (target == "shanling") dc = false;
        if (!(dc ^ sh)) return false;

        var slider = dc ? VolumeSlider : ShanlingVolumeSlider;
        int step = alt ? 5 : 1;
        AdjustVolume(slider, up ? step : -step);
        _volumeOsd.Show(dc ? "iBasso DC07 Pro" : "Shanling M1 Plus",
            (int)slider.Value, (int)slider.Maximum, up);
        return true;
    }

    private async Task ApplyDc07VolumeFastAsync()
    {
        if (_closing || !_loadedState || !_dc07Present) return;
        if (!await _dc07IoLock.WaitAsync(0))
        {
            _dc07VolumeTimer.Stop(); _dc07VolumeTimer.Start();
            return;
        }
        int value = (int)VolumeSlider.Value;
        try
        {
            await Task.Run(() => _controller.SetVolumeFast(value));
            StatusText.Text = $"DC07 Pro volume · {FormatDc07Volume(value)}";
        }
        catch (Exception ex) { StatusText.Text = $"DC07 volume update failed: {ex.Message}"; }
        finally { _dc07IoLock.Release(); }
        if (_dc07VolumeTimer.IsEnabled) { _dc07VolumeTimer.Stop(); _dc07VolumeTimer.Start(); }
    }

    private void ScheduleDc07Apply()
    {
        if (!_loadedState || _updatingUi) return;
        _dc07SettingsRevision++;
        _dc07ApplyTimer.Stop();
        _dc07ApplyTimer.Start();
        StatusText.Text = "Pending changes…";
    }

    private async Task ApplyDc07ChangesAsync()
    {
        if (_closing || !_loadedState || !_dc07Present) return;
        if (!await _dc07IoLock.WaitAsync(0))
        {
            _dc07ApplyTimer.Interval = TimeSpan.FromMilliseconds(120);
            _dc07ApplyTimer.Stop(); _dc07ApplyTimer.Start();
            return;
        }
        _dc07ApplyTimer.Interval = TimeSpan.FromMilliseconds(100);
        int revision = _dc07SettingsRevision;
        int filter = FilterCombo.SelectedIndex;
        int hp = HpFilterCheck.IsChecked == true ? 1 : 0;
        int gain = GainCombo.SelectedIndex is >= 0 and <= 2 ? GainCombo.SelectedIndex : 1;
        int balance = (int)BalanceSlider.Value;
        int spdif = SpdifCheck.IsChecked == true ? 1 : 0;
        int rotation = RotationCheck.IsChecked == true ? 1 : 0;
        int keys = HardwareKeysCheck.IsChecked == true ? 1 : 0;
        int timeout = TimeoutCombo.SelectedIndex is >= 0 and <= 3 ? TimeoutCombo.SelectedIndex : 0;
        try
        {
            StatusText.Text = "Applying DC07 changes…";
            var state = await Task.Run(() => _controller.ApplySettings(filter, hp, spdif, balance, gain, rotation, keys, timeout));
            if (_closing || !_dc07Present || revision != _dc07SettingsRevision) return;
            ShowState(state, includeVolume: false);
            StatusText.Text = "DC07 settings synchronized · readback verified";
        }
        catch (Exception ex) { StatusText.Text = $"DC07 update failed: {ex.Message}"; }
        finally { _dc07IoLock.Release(); }
        if (_dc07ApplyTimer.IsEnabled) { _dc07ApplyTimer.Stop(); _dc07ApplyTimer.Start(); }
    }

    private async Task ApplyShanlingVolumeAsync()
    {
        if (_closing || !_shanlingConnected || _shanlingLineOut || _shanlingHost is not string ip) return;
        if (!await _shanlingApplyLock.WaitAsync(0))
        {
            _shanlingApplyTimer.Interval = TimeSpan.FromMilliseconds(25);
            _shanlingApplyTimer.Stop(); _shanlingApplyTimer.Start();
            return;
        }
        _shanlingApplyTimer.Interval = TimeSpan.FromMilliseconds(25);
        int revision = _shanlingVolumeRevision;
        int value = (int)ShanlingVolumeSlider.Value;
        try
        {
            ShanlingStatusText.Text = $"Setting volume to {value}…";
            var state = await Task.Run(() => ShanlingClient.SetVolume(ip, value));
            if (_closing || _shanlingHost != ip || revision != _shanlingVolumeRevision) return;
            _updatingUi = true;
            try { ShowShanlingState(state); }
            finally { _updatingUi = false; }
            ShanlingStatusText.Text = $"Connected · volume {state.Volume}";
        }
        catch (Exception ex)
        {
            SetShanlingDisconnected($"Volume update failed · {ex.Message}");
        }
        finally { _shanlingApplyLock.Release(); }
        if (_shanlingApplyTimer.IsEnabled) { _shanlingApplyTimer.Stop(); _shanlingApplyTimer.Start(); }
    }

    private async Task DetectShanlingAsync(bool forceProbe = false)
    {
        if (_closing || _autoConnecting) return;
        _autoConnecting = true;
        string ip = ShanlingIpText.Text.Trim();
        try
        {
            bool usbPresent = await Task.Run(IsShanlingUsbAudioPresent);
            if (_closing) return;
            if (!usbPresent || !IPAddress.TryParse(ip, out var address) ||
                address.AddressFamily != AddressFamily.InterNetwork)
            {
                bool wasConnected = _shanlingConnected;
                SetShanlingDisconnected(!usbPresent ? "Waiting for Shanling USB audio" : "Enter the player’s IPv4 address");
                if (wasConnected) await Task.Run(ShanlingClient.Disconnect);
                return;
            }

            if (ip != _shanlingHost && _shanlingConnected)
                SetShanlingDisconnected("Connecting to the player…");
            if (!forceProbe && _shanlingHost == ip &&
                DateTime.UtcNow - _lastShanlingProbeUtc < TimeSpan.FromSeconds(5)) return;

            _shanlingHost = ip;
            _lastShanlingProbeUtc = DateTime.UtcNow;
            int revision = _shanlingVolumeRevision;
            var state = await Task.Run(() => ShanlingClient.Refresh(ip));
            if (_closing || ShanlingIpText.Text.Trim() != ip) return;
            bool wasReady = _shanlingConnected;
            _shanlingConnected = true;
            _shanlingLineOut = state.LineOut;
            ShanlingVolumeSlider.IsEnabled = !state.LineOut;
            if (state.LineOut) _shanlingApplyTimer.Stop();
            if (!wasReady) ShowWhenDeviceAppears();
            if (_settings.ShanlingHost != ip)
            {
                _settings = _settings with { ShanlingHost = ip };
                QueueSettingsSave();
            }

            if (state.LineOut || (revision == _shanlingVolumeRevision && !_shanlingApplyTimer.IsEnabled &&
                _shanlingApplyLock.CurrentCount != 0 && !ShanlingVolumeSlider.IsMouseCaptureWithin))
            {
                _updatingUi = true;
                try { ShowShanlingState(state); }
                finally { _updatingUi = false; }
            }
            ShanlingStatusText.Text = state.LineOut ? "Line Out · Fixed level" : $"Connected · USB DAC + SyncLink · {ip}";
        }
        catch (Exception ex)
        {
            SetShanlingDisconnected($"SyncLink unavailable · {ex.Message}", keepHost: true);
            await Task.Run(ShanlingClient.Disconnect);
        }
        finally { _autoConnecting = false; }
    }

    private void SetShanlingDisconnected(string message, bool keepHost = false)
    {
        _shanlingConnected = false;
        _shanlingLineOut = false;
        if (!keepHost) _shanlingHost = null;
        _shanlingVolumeRevision++;
        _shanlingApplyTimer.Stop();
        ShanlingVolumeSlider.IsEnabled = false;
        ShanlingVolumeValue.Text = "—";
        ShanlingStatusText.Text = message;
    }

    private static bool IsShanlingUsbAudioPresent()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT PNPDeviceID, ConfigManagerErrorCode FROM Win32_PnPEntity WHERE PNPDeviceID LIKE '%VID_20B1&PID_301F%'");
            using var results = searcher.Get();
            foreach (ManagementObject device in results)
            {
                using (device)
                {
                    var id = device["PNPDeviceID"]?.ToString() ?? string.Empty;
                    var error = device["ConfigManagerErrorCode"];
                    if (id.Contains("VID_20B1&PID_301F", StringComparison.OrdinalIgnoreCase) &&
                        (error is null || Convert.ToInt32(error) == 0)) return true;
                }
            }
        }
        catch { }
        return false;
    }

    private async Task DetectDc07Async()
    {
        if (_closing || _detectingDc07) return;
        _detectingDc07 = true;
        try
        {
            bool present = await Task.Run(() => DeviceList.Local.GetHidDevices(0x2FC6, 0xF0B7).Any());
            if (_closing) return;
            if (present && !_dc07Present)
            {
                StatusText.Text = "DC07 Pro detected · reading settings…";
                int? savedBalance = _settings.Dc07Balance;
                int? volumeLimit = CurrentVolumeLimit();
                await _dc07IoLock.WaitAsync();
                Dc07State state;
                try { state = await Task.Run(() => _controller.ReadState(savedBalance, volumeLimit)); }
                finally { _dc07IoLock.Release(); }
                if (_closing) return;
                ShowState(state);
                _dc07Present = true;
                SetConnected(true);
                ShowWhenDeviceAppears();
                StatusText.Text = state.VolumeLimited
                    ? $"DC07 Pro detected · volume lowered to the app limit of {volumeLimit}"
                    : "DC07 Pro detected automatically · live control ready";
            }
            else if (!present && _dc07Present)
            {
                _dc07Present = false;
                _loadedState = false;
                _dc07ApplyTimer.Stop();
                _dc07VolumeTimer.Stop();
                _dc07SettingsRevision++;
                SetConnected(false);
                StatusText.Text = "DC07 Pro disconnected · waiting for device";
            }
            else if (present && !_dc07VolumeTimer.IsEnabled && !VolumeSlider.IsMouseCaptureWithin &&
                DateTime.UtcNow - _lastDc07VolumeReadUtc >= TimeSpan.FromSeconds(4) &&
                await _dc07IoLock.WaitAsync(0))
            {
                _lastDc07VolumeReadUtc = DateTime.UtcNow;
                try
                {
                    int? volumeLimit = CurrentVolumeLimit();
                    var (volume, limited) = await Task.Run(() => _controller.ReadVolume(volumeLimit));
                    if (limited && !_closing) StatusText.Text = $"DC07 Pro volume lowered to the app limit of {volumeLimit}";
                    if (_closing || !_dc07Present || _dc07VolumeTimer.IsEnabled || VolumeSlider.IsMouseCaptureWithin) return;
                    _updatingUi = true;
                    try
                    {
                        VolumeSlider.Value = volume;
                        VolumeValue.Text = FormatDc07Volume(volume);
                    }
                    finally { _updatingUi = false; }
                }
                finally { _dc07IoLock.Release(); }
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"DC07 detected, retrying connection: {ex.Message}";
        }
        finally { _detectingDc07 = false; }
    }

    private int? CurrentVolumeLimit() =>
        _settings.Dc07VolumeLimit is >= 1 and < 100 ? _settings.Dc07VolumeLimit : null;

    private void ShowShanlingState(ShanlingState state)
    {
        ShanlingVolumeSlider.Maximum = Math.Max(1, state.MaxVolume);
        ShanlingVolumeSlider.Value = Math.Clamp(state.Volume, 0, (int)ShanlingVolumeSlider.Maximum);
        ShanlingVolumeValue.Text = state.LineOut ? "Fixed" : $"{(int)ShanlingVolumeSlider.Value} / {(int)ShanlingVolumeSlider.Maximum}";
    }

    private void ShowState(Dc07State state, bool includeVolume = true)
    {
        _updatingUi = true;
        _loadedState = true;
        if (includeVolume)
        {
            VolumeSlider.Value = state.Volume;
            VolumeValue.Text = FormatDc07Volume(state.Volume);
        }
        FilterCombo.SelectedIndex = state.Filter is >= 0 and <= 4 ? state.Filter : 4;
        HpFilterCheck.IsChecked = state.HpFilter == 1;
        if (state.Firmware is not null || !_dc07Present) FirmwareText.Text = state.Firmware ?? "Not reported";
        SpdifCheck.IsChecked = state.Spdif == 1;
        int balance = _settings.Dc07Balance is >= 0 and <= 20 ? _settings.Dc07Balance.Value : state.Balance;
        BalanceSlider.Value = balance;
        BalanceValue.Text = FormatBalance(balance);
        GainCombo.SelectedIndex = state.Gain is >= 0 and <= 2 ? state.Gain : 1;
        RotationCheck.IsChecked = state.Rotation == 1;
        HardwareKeysCheck.IsChecked = state.HardwareKeys == 1;
        TimeoutCombo.SelectedIndex = state.ScreenTimeout is >= 0 and <= 3 ? state.ScreenTimeout : 0;
        _updatingUi = false;
    }

    private void MinimizeWindow_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeWindow_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseWindow_Click(object sender, RoutedEventArgs e) => Close();

    private void SetConnected(bool connected)
    {
        Dc07Controls.IsEnabled = connected && !_applyingProfile;
        if (!connected) FirmwareText.Text = "FPGA —";
        // Resource reference (not a copied brush) so the dot recolours when the theme changes.
        ConnectionDot.SetResourceReference(Shape.FillProperty, connected ? "Accent" : "Muted");
        ConnectionText.Text = connected ? "Connected" : "Disconnected";
    }

}
