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


internal sealed record AppSettings(bool RunAtStartup, bool MinimizeToTray, bool ShowOnDeviceDetected, int? Dc07Balance = null, string? ShanlingHost = null,
    HeadphoneProfile[]? Dc07Profiles = null, int? Dc07VolumeLimit = null, string? VolumeKeyTarget = null,
    string? Theme = null)
{
    private static string SettingsPath => IOPath.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DAC Control Center", "settings.json");
    public static AppSettings Load()
    {
        try { return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath)) ?? new(false, true, true); }
        catch { return new(false, true, true); }
    }
    public void Save()
    {
        string path = SettingsPath;
        Directory.CreateDirectory(IOPath.GetDirectoryName(path)!);
        string temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally { File.Delete(temporaryPath); }
    }

}

internal sealed record HeadphoneProfile(string Name, int Filter, bool HpFilter, int Gain, int Balance, int? VolumeLimit);

internal sealed record ShanlingState(
    int MaxVolume, int Volume, bool Muted, bool LineOut,
    string Title, string Artist, string Album,
    int Position, int Duration, int PlayStatus,
    int QueueIndex, int QueueTotal, int PlayMode)
{
    public string PlayModeLabel => PlayMode switch
    {
        0 => "Sequential", 1 => "Repeat one", 2 => "Random", 3 => "Repeat all", _ => "Unknown"
    };
}

internal static class ShanlingClient
{
    private const uint LoginReq = 257, LoginResp = 258, LogoutReq = 259;
    private const uint GetModeReq = 769, GetModeResp = 770, SetModeReq = 771, SetModeResp = 772;
    private const uint GetVolumeReq = 774, GetVolumeResp = 775, SetVolumeReq = 776, SetVolumeResp = 777;
    private const uint GetInfoReq = 779, GetInfoResp = 780;
    private const uint PlayControlReq = 787, PlayControlResp = 788, SeekReq = 790;
    private const uint GetStatusReq = 803, GetStatusResp = 804;

    // Keep one authenticated SyncLink TCP session alive after Connect. The M1 Plus
    // is used in DAC mode, so this client deliberately sends volume commands only.
    private static readonly object SessionGate = new();
    private static SyncSession? _activeSession;
    private static string? _activeHost;
    private static VolumeData? _cachedVolume;

    public static ShanlingState Refresh(string host)
    {
        lock (SessionGate)
        {
            try
            {
                EnsureSession(host);
                _cachedVolume = _activeSession!.ReadVolumeState();
                return ToUiState(_cachedVolume!);
            }
            catch
            {
                CloseSession();
                throw;
            }
        }
    }

    public static ShanlingState SetVolume(string host, int value)
    {
        lock (SessionGate)
        {
            EnsureSession(host);
            try
            {
                // Volume max/mute state is cached from initial connect. During slider
                // movement send only SetVolume and consume its acknowledgement: no
                // extra GetVolume round trips, which makes continuous adjustment faster.
                var current = _cachedVolume ?? _activeSession!.ReadVolumeState();
                if (current.LineOut) throw new InvalidOperationException("M1 Plus is in Line Out mode; its player volume is fixed.");
                value = Math.Clamp(value, 0, current.Max);
                byte[] nested = ProtoInt(1, current.Max).Concat(ProtoInt(2, value)).Concat(ProtoInt(3, current.Muted ? 1 : 0)).ToArray();
                _activeSession!.Request(SetVolumeReq, ProtoBytes(1, nested), SetVolumeResp);
                _cachedVolume = current with { Volume = value };
                return ToUiState(_cachedVolume!);
            }
            catch
            {
                // A failed TCP session must not poison the next slider adjustment.
                CloseSession();
                throw;
            }
        }
    }

    private static ShanlingState ToUiState(VolumeData v) =>
        new(v.Max, v.Volume, v.Muted, v.LineOut, "", "", "", 0, 0, 0, 0, 0, 0);

