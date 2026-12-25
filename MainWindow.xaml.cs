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

    // Hardware gain last read from or written to the DC07, used to tell whether a gain pick raises it.
    private int _dc07Gain = -1;
    private int _pendingGain = -1;
    private int? _volumeFirst;
    // Sliders ignore presses until this time after the layout moves, so a click aimed at another
    // control can't land on a slider that just slid under the pointer (the "balance jumps to R10" bug).
    private DateTime _layoutSettleUntil = DateTime.MinValue;
    private static readonly TimeSpan LayoutSettle = TimeSpan.FromMilliseconds(450);

    private bool _shanlingUsbPresent;
    private ShanlingState? _shanlingState;
    private DateTime _shanlingStateAtUtc;
    private bool _shanlingActionRunning;

    private readonly MediaSessionWatcher _media = new();
    private readonly DispatcherTimer _progressTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _signalTimer = new() { Interval = TimeSpan.FromSeconds(10) };
    private readonly DispatcherTimer _signalSoonTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private bool _signalRunning;
    private SignalReport? _dc07Signal, _shanlingSignal;
    // After an exclusive-mode probe finds a DAC free, it is not probed again for the same track,
    // so a DAC that is not the one playing is not opened over and over.
    private string? _dc07FreeProbeKey, _shanlingFreeProbeKey;
    // The exclusive probe waits until a track has been playing for a few seconds: right after a
    // track change an exclusive-mode player may be reopening the DAC (for a new sample rate), and
    // a probe at that moment could take the DAC first and make the player fail with "in use".
    private string _probeMediaKey = "";
    private DateTime _probeMediaSinceUtc;
    private static readonly TimeSpan ProbeSettle = TimeSpan.FromSeconds(3);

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
        AlwaysShowTrayCheck.Checked += (_, _) => SaveSettingsFromUi();
        AlwaysShowTrayCheck.Unchecked += (_, _) => SaveSettingsFromUi();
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
            if (!_updatingUi && _pendingGain >= 0) UpdateGainPrompt();
            UpdateMuteIcons();
            UpdateTrayText();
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
        GainCombo.SelectionChanged += (_, _) => OnGainPicked();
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
            UpdateTrayText();
            if (!_updatingUi && _shanlingConnected && !_shanlingLineOut)
            {
                _shanlingVolumeRevision++;
                if (!_shanlingApplyTimer.IsEnabled) _shanlingApplyTimer.Start();
            }
        };
        ShanlingModeChoice.SelectionChanged += (_, _) =>
        {
            if (_updatingUi || ShanlingModeChoice.SelectedItem is not ListBoxItem { Tag: string tag }) return;
            _ = RunShanlingActionAsync(ip => ShanlingClient.SetPlayMode(ip, int.Parse(tag)), "Play mode changed");
        };
        foreach (var slider in new[] { VolumeSlider, BalanceSlider, ShanlingVolumeSlider })
            slider.PreviewMouseLeftButtonDown += GuardSliderPress;
        VolumeSlider.PreviewMouseWheel += VolumeSlider_MouseWheel;
        ShanlingVolumeSlider.PreviewMouseWheel += VolumeSlider_MouseWheel;
        AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, e) =>
        {
            if (e.VerticalChange != 0 || e.ExtentHeightChange != 0 || e.ViewportHeightChange != 0) MarkLayoutShift();
        }));
        AddHandler(Expander.ExpandedEvent, new RoutedEventHandler((_, _) => MarkLayoutShift()));
        AddHandler(Expander.CollapsedEvent, new RoutedEventHandler((_, _) => MarkLayoutShift()));
        AddHandler(System.Windows.Controls.Primitives.Selector.SelectionChangedEvent, new SelectionChangedEventHandler((_, e) =>
        {
            if (e.OriginalSource is System.Windows.Controls.TabControl) MarkLayoutShift();
        }));
        _media.Changed += () => Dispatcher.InvokeAsync(() =>
        {
            if (_closing) return;
            UpdateSongProgress();
            _signalSoonTimer.Stop();
            _signalSoonTimer.Start();
        });
        _progressTimer.Tick += (_, _) => UpdateSongProgress();
        _signalTimer.Tick += async (_, _) => await RefreshSignalAsync();
        _signalSoonTimer.Tick += async (_, _) =>
        {
            _signalSoonTimer.Stop();
            _signalSoonTimer.Interval = TimeSpan.FromMilliseconds(600);
            await RefreshSignalAsync();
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
            UpdateTrayVisibility();
            UpdateTrayText();
            _deviceDetectTimer.Start();
            await _media.StartAsync();
            await DetectDevicesAsync(forceProbe: true);
            _signalTimer.Start();
            await RefreshSignalAsync();
            UpdateSongProgress();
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
            _progressTimer.Stop();
            _signalTimer.Stop();
            _signalSoonTimer.Stop();
            _media.Dispose();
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
            _signalSoonTimer.Stop();
            _signalSoonTimer.Start();
        }
        return IntPtr.Zero;
    }

    private Task DetectDevicesAsync(bool forceProbe = false) =>
        Task.WhenAll(DetectDc07Async(), DetectShanlingAsync(forceProbe));

    private void InitializeTrayIcon()
    {
        var menu = new Forms.ContextMenuStrip { Renderer = new TrayMenuRenderer() };
        menu.Items.Add("Open DAC Control Center", null, (_, _) => RestoreFromTray());
        AddTrayVolume(menu, "iBasso DC07 Pro", VolumeSlider, () => _ = ToggleDc07MuteAsync(), () => IsDc07Muted);
        AddTrayVolume(menu, "Shanling M1 Plus", ShanlingVolumeSlider, () => _ = ToggleShanlingMuteAsync(), () => _shanlingState?.Muted == true);
        var profiles = new Forms.ToolStripMenuItem("Headphone profile");
        menu.Opening += (_, _) =>
        {
            profiles.DropDownItems.Clear();
            var saved = _settings.Dc07Profiles ?? [];
            profiles.Enabled = _dc07Present && saved.Length > 0;
            var current = CurrentMatchingProfile();
            foreach (var profile in saved)
            {
                var item = new Forms.ToolStripMenuItem(profile.Name) { Checked = profile == current };
                item.Click += async (_, _) => await ApplyProfileAsync(profile);
                profiles.DropDownItems.Add(item);
            }
            if (saved.Length > 1)
            {
                profiles.DropDownItems.Add(new Forms.ToolStripSeparator());
                profiles.DropDownItems.Add("Next profile", null, async (_, _) => await ApplyNextProfileAsync());
            }
        };
        menu.Items.Add(profiles);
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
        // Windows does not pass mouse-wheel events to tray icons, so scroll-to-change-volume from the
        // Omarchy bar has no tray equivalent; middle-click to mute does work.
        _trayIcon.MouseUp += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Middle) _ = ToggleMuteForTargetAsync();
        };
        _trayIcon.Visible = false;
    }

    private static void AddTrayVolume(Forms.ContextMenuStrip menu, string name, Slider slider, Action toggleMute, Func<bool> isMuted)
    {
        var item = new Forms.ToolStripMenuItem();
        item.DropDownItems.Add("Volume up", null, (_, _) => AdjustVolume(slider, 1));
        item.DropDownItems.Add("Volume down", null, (_, _) => AdjustVolume(slider, -1));
        var mute = new Forms.ToolStripMenuItem("Mute", null, (_, _) => toggleMute());
        item.DropDownItems.Add(mute);
        menu.Opening += (_, _) =>
        {
            mute.Text = isMuted() ? "Unmute" : "Mute";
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
            string signal = $"DC07 signal: {DescribeSignal(_dc07Signal)}\nM1 Plus signal: {DescribeSignal(_shanlingSignal)}";
            System.Windows.Clipboard.SetText($"DAC Control Center {version}\nDC07 Pro: {ConnectionText.Text}; {FirmwareText.Text}\nM1 Plus: {sh}\n{signal}\nLast app status: {StatusText.Text}");
        }
        catch (ExternalException) { StatusText.Text = "Clipboard unavailable. Try again."; }
    }

    private void LoadSettingsIntoUi()
    {
        RunAtStartupCheck.IsChecked = _settings.RunAtStartup;
        MinimizeToTrayCheck.IsChecked = _settings.MinimizeToTray;
        ShowOnDeviceCheck.IsChecked = _settings.ShowOnDeviceDetected;
        AlwaysShowTrayCheck.IsChecked = _settings.AlwaysShowTrayIcon ?? true;
        ThemeChoice.SelectedItem = ThemeChoice.Items.OfType<ListBoxItem>()
            .FirstOrDefault(item => (string)item.Tag == ThemeManager.Mode) ?? ThemeChoice.Items[0];
        // 9.7.4 shipped 192.168.1.16 as the default; keep it for upgrades with no saved address.
        ShanlingIpText.Text = _settings.ShanlingHost ?? "192.168.1.16";
        VolumeSlider.Maximum = _settings.Dc07VolumeLimit is >= 1 and <= 100 ? _settings.Dc07VolumeLimit.Value : 100;
        ProfileList.ItemsSource = _settings.Dc07Profiles ?? [];
        _loadingSettings = false;
        UpdateStartupRegistration(_settings.RunAtStartup);
        UpdateTrayVisibility();
    }

    private void SaveSettingsFromUi()
    {
        if (_loadingSettings) return;
        _settings = _settings with
        {
            RunAtStartup = RunAtStartupCheck.IsChecked == true,
            MinimizeToTray = MinimizeToTrayCheck.IsChecked == true,
            ShowOnDeviceDetected = ShowOnDeviceCheck.IsChecked == true,
            AlwaysShowTrayIcon = AlwaysShowTrayCheck.IsChecked == true
        };
        SaveSettings();
        UpdateStartupRegistration(_settings.RunAtStartup);
        UpdateTrayVisibility();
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
        UpdateTrayVisibility();
        WindowState = WindowState.Normal;
    }

    private void RestoreFromTray()
    {
        Show();
        UpdateTrayVisibility();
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
            GainCombo.SelectedIndex, (int)BalanceSlider.Value, limit,
            // While muted the slider reads 0; save the volume that unmute would restore instead.
            Volume: Math.Min(IsDc07Muted ? _settings.Dc07MutedVolume ?? 0 : (int)VolumeSlider.Value, limit ?? 100), Spdif: SpdifCheck.IsChecked == true ? 1 : 0);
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
        if (ProfileList.SelectedItem is HeadphoneProfile profile) await ApplyProfileAsync(profile);
    }

    private async Task ApplyProfileAsync(HeadphoneProfile profile)
    {
        if (!_dc07Present || _applyingProfile) return;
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
            _settings = _settings with
            {
                Dc07Balance = profile.Balance,
                Dc07VolumeLimit = profile.VolumeLimit,
                Dc07MutedVolume = state.Volume > 0 ? null : _settings.Dc07MutedVolume
            };
            HideGainPrompt();
            ProfileList.SelectedItem = profile;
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
        // The balance chosen with the slider or a profile, never a stale copy: gain and S/PDIF
        // share the DAC packet with balance, so every change here rewrites the balance too.
        int balance = _settings.Dc07Balance is >= 0 and <= 20 ? _settings.Dc07Balance.Value : (int)BalanceSlider.Value;
        int spdif = SpdifCheck.IsChecked == true ? 1 : 0;
        int rotation = RotationCheck.IsChecked == true ? 1 : 0;
        int keys = HardwareKeysCheck.IsChecked == true ? 1 : 0;
        int timeout = TimeoutCombo.SelectedIndex is >= 0 and <= 3 ? TimeoutCombo.SelectedIndex : 0;
        int? volumeFirst = _volumeFirst;
        _volumeFirst = null;
        try
        {
            StatusText.Text = "Applying DC07 changes…";
            var state = await Task.Run(() => _controller.ApplySettings(filter, hp, spdif, balance, gain, rotation, keys, timeout, volumeFirst));
            _dc07Gain = state.Gain;
            if (_closing || !_dc07Present || revision != _dc07SettingsRevision) return;
            ShowState(state, includeVolume: volumeFirst is not null);
            StatusText.Text = volumeFirst is int lowered
                ? $"Volume lowered to {lowered}, then gain raised · readback verified"
                : "DC07 settings synchronized · readback verified";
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
            UpdateShanlingPlayer(state);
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
            if (usbPresent != _shanlingUsbPresent)
            {
                _shanlingUsbPresent = usbPresent;
                _signalSoonTimer.Stop();
                _signalSoonTimer.Start();
            }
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
            UpdateShanlingPlayer(state);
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
        _shanlingState = null;
        ShanlingPlayerCard.Visibility = Visibility.Collapsed;
        UpdateMuteIcons();
        UpdateSongProgress();
        UpdateTrayText();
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
                _signalSoonTimer.Stop();
                _signalSoonTimer.Start();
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
                HideGainPrompt();
                _signalSoonTimer.Stop();
                _signalSoonTimer.Start();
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
                    int? savedBalance = _settings.Dc07Balance;
                    var (volume, limited, balanceRestored) = await Task.Run(() => _controller.ReadVolume(volumeLimit, savedBalance));
                    if (limited && !_closing) StatusText.Text = $"DC07 Pro volume lowered to the app limit of {volumeLimit}";
                    else if (balanceRestored && !_closing && savedBalance is int restoredTo)
                        StatusText.Text = $"The DC07 Pro lost its balance; restored to {Dc07Controller.BalanceName(restoredTo)}";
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
        ShanlingVolumeValue.Text = state.LineOut ? "Fixed"
            : $"{(int)ShanlingVolumeSlider.Value} / {(int)ShanlingVolumeSlider.Maximum}{(state.Muted ? " · muted" : "")}";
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
        _dc07Gain = GainCombo.SelectedIndex;
        RotationCheck.IsChecked = state.Rotation == 1;
        HardwareKeysCheck.IsChecked = state.HardwareKeys == 1;
        TimeoutCombo.SelectedIndex = state.ScreenTimeout is >= 0 and <= 3 ? state.ScreenTimeout : 0;
        _updatingUi = false;
        UpdateMuteIcons();
        UpdateTrayText();
    }

    private void MinimizeWindow_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeWindow_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseWindow_Click(object sender, RoutedEventArgs e) => Close();

    // ---- Layout settle guard -------------------------------------------------------------

    private void MarkLayoutShift() => _layoutSettleUntil = DateTime.UtcNow + LayoutSettle;

    private void GuardSliderPress(object sender, MouseButtonEventArgs e)
    {
        if (DateTime.UtcNow < _layoutSettleUntil) e.Handled = true;
    }

    private void VolumeSlider_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not Slider { IsEnabled: true } slider) return;
        int step = Keyboard.Modifiers.HasFlag(ModifierKeys.Control) ? 5 : 1;
        AdjustVolume(slider, e.Delta > 0 ? step : -step);
        e.Handled = true;
    }

    // ---- Safer gain changes --------------------------------------------------------------

    private const int GainStepVolume = 10;

    private int GainSafeVolume(int level)
    {
        int steps = Math.Max(0, level - Math.Max(0, _dc07Gain));
        return Math.Clamp((int)VolumeSlider.Value - steps * GainStepVolume, 0, (int)VolumeSlider.Maximum);
    }

    // Raising the gain asks first when the volume is above 0: a higher gain at the same volume is a
    // jump in loudness. Lowering it, or picking the current level, goes straight through.
    private void OnGainPicked()
    {
        if (!_loadedState || _updatingUi) return;
        int next = GainCombo.SelectedIndex;
        if (next < 0) return;
        if (_dc07Gain >= 0 && next > _dc07Gain && VolumeSlider.Value > 0)
        {
            _updatingUi = true;
            try { GainCombo.SelectedIndex = _dc07Gain; }
            finally { _updatingUi = false; }
            _pendingGain = next;
            UpdateGainPrompt();
            GainPrompt.Visibility = Visibility.Visible;
            GainLowerButton.Focus();
            return;
        }
        HideGainPrompt();
        ScheduleDc07Apply();
    }

    private static readonly string[] GainNames = ["Low", "Mid", "High"];

    private void UpdateGainPrompt()
    {
        if (_pendingGain < 0) return;
        int safe = GainSafeVolume(_pendingGain);
        GainPromptText.Text = $"{GainNames[_pendingGain]} gain is louder at the same volume. Turn the volume down to {safe} first?";
        GainLowerButton.Content = $"Lower to {safe}";
    }

    private void HideGainPrompt()
    {
        _pendingGain = -1;
        GainPrompt.Visibility = Visibility.Collapsed;
    }

    private void GainLower_Click(object sender, RoutedEventArgs e) => ConfirmGain(lowerFirst: true);
    private void GainKeep_Click(object sender, RoutedEventArgs e) => ConfirmGain(lowerFirst: false);
    private void GainCancel_Click(object sender, RoutedEventArgs e) => HideGainPrompt();

    private void ConfirmGain(bool lowerFirst)
    {
        int next = _pendingGain;
        HideGainPrompt();
        if (next < 0 || !_dc07Present || !_loadedState) return;
        int safe = GainSafeVolume(next);
        _dc07VolumeTimer.Stop();
        _updatingUi = true;
        try
        {
            GainCombo.SelectedIndex = next;
            if (lowerFirst)
            {
                VolumeSlider.Value = safe;
                VolumeValue.Text = FormatDc07Volume(safe);
            }
        }
        finally { _updatingUi = false; }
        // The volume is written and verified before the gain, in the same DAC transaction.
        if (lowerFirst) _volumeFirst = safe;
        ScheduleDc07Apply();
    }

    // ---- Profiles ------------------------------------------------------------------------

    private HeadphoneProfile? CurrentMatchingProfile()
    {
        if (!_loadedState) return null;
        return (_settings.Dc07Profiles ?? []).FirstOrDefault(p =>
            p.Filter == FilterCombo.SelectedIndex && p.HpFilter == (HpFilterCheck.IsChecked == true) &&
            p.Gain == GainCombo.SelectedIndex && p.Balance == (int)BalanceSlider.Value &&
            (p.Spdif is null || p.Spdif == (SpdifCheck.IsChecked == true ? 1 : 0)) &&
            (p.VolumeLimit ?? 100) == (int)VolumeSlider.Maximum);
    }

    /// <summary>Apply the profile after the current one (or the first), like profile-control.sh next.</summary>
    private async Task ApplyNextProfileAsync()
    {
        var profiles = _settings.Dc07Profiles ?? [];
        if (profiles.Length == 0) return;
        var current = CurrentMatchingProfile();
        int index = current is null ? 0 : (Array.IndexOf(profiles, current) + 1) % profiles.Length;
        await ApplyProfileAsync(profiles[index]);
    }

    // ---- Mute ----------------------------------------------------------------------------

    private bool IsDc07Muted => _dc07Present && (int)VolumeSlider.Value == 0 && _settings.Dc07MutedVolume is not null;

    private async void Dc07Mute_Click(object sender, RoutedEventArgs e) => await ToggleDc07MuteAsync();

    private async void ShanlingMute_Click(object sender, RoutedEventArgs e) => await ToggleShanlingMuteAsync();

    /// <summary>
    /// The DC07 Pro has no hardware mute: mute remembers the volume and sets 0; unmute eases the
    /// remembered volume back in over about 0.4 s.
    /// </summary>
    private async Task ToggleDc07MuteAsync()
    {
        if (!_dc07Present || !_loadedState || _applyingProfile) return;
        _dc07VolumeTimer.Stop();
        await _dc07IoLock.WaitAsync();
        try
        {
            int? saved = _settings.Dc07MutedVolume;
            int? limit = CurrentVolumeLimit();
            var (muted, volume, remember) = await Task.Run(() => _controller.ToggleMute(saved, limit));
            if (_closing || !_dc07Present) return;
            _settings = _settings with { Dc07MutedVolume = muted ? remember : null };
            QueueSettingsSave();
            _updatingUi = true;
            try
            {
                VolumeSlider.Value = volume;
                VolumeValue.Text = FormatDc07Volume(volume);
            }
            finally { _updatingUi = false; }
            UpdateMuteIcons();
            UpdateTrayText();
            StatusText.Text = muted ? "DC07 Pro muted" : $"DC07 Pro unmuted · volume {volume}";
            if (!IsVisible) _volumeOsd.Show("iBasso DC07 Pro", volume, (int)VolumeSlider.Maximum, !muted);
        }
        catch (Exception ex) { StatusText.Text = $"DC07 mute failed: {ex.Message}"; }
        finally { _dc07IoLock.Release(); }
    }

    private Task ToggleShanlingMuteAsync()
    {
        if (!_shanlingConnected || _shanlingLineOut || _shanlingState is null) return Task.CompletedTask;
        bool mute = !_shanlingState.Muted;
        return RunShanlingActionAsync(ip => ShanlingClient.SetMute(ip, mute), mute ? "Muted" : "Unmuted");
    }

    /// <summary>Middle-click on the tray icon: mute the device the volume keys control.</summary>
    private Task ToggleMuteForTargetAsync()
    {
        bool dc = _dc07Present && VolumeSlider.IsEnabled;
        bool sh = _shanlingConnected && !_shanlingLineOut;
        switch (_settings.VolumeKeyTarget)
        {
            case "dc07": sh = false; break;
            case "shanling": dc = false; break;
        }
        // With both connected and "Automatic", the DC07 Pro is muted.
        if (dc) return ToggleDc07MuteAsync();
        if (sh) return ToggleShanlingMuteAsync();
        return Task.CompletedTask;
    }

    private void UpdateMuteIcons()
    {
        bool dcMuted = IsDc07Muted;
        Dc07MuteIcon.Text = dcMuted ? "" : "";
        Dc07MuteButton.ToolTip = dcMuted ? "Unmute (the volume eases back in)" : "Mute";
        bool shMuted = _shanlingState?.Muted == true;
        ShanlingMuteIcon.Text = shMuted ? "" : "";
        ShanlingMuteButton.ToolTip = shMuted ? "Unmute" : "Mute";
        ShanlingMuteButton.IsEnabled = _shanlingConnected && !_shanlingLineOut;
    }

    // ---- M1 Plus player: play mode and favorite -----------------------------------------

    private async void ShanlingFavorite_Click(object sender, RoutedEventArgs e) =>
        await RunShanlingActionAsync(ShanlingClient.ToggleFavorite, "Favorite updated");

    private async Task RunShanlingActionAsync(Func<string, ShanlingState> action, string done)
    {
        if (_shanlingActionRunning || !_shanlingConnected || _shanlingHost is not string ip) return;
        _shanlingActionRunning = true;
        try
        {
            var state = await Task.Run(() => action(ip));
            if (_closing || _shanlingHost != ip) return;
            _updatingUi = true;
            try { ShowShanlingState(state); }
            finally { _updatingUi = false; }
            UpdateShanlingPlayer(state);
            ShanlingStatusText.Text = $"Connected · {done}";
        }
        catch (Exception ex) { SetShanlingDisconnected($"SyncLink command failed · {ex.Message}", keepHost: true); }
        finally { _shanlingActionRunning = false; }
    }

    private void UpdateShanlingPlayer(ShanlingState state)
    {
        _shanlingState = state;
        _shanlingStateAtUtc = DateTime.UtcNow;
        bool hasTrack = state.Title.Length > 0 || state.Duration > 0;
        ShanlingPlayerCard.Visibility = hasTrack ? Visibility.Visible : Visibility.Collapsed;
        ShanlingTrackText.Text = state.Artist.Length > 0 ? $"{state.Title} · {state.Artist}" : state.Title;
        ShanlingFavoriteIcon.Text = state.Favorite == 1 ? "" : "";
        ShanlingFavoriteButton.ToolTip = state.Favorite == 1 ? "Remove from favorites" : "Add to favorites";
        _updatingUi = true;
        try
        {
            ShanlingModeChoice.SelectedItem = ShanlingModeChoice.Items.OfType<ListBoxItem>()
                .FirstOrDefault(item => (string)item.Tag == state.PlayMode.ToString());
        }
        finally { _updatingUi = false; }
        UpdateMuteIcons();
        UpdateSongProgress();
        UpdateTrayText();
    }

    // ---- Song progress -------------------------------------------------------------------

    /// <summary>
    /// A thin line on top of the status bar, and the taskbar button's progress, show how far the
    /// song has played: the M1 Plus's own track while its player is playing, otherwise whatever
    /// player is reporting to the Windows media session.
    /// </summary>
    private void UpdateSongProgress()
    {
        double? fraction = null;
        if (_shanlingConnected && _shanlingState is { Playing: true } m1)
        {
            double elapsed = (DateTime.UtcNow - _shanlingStateAtUtc).TotalSeconds;
            fraction = Math.Clamp((m1.Position + elapsed) / m1.Duration, 0, 1);
        }
        else if (_media.Read() is { Playing: true } media && media.Duration > TimeSpan.Zero)
        {
            fraction = media.Fraction;
        }

        if (fraction is double value)
        {
            SongProgressScale.ScaleX = value;
            SongProgressTrack.Visibility = Visibility.Visible;
            TaskbarItemInfo ??= new System.Windows.Shell.TaskbarItemInfo();
            TaskbarItemInfo.ProgressState = System.Windows.Shell.TaskbarItemProgressState.Normal;
            TaskbarItemInfo.ProgressValue = value;
            if (!_progressTimer.IsEnabled) _progressTimer.Start();
        }
        else
        {
            SongProgressTrack.Visibility = Visibility.Collapsed;
            if (TaskbarItemInfo is not null) TaskbarItemInfo.ProgressState = System.Windows.Shell.TaskbarItemProgressState.None;
            _progressTimer.Stop();
        }
    }

    // ---- Signal check --------------------------------------------------------------------

    private async Task RefreshSignalAsync()
    {
        if (_signalRunning || _closing) return;
        _signalRunning = true;
        try
        {
            var media = _media.Read();
            bool playing = media?.Playing == true;
            string mediaKey = media is null ? "" : $"{media.AppId}|{media.Title}|{media.Artist}|{media.Playing}";
            bool checkDc = _dc07Present, checkSh = _shanlingUsbPresent;
            if (mediaKey != _probeMediaKey)
            {
                _probeMediaKey = mediaKey;
                _probeMediaSinceUtc = DateTime.UtcNow;
            }
            var settleLeft = _probeMediaSinceUtc + ProbeSettle - DateTime.UtcNow;
            bool settled = settleLeft <= TimeSpan.Zero;
            bool probeDc = playing && settled && _dc07FreeProbeKey != mediaKey;
            bool probeSh = playing && settled && _shanlingFreeProbeKey != mediaKey;
            if (playing && !settled)
            {
                // Check again once the track has settled, rather than waiting for the 10 s timer.
                _signalSoonTimer.Stop();
                _signalSoonTimer.Interval = settleLeft + TimeSpan.FromMilliseconds(100);
                _signalSoonTimer.Start();
            }

            var (dc, sh) = await Task.Run(() => (
                checkDc ? SignalPath.Check("VID_2FC6&PID_F0B7", ["DC07"], probeDc) : null,
                checkSh ? SignalPath.Check("VID_20B1&PID_301F", ["M1 Plus", "Shanling"], probeSh) : null));
            if (_closing) return;

            // A probe that found the DAC free is not repeated for the same track.
            if (probeDc && dc?.Mode == SignalMode.Idle) _dc07FreeProbeKey = mediaKey;
            if (dc?.Mode is SignalMode.Exclusive or SignalMode.Shared) _dc07FreeProbeKey = null;
            if (probeSh && sh?.Mode == SignalMode.Idle) _shanlingFreeProbeKey = mediaKey;
            if (sh?.Mode is SignalMode.Exclusive or SignalMode.Shared) _shanlingFreeProbeKey = null;

            _dc07Signal = _dc07Present ? dc : null;
            _shanlingSignal = _shanlingUsbPresent ? sh : null;
            ShowSignal(_dc07Signal, Dc07SignalCard, Dc07SignalHeadline, Dc07SignalNotes, Dc07SignalFormat);
            ShowSignal(_shanlingSignal, ShanlingSignalCard, ShanlingSignalHeadline, ShanlingSignalNotes, ShanlingSignalFormat);
            UpdateTrayText();
        }
        catch (Exception ex) { StatusText.Text = $"Signal check failed: {ex.Message}"; }
        finally { _signalRunning = false; }
    }

    private static void ShowSignal(SignalReport? report, Border card, TextBlock headline, TextBlock notes, TextBlock format)
    {
        if (report is null)
        {
            card.Visibility = Visibility.Collapsed;
            return;
        }
        card.Visibility = Visibility.Visible;
        headline.Text = report.Mode switch
        {
            SignalMode.Exclusive => "✓ " + report.Headline,
            SignalMode.Shared => "⚠ " + report.Headline,
            _ => report.Headline
        };
        headline.SetResourceReference(TextBlock.ForegroundProperty, report.Mode == SignalMode.Exclusive ? "Accent" : "Text");
        format.Text = report.Format ?? "";
        notes.Text = string.Join("\n", report.Notes);
        notes.Visibility = report.Notes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string DescribeSignal(SignalReport? report) => report is null
        ? "—"
        : $"{report.Headline}{(report.Format is null ? "" : $" · {report.Format}")}{(report.Notes.Count > 0 ? " · " + string.Join(" ", report.Notes) : "")}";

    // ---- Tray ----------------------------------------------------------------------------

    private void UpdateTrayVisibility() =>
        _trayIcon.Visible = (_settings.AlwaysShowTrayIcon ?? true) || !IsVisible;

    /// <summary>
    /// The tray icon's tooltip is the Windows stand-in for the Omarchy bar label: format and volume
    /// for each connected DAC, e.g. "DC07 Pro · 48 kHz · 24-bit · 45%".
    /// </summary>
    private void UpdateTrayText()
    {
        var lines = new List<string>();
        if (_dc07Present && _loadedState)
        {
            string volume = IsDc07Muted ? "muted" : $"{(int)VolumeSlider.Value}%";
            lines.Add(JoinLabel("DC07 Pro", _dc07Signal?.Label, volume));
        }
        if (_shanlingConnected)
        {
            string volume = _shanlingLineOut ? "Line Out"
                : _shanlingState?.Muted == true ? "muted"
                : $"{(int)ShanlingVolumeSlider.Value}/{(int)ShanlingVolumeSlider.Maximum}";
            lines.Add(JoinLabel("M1 Plus", _shanlingSignal?.Label, volume));
        }
        string text = lines.Count == 0 ? "DAC Control Center" : string.Join("\n", lines);
        // NotifyIcon.Text is limited to 127 characters.
        _trayIcon.Text = text.Length > 127 ? text[..126] + "…" : text;
    }

    private static string JoinLabel(params string?[] parts) =>
        string.Join(" · ", parts.Where(p => !string.IsNullOrEmpty(p)));

    // ---- Uninstall -----------------------------------------------------------------------

    private void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        string uninstaller = IOPath.Combine(AppContext.BaseDirectory, "unins000.exe");
        try
        {
            if (File.Exists(uninstaller))
            {
                // The uninstaller waits for this app to close (it checks the single-instance mutex).
                Process.Start(new ProcessStartInfo(uninstaller) { UseShellExecute = true });
                _allowClose = true;
                Close();
            }
            else
            {
                // Running from source or a copied folder: open Windows' installed apps page instead.
                Process.Start(new ProcessStartInfo("ms-settings:appsfeatures") { UseShellExecute = true });
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            StatusText.Text = $"Could not start the uninstaller: {ex.Message}";
        }
    }

    private void SetConnected(bool connected)
    {
        Dc07Controls.IsEnabled = connected && !_applyingProfile;
        if (!connected) FirmwareText.Text = "FPGA —";
        // Resource reference (not a copied brush) so the dot recolours when the theme changes.
        ConnectionDot.SetResourceReference(Shape.FillProperty, connected ? "Accent" : "Muted");
        ConnectionText.Text = connected ? "Connected" : "Disconnected";
    }

}