    private static void EnsureSession(string host)
    {
        if (!IPAddress.TryParse(host, out var address) || address.AddressFamily != AddressFamily.InterNetwork)
            throw new ArgumentException("Enter a valid IPv4 address for the Shanling M1 Plus.");
        if (_activeSession is not null && string.Equals(_activeHost, host, StringComparison.OrdinalIgnoreCase)) return;
        CloseSession();
        _activeSession = new SyncSession(address);
        _activeHost = host;
    }

    public static void Disconnect() { lock (SessionGate) CloseSession(); }

    private static void CloseSession()
    {
        try { _activeSession?.Dispose(); } catch { }
        _activeSession = null;
        _activeHost = null;
        _cachedVolume = null;
    }

    public static ShanlingState Control(string host, string action) => WithSession(host, session =>
    {
        int command = action switch { "play" => 0, "next" => 1, "previous" => 2, "pause" => 5, _ => throw new ArgumentOutOfRangeException(nameof(action)) };
        session.Request(PlayControlReq, ProtoInt(1, command), PlayControlResp);
        return session.ReadState();
    });

    public static ShanlingState Seek(string host, int position) => WithSession(host, session =>
    {
        var state = session.ReadState();
        int absolute = Math.Max(0, position);
        session.Send(SeekReq, ProtoInt(1, absolute));
        return session.ReadState();
    });

    public static ShanlingState SetMode(string host, int mode) => WithSession(host, session =>
    {
        if (mode is < 0 or > 3) throw new ArgumentOutOfRangeException(nameof(mode));
        session.Request(SetModeReq, ProtoInt(1, mode), SetModeResp);
        return session.ReadState();
    });

    private static T WithSession<T>(string host, Func<SyncSession, T> action)
    {
        if (!IPAddress.TryParse(host, out var address) || address.AddressFamily != AddressFamily.InterNetwork)
            throw new ArgumentException("Enter a valid IPv4 address for the Shanling M1 Plus.");
        using var session = new SyncSession(address);
        return action(session);
    }

    private sealed class SyncSession : IDisposable
    {
        private readonly TcpClient _client = new(AddressFamily.InterNetwork);
        private readonly NetworkStream _stream;
        private int _sequence = 1000;

        public SyncSession(IPAddress address)
        {
            _client.NoDelay = true; // Disable Nagle buffering for low-latency slider updates.
            _client.ReceiveTimeout = 1500;
            _client.SendTimeout = 1500;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                _client.ConnectAsync(address, 1751, timeout.Token).AsTask().GetAwaiter().GetResult();
                _stream = _client.GetStream();
                Send(LoginReq, [], 99, 64);
                _ = ReadExpected(LoginResp, TimeSpan.FromSeconds(4));
            }
            catch
            {
                _client.Dispose();
                throw;
            }
        }

        public VolumeData ReadVolumeState() => ParseVolume(Request(GetVolumeReq, [], GetVolumeResp));

        public ShanlingState ReadState()
        {
            var volume = ParseVolume(Request(GetVolumeReq, [], GetVolumeResp));
            var info = ParsePlayback(Request(GetInfoReq, [], GetInfoResp));
            var status = ParseFields(Request(GetStatusReq, [], GetStatusResp));
            var mode = ParseFields(Request(GetModeReq, [], GetModeResp));
            return new ShanlingState(
                volume.Max, volume.Volume, volume.Muted, volume.LineOut,
                info.Title, info.Artist, info.Album, info.Position, info.Duration,
                GetInt(status, 1), GetInt(status, 2), GetInt(status, 3), GetInt(mode, 1));
        }

        public byte[] Request(uint command, byte[] payload, uint response)
        {
            Send(command, payload);
            return ReadExpected(response, TimeSpan.FromSeconds(5));
        }

        public void Send(uint command, byte[] payload, int? fixedSequence = null, byte priority = 64)
        {
            int seq = fixedSequence ?? _sequence++;
            byte[] header = new byte[12];
            header[0] = (byte)seq; header[1] = (byte)(seq >> 8); header[2] = (byte)(seq >> 16);
            header[3] = priority;
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4, 4), command);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8, 4), (uint)payload.Length);
            _stream.Write(header, 0, header.Length);
            if (payload.Length > 0) _stream.Write(payload, 0, payload.Length);
            _stream.Flush();
        }

        private byte[] ReadExpected(uint expected, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                byte[] header = ReadExact(12);
                uint command = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4, 4));
                uint length = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8, 4));
                if (length > 16 * 1024 * 1024) throw new InvalidDataException($"Invalid SyncLink frame length: {length}");
                byte[] payload = ReadExact((int)length);
                if (command == expected) return payload;
                if (command == 260) throw new IOException("M1 Plus ended the SyncLink session.");
                // Unsolicited notifications are ignored here; the next refresh obtains current state.
            }
            throw new TimeoutException($"M1 Plus did not return SyncLink command {expected}.");
        }

        private byte[] ReadExact(int length)
        {
            byte[] buffer = new byte[length];
            int offset = 0;
            while (offset < length)
            {
                int read = _stream.Read(buffer, offset, length - offset);
                if (read == 0) throw new IOException("M1 Plus closed the SyncLink connection.");
                offset += read;
            }
            return buffer;
        }

        public void Dispose()
        {
            try { Send(LogoutReq, [], 98, 0); } catch { }
            _stream.Dispose();
            _client.Dispose();
        }
    }

    private sealed record VolumeData(int Max, int Volume, bool Muted, bool LineOut);
    private sealed record PlaybackData(string Title, string Artist, string Album, int Position, int Duration);

    private static VolumeData ParseVolume(byte[] payload)
    {
        var fields = ParseFields(payload);
        if (fields.TryGetValue(1, out var nested) && nested.LastOrDefault() is byte[] bytes)
            fields = ParseFields(bytes);
        return new VolumeData(GetInt(fields, 1), GetInt(fields, 2), GetInt(fields, 3) == 1, GetInt(fields, 4) == 1);
    }

    private static PlaybackData ParsePlayback(byte[] payload)
    {
        var fields = ParseFields(payload);
        if (fields.TryGetValue(1, out var nested) && nested.LastOrDefault() is byte[] bytes)
            fields = ParseFields(bytes);
        return new PlaybackData(GetString(fields, 4), GetString(fields, 5), GetString(fields, 6),
            GetInt(fields, 15), GetInt(fields, 16));
    }

    private static Dictionary<int, List<object>> ParseFields(byte[] data)
    {
        var result = new Dictionary<int, List<object>>();
        int pos = 0;
        ulong Varint()
        {
            ulong value = 0; int shift = 0;
            while (pos < data.Length && shift <= 63)
            {
                byte b = data[pos++];
                value |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return value;
                shift += 7;
            }
            throw new InvalidDataException("Invalid protobuf varint in SyncLink payload.");
        }
        while (pos < data.Length)
        {
            ulong key = Varint();
            int field = (int)(key >> 3), wire = (int)(key & 7);
            if (field == 0) throw new InvalidDataException("Invalid SyncLink protobuf field.");
            object value;
            switch (wire)
            {
                case 0: value = Varint(); break;
                case 1:
                    if (pos + 8 > data.Length) throw new InvalidDataException("Truncated SyncLink field.");
                    value = data.AsSpan(pos, 8).ToArray(); pos += 8; break;
                case 2:
                    int len = checked((int)Varint());
                    if (len < 0 || pos + len > data.Length) throw new InvalidDataException("Truncated SyncLink field.");
                    value = data.AsSpan(pos, len).ToArray(); pos += len; break;
                case 5:
                    if (pos + 4 > data.Length) throw new InvalidDataException("Truncated SyncLink field.");
                    value = data.AsSpan(pos, 4).ToArray(); pos += 4; break;
                default: throw new InvalidDataException($"Unsupported SyncLink wire type {wire}.");
            }
            if (!result.TryGetValue(field, out var list)) result[field] = list = [];
            list.Add(value);
        }
        return result;
    }

    private static int GetInt(Dictionary<int, List<object>> fields, int field) =>
        fields.TryGetValue(field, out var values) && values.LastOrDefault() is ulong n ? (int)Math.Min(int.MaxValue, n) : 0;

    private static string GetString(Dictionary<int, List<object>> fields, int field) =>
        fields.TryGetValue(field, out var values) && values.LastOrDefault() is byte[] bytes
            ? Encoding.UTF8.GetString(bytes).TrimEnd('\0') : "";

    private static byte[] ProtoInt(int field, int value)
    {
        if (value == 0) return [];
        return Varint((ulong)((field << 3) | 0)).Concat(Varint((ulong)value)).ToArray();
    }

    private static byte[] ProtoBytes(int field, byte[] value) =>
        Varint((ulong)((field << 3) | 2)).Concat(Varint((ulong)value.Length)).Concat(value).ToArray();

    private static byte[] Varint(ulong value)
    {
        var bytes = new List<byte>();
        while (value > 0x7F) { bytes.Add((byte)((value & 0x7F) | 0x80)); value >>= 7; }
        bytes.Add((byte)value);
        return bytes.ToArray();
    }
}

internal sealed record Dc07State(
    int Volume, int Filter, int HpFilter, int Spdif, int Balance, int Gain,
    int Rotation, int HardwareKeys, int ScreenTimeout, string? Firmware, bool VolumeLimited = false);

internal sealed class Dc07Controller
{
    private const int Vid = 0x2FC6;
    private const int Pid = 0xF0B7;

    public Dc07State ReadState(int? savedBalance = null, int? volumeLimit = null)
    {
        var connection = Open();
        using var stream = connection.Stream;
        var current = ReadAll(connection.Device, stream);
        // The app volume limit must hold on the hardware, not only on the slider:
        // a DAC that reconnects above the limit is lowered before control is handed over.
        bool limited = false;
        if (volumeLimit is int limit && current.Volume > limit)
        {
            SetVolumeVerified(connection.Device, stream, limit);
            current = current with { Volume = limit };
            limited = true;
        }
        // With no saved preference, recover a full-left startup value to center.
        int balance = savedBalance is >= 0 and <= 20
            ? savedBalance.Value
            : current.Balance == 0 ? 10 : current.Balance;
        if (balance == current.Balance) return current with { VolumeLimited = limited };

        return WriteAudio(connection.Device, stream, current.Spdif, balance, current.Gain) with { VolumeLimited = limited };
    }

    // Periodic idle readback. Also catches the DAC's own knob raising volume past the app limit.
    public (int Volume, bool Limited) ReadVolume(int? volumeLimit = null)
    {
        var connection = Open();
        using var stream = connection.Stream;
        int volume = QueryVolume(connection.Device, stream);
        if (volumeLimit is int limit && volume > limit)
        {
            SetVolumeVerified(connection.Device, stream, limit);
            return (limit, true);
        }
        return (volume, false);
    }

    private static void SetVolumeVerified(HidDevice device, HidStream stream, int target)
    {
        Write(device, stream, [1, 16, 239, (byte)target, (byte)target, 0, 0, 0]);
        Thread.Sleep(180);
        if (QueryVolume(device, stream) != target)
            throw new InvalidOperationException("Could not verify the lower hardware volume.");
    }

    public Dc07State ApplyProfile(HeadphoneProfile profile)
    {
        if (profile.Filter is < 0 or > 4 || profile.Gain is < 0 or > 2 || profile.Balance is < 0 or > 20 ||
            profile.VolumeLimit is < 1 or > 100) throw new InvalidDataException("The headphone profile contains invalid settings.");

        var connection = Open();
        using var stream = connection.Stream;
        var current = ReadAll(connection.Device, stream, readFirmware: false);
        int target = profile.Gain > current.Gain ? 0 : Math.Min(current.Volume, profile.VolumeLimit ?? 100);
        if (target != current.Volume)
        {
            SetVolumeVerified(connection.Device, stream, target);
            current = current with { Volume = target };
        }
        return ApplySettings(connection.Device, stream, current, profile.Filter, profile.HpFilter ? 1 : 0,
            current.Spdif, profile.Balance, profile.Gain, current.Rotation, current.HardwareKeys, current.ScreenTimeout);
    }

    public Dc07State ApplySettings(int filter, int hp, int spdif, int balance, int gain,
        int rotation, int hardwareKeys, int timeout)
    {
        var connection = Open();
        using var stream = connection.Stream;
        var current = ReadAll(connection.Device, stream, readFirmware: false);
        return ApplySettings(connection.Device, stream, current, filter, hp, spdif, balance, gain,
            rotation, hardwareKeys, timeout);
    }

    private static Dc07State ApplySettings(HidDevice device, HidStream stream, Dc07State current, int filter,
        int hp, int spdif, int balance, int gain, int rotation, int hardwareKeys, int timeout)
    {
        if (current.Filter != filter || current.HpFilter != hp)
        {
            Write(device, stream, [17, 32, 223, 0, (byte)filter, (byte)hp, 0, 0]);
            Thread.Sleep(180);
            var response = QueryFilter(device, stream);
            if (response.Length < 6 || response[4] != filter || response[5] != hp)
                throw new InvalidOperationException("DC07 filter readback did not match the requested values.");
        }
        if (current.Spdif != spdif || current.Balance != balance || current.Gain != gain)
        {
            Write(device, stream, [25, 48, 207, 0, (byte)spdif, (byte)balance, (byte)gain, 0]);
            Thread.Sleep(180);
            var response = QueryAudio(device, stream);
            if (response.Length < 7 || response[4] != spdif || response[5] != balance || response[6] != gain)
                throw new InvalidOperationException("DC07 output readback did not match the requested values.");
        }
        if (current.Rotation != rotation || current.HardwareKeys != hardwareKeys || current.ScreenTimeout != timeout)
        {
            Write(device, stream, [25, 64, 191, 0, (byte)rotation, (byte)hardwareKeys, (byte)timeout, 0]);
            Thread.Sleep(180);
            var response = QueryDisplay(device, stream);
            if (response.Length < 7 || response[4] != rotation || response[5] != hardwareKeys || response[6] != timeout)
                throw new InvalidOperationException("DC07 display readback did not match the requested values.");
        }

        return current with
        {
            Filter = filter,
            HpFilter = hp,
            Spdif = spdif,
            Balance = balance,
            Gain = gain,
            Rotation = rotation,
            HardwareKeys = hardwareKeys,
            ScreenTimeout = timeout
        };
    }

    // Low-latency volume path: one HID write only. No full-state read, sleep, or readback.
    // The device is read back during the normal periodic refresh, not on every knob tick.
    public void SetVolumeFast(int value)
    {
        if (value is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(value));
        var connection = Open();
        using var stream = connection.Stream;
        Write(connection.Device, stream, [1, 16, 239, (byte)value, (byte)value, 0, 0, 0]);
    }

    public Dc07State SetVolume(int value)
    {
        if (value is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(value));
        var connection = Open();
        using var stream = connection.Stream;
        _ = ReadAll(connection.Device, stream);
        Write(connection.Device, stream, [1, 16, 239, (byte)value, (byte)value, 0, 0, 0]);
        Thread.Sleep(250);
        var after = ReadAll(connection.Device, stream);
        if (after.Volume != value) throw new InvalidOperationException($"Volume readback mismatch. Expected {value}, received {after.Volume}.");
        return after;
    }

    public Dc07State SetFilter(int filter, int hpFilter)
    {
        if (filter is < 0 or > 4) throw new ArgumentOutOfRangeException(nameof(filter));
        if (hpFilter is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(hpFilter));
        var connection = Open();
        using var stream = connection.Stream;
        _ = ReadAll(connection.Device, stream);
        Write(connection.Device, stream, [17, 32, 223, 0, (byte)filter, (byte)hpFilter, 0, 0]);
        Thread.Sleep(250);
        var after = ReadAll(connection.Device, stream);
        if (after.Filter != filter || after.HpFilter != hpFilter)
            throw new InvalidOperationException($"Filter readback mismatch. Expected DAC={filter}, HP={hpFilter}; received DAC={after.Filter}, HP={after.HpFilter}.");
        return after;
    }

    public Dc07State SetAudio(int spdif, int balance, int gain)
    {
        if (spdif is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(spdif));
        if (balance is < 0 or > 20) throw new ArgumentOutOfRangeException(nameof(balance));
        if (gain is < 0 or > 2) throw new ArgumentOutOfRangeException(nameof(gain));
        var connection = Open();
        using var stream = connection.Stream;
        _ = ReadAll(connection.Device, stream);
        return WriteAudio(connection.Device, stream, spdif, balance, gain);
    }

    private static Dc07State WriteAudio(HidDevice device, HidStream stream, int spdif, int balance, int gain)
    {
        Write(device, stream, [25, 48, 207, 0, (byte)spdif, (byte)balance, (byte)gain, 0]);
        Thread.Sleep(250);
        var after = ReadAll(device, stream);
        if (after.Spdif != spdif || after.Balance != balance || after.Gain != gain)
            throw new InvalidOperationException($"Audio readback mismatch. Expected S/PDIF={spdif}, balance={balance}, gain={gain}; received S/PDIF={after.Spdif}, balance={after.Balance}, gain={after.Gain}.");
        return after;
    }

    public Dc07State SetDisplay(int rotation, int hardwareKeys, int timeout)
    {
        if (rotation is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(rotation));
        if (hardwareKeys is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(hardwareKeys));
        if (timeout is < 0 or > 3) throw new ArgumentOutOfRangeException(nameof(timeout));
        var connection = Open();
        using var stream = connection.Stream;
        _ = ReadAll(connection.Device, stream);
        Write(connection.Device, stream, [25, 64, 191, 0, (byte)rotation, (byte)hardwareKeys, (byte)timeout, 0]);
        Thread.Sleep(250);
        var after = ReadAll(connection.Device, stream);
        if (after.Rotation != rotation || after.HardwareKeys != hardwareKeys || after.ScreenTimeout != timeout)
            throw new InvalidOperationException($"Display readback mismatch. Expected rotation={rotation}, keys={hardwareKeys}, timeout={timeout}; received rotation={after.Rotation}, keys={after.HardwareKeys}, timeout={after.ScreenTimeout}.");
        return after;
    }

    private static (HidDevice Device, HidStream Stream) Open()
    {
        var device = DeviceList.Local.GetHidDevices(Vid, Pid)
            .FirstOrDefault(d => d.DevicePath.Contains("&mi_02", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("DC07 Pro MI_02 HID interface not found. Check USB connection.");
        var stream = device.Open();
        stream.ReadTimeout = 500;
        stream.WriteTimeout = 1000;
        return (device, stream);
    }

    private static int QueryVolume(HidDevice device, HidStream stream)
    {
        var report = Query(device, stream, 66, [66, 17, 238, 0, 0, 0, 0, 0]);
        if (report.Length < 5 || report[4] > 100)
            throw new InvalidDataException("DC07 reported an invalid volume.");
        return report[4];
    }

    private static Dc07State ReadAll(HidDevice device, HidStream stream, bool readFirmware = true)
    {
        int volume = QueryVolume(device, stream);
        var filter = QueryFilter(device, stream);
        var audio = QueryAudio(device, stream);
        var display = QueryDisplay(device, stream);
        string? firmware = null;
        try
        {
            var fpga = readFirmware ? Query(device, stream, 88, [88, 241, 14, 0, 0, 0, 0, 0]) : [];
            if (fpga.Length >= 8)
            {
                int minor = fpga[5];
                int patch = ((fpga[6] >> 4) * 10) + (fpga[6] & 0x0F);
                firmware = $"{fpga[4]}.{minor}.{patch}";
            }
        }
        catch (TimeoutException) { /* Firmware query is optional; controls remain usable. */ }

        if (filter.Length < 6 || audio.Length < 7 || display.Length < 7)
            throw new InvalidDataException("DC07 response was shorter than expected.");
        return new Dc07State(volume, filter[4], filter[5],
            audio[4], audio[5], audio[6],
            display[4], display[5], display[6], firmware);
    }

    private static byte[] QueryFilter(HidDevice device, HidStream stream) =>
        Query(device, stream, 89, [89, 33, 222, 0, 0, 0, 0, 0]);

    private static byte[] QueryAudio(HidDevice device, HidStream stream) =>
        Query(device, stream, 96, [96, 49, 206, 0, 0, 0, 0, 0]);

    private static byte[] QueryDisplay(HidDevice device, HidStream stream) =>
        Query(device, stream, 97, [97, 65, 190, 0, 0, 0, 0, 0]);

    private static byte[] Query(HidDevice device, HidStream stream, byte command, byte[] packet)
    {
        Write(device, stream, packet);
        var until = DateTime.UtcNow.AddSeconds(2);
        var buffer = new byte[device.MaxInputReportLength];
        while (DateTime.UtcNow < until)
        {
            stream.ReadTimeout = 250;
            int count;
            try { count = stream.Read(buffer, 0, buffer.Length); }
            catch (TimeoutException) { continue; }
            if (count <= 0) continue;

            byte[] data = buffer.AsSpan(0, count).ToArray();
            if ((data.Length == 9 || data.Length == 33) && data[0] == 0)
                data = data[1..];

            byte responseCommand = data.Length == 32 && data.Length > 6
                ? data[6]
                : data.Length > 0 ? data[0] : (byte)0xFF;

            if (responseCommand == command || (data.Length > 0 && data[0] == command))
                return data;
        }
        throw new TimeoutException($"Timed out waiting for DC07 response to command {command}.");
    }

    private static void Write(HidDevice device, HidStream stream, byte[] packet)
    {
        if (packet.Length != 8) throw new ArgumentException("DC07 packet must be 8 bytes.");
        if (device.MaxOutputReportLength < 9) throw new InvalidOperationException("Unexpected HID output report length.");
        var report = new byte[device.MaxOutputReportLength];
        report[0] = 0;
        Buffer.BlockCopy(packet, 0, report, 1, 8);
        stream.Write(report);
    }
}


internal sealed class LowLevelKeyboardHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13, WM_KEYDOWN = 0x0100, WM_SYSKEYDOWN = 0x0104, VK_VOLUME_UP = 0xAF, VK_VOLUME_DOWN = 0xAE, VK_MENU = 0x12;
    private readonly HookProc _proc; private readonly IntPtr _hook; private readonly Func<bool,bool,bool> _handler;
    public LowLevelKeyboardHook(Func<bool,bool,bool> handler) { _handler=handler; _proc=Callback; _hook=SetWindowsHookEx(WH_KEYBOARD_LL,_proc,GetModuleHandle(null),0); if(_hook==IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()); }
    private IntPtr Callback(int code, IntPtr wParam, IntPtr lParam) { if(code>=0 && (wParam.ToInt32()==WM_KEYDOWN || wParam.ToInt32()==WM_SYSKEYDOWN)) { int vk=Marshal.ReadInt32(lParam); if(vk==VK_VOLUME_UP || vk==VK_VOLUME_DOWN) { bool alt=(GetKeyState(VK_MENU)&0x8000)!=0; if (_handler(vk==VK_VOLUME_UP,alt)) return new IntPtr(1); return CallNextHookEx(_hook,code,wParam,lParam); } } return CallNextHookEx(_hook,code,wParam,lParam); }
    public void Dispose(){ if(_hook!=IntPtr.Zero) UnhookWindowsHookEx(_hook); }
    private delegate IntPtr HookProc(int code,IntPtr wParam,IntPtr lParam);
    [DllImport("user32.dll",SetLastError=true)] private static extern IntPtr SetWindowsHookEx(int id,HookProc callback,IntPtr module,uint threadId);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook,int code,IntPtr wParam,IntPtr lParam);
    [DllImport("kernel32.dll",CharSet=CharSet.Auto)] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("user32.dll")] private static extern short GetKeyState(int key);
}


internal sealed class TrayMenuRenderer : Forms.ToolStripProfessionalRenderer
{
    private static readonly Drawing.Color Text = Drawing.Color.FromArgb(238, 243, 244);
    private static readonly Drawing.Color Muted = Drawing.Color.FromArgb(171, 185, 193);

    public TrayMenuRenderer() : base(new TrayColors()) { RoundedEdges = false; }

    protected override void OnRenderItemText(Forms.ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? Text : Muted;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderArrow(Forms.ToolStripArrowRenderEventArgs e)
    {
        e.ArrowColor = Text;
        base.OnRenderArrow(e);
    }

    private sealed class TrayColors : Forms.ProfessionalColorTable
    {
        private static readonly Drawing.Color Panel = Drawing.Color.FromArgb(25, 30, 35);
        private static readonly Drawing.Color Stroke = Drawing.Color.FromArgb(55, 67, 75);
        private static readonly Drawing.Color Hover = Drawing.Color.FromArgb(41, 54, 62);

        public override Drawing.Color ToolStripDropDownBackground => Panel;
        public override Drawing.Color ImageMarginGradientBegin => Panel;
        public override Drawing.Color ImageMarginGradientMiddle => Panel;
        public override Drawing.Color ImageMarginGradientEnd => Panel;
        public override Drawing.Color MenuBorder => Stroke;
        public override Drawing.Color MenuItemBorder => Hover;
        public override Drawing.Color MenuItemSelected => Hover;
        public override Drawing.Color MenuItemSelectedGradientBegin => Hover;
        public override Drawing.Color MenuItemSelectedGradientEnd => Hover;
        public override Drawing.Color MenuItemPressedGradientBegin => Hover;
        public override Drawing.Color MenuItemPressedGradientMiddle => Hover;
        public override Drawing.Color MenuItemPressedGradientEnd => Hover;
        public override Drawing.Color SeparatorDark => Stroke;
        public override Drawing.Color SeparatorLight => Stroke;
    }
}

internal sealed class VolumeOsdWindow : Window
{
    private readonly TextBlock _device = new() { FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(MediaColor.FromRgb(238, 243, 244)) };
    private readonly TextBlock _value = new() { FontSize = 34, FontWeight = FontWeights.Bold, Foreground = MediaBrushes.White };
    private readonly TextBlock _direction = new() { FontSize = 12, Foreground = new SolidColorBrush(MediaColor.FromRgb(145, 223, 208)), VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _fill = new() { Height = 7, CornerRadius = new CornerRadius(4), Background = new SolidColorBrush(MediaColor.FromRgb(145, 223, 208)), HorizontalAlignment = System.Windows.HorizontalAlignment.Left };
    private readonly DispatcherTimer _hide = new() { Interval = TimeSpan.FromMilliseconds(1250) };
    public VolumeOsdWindow()
    {
        Width = 310; Height = 126; WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = MediaBrushes.Transparent;
        ShowInTaskbar = false; Topmost = true; ShowActivated = false; ResizeMode = ResizeMode.NoResize;
        var panel = new Border { CornerRadius = new CornerRadius(18), BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(MediaColor.FromRgb(55, 67, 75)), Background = new SolidColorBrush(MediaColor.FromArgb(248, 25, 30, 35)), Padding = new Thickness(18) };
        var stack = new StackPanel();
        var head = new DockPanel(); DockPanel.SetDock(_direction, Dock.Right); head.Children.Add(_direction); head.Children.Add(new TextBlock { Text = "VOLUME", FontSize = 11, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(MediaColor.FromRgb(145, 223, 208)) });
        stack.Children.Add(head); stack.Children.Add(_device); stack.Children.Add(_value);
        var track = new Border { Height = 7, Background = new SolidColorBrush(MediaColor.FromRgb(55, 67, 75)), CornerRadius = new CornerRadius(4), Child = _fill, Margin = new Thickness(0, 5, 0, 0) }; stack.Children.Add(track); panel.Child = stack; Content = panel;
        _hide.Tick += (_, _) => { _hide.Stop(); Hide(); };
    }
    public void Show(string device, int value, int max, bool up)
    {
        _device.Text = device; _value.Text = $"{value} / {max}"; _direction.Text = up ? "+" : "−";
        _fill.Width = 270.0 * value / Math.Max(1, max);
        var area = SystemParameters.WorkArea; Left = area.Right - Width - 28; Top = area.Bottom - Height - 28;
        if (!IsVisible) Show(); _hide.Stop(); _hide.Start();
    }
}
