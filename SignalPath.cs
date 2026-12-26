using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace DC07Pro.Wpf;

internal enum SignalMode { NotFound, Idle, Shared, Exclusive, InUse }

/// <summary>
/// What Windows does to the sound on its way to one DAC.
/// <para>Format is the format Windows runs the DAC at in shared mode (Sound settings, Advanced,
/// Default Format). It is null in exclusive mode, where the player picks the format and Windows
/// does not tell other apps what it is.</para>
/// </summary>
internal sealed record SignalReport(SignalMode Mode, string? Format, string Headline, IReadOnlyList<string> Notes)
{
    /// <summary>Apps playing through the shared-mode mixer.</summary>
    public IReadOnlyList<string> Apps { get; init; } = [];

    /// <summary>Why the bits change, in a few words for under the mixer node, e.g. "Mixing".</summary>
    public string? Issue { get; init; }

    /// <summary>True when the sound is certainly changed: mixed, scaled or processed.</summary>
    public bool Altered { get; init; }

    /// <summary>The shared-mode device rate, used to pace the animation; null in exclusive mode.</summary>
    public int? SampleRate { get; init; }

    /// <summary>The verdict pill: "✓ Bit-perfect", "! Mixed", "! Altered", "Shared", "Idle".</summary>
    public string Verdict => Mode switch
    {
        SignalMode.Exclusive => "✓ Bit-perfect",
        SignalMode.Shared when Apps.Count > 1 => "! Mixed",
        SignalMode.Shared when Altered => "! Altered",
        SignalMode.Shared => "Shared",
        SignalMode.Idle => "Idle",
        _ => ""
    };

    /// <summary>Short text for the tray tooltip, e.g. "48 kHz · 24-bit" or "Exclusive".</summary>
    public string Label => Mode switch
    {
        SignalMode.Exclusive => "Exclusive",
        SignalMode.Shared or SignalMode.Idle when Format is not null => Format,
        _ => ""
    };

    public bool HasWarning => Notes.Count > 0 && Mode == SignalMode.Shared;
}

/// <summary>
/// The Windows counterpart of the Omarchy signal check. On Linux that looks at PipeWire and ALSA;
/// on Windows the questions are: is a player using the DAC in WASAPI exclusive mode (Windows'
/// mixer bypassed, bit-perfect), or is sound going through the shared-mode mixer, which converts
/// everything to the device's default format, mixes apps together and applies Windows volume?
/// </summary>
internal static class SignalPath
{
    // PKEY_AudioEngine_DeviceFormat: the WAVEFORMATEX Windows uses for the device in shared mode.
    private static readonly PropertyKey DeviceFormatKey = new(new Guid("f19f064d-082c-4e27-bc73-6882a1bb8e4c"), 0);
    // The endpoint's parent device path, e.g. "{1}.USB\VID_2FC6&PID_F0B7&MI_00\...".
    private static readonly PropertyKey ParentDeviceKey = new(new Guid("b3f8fa53-0004-438e-9003-51a46e139bfc"), 2);
    // PKEY_AudioEndpoint_Disable_SysFx: 1 when "Audio enhancements" are off.
    private static readonly PropertyKey DisableSysFxKey = new(new Guid("1da5d803-d492-4edd-8c23-e0c0ffee7f0e"), 5);

    private const int AudclntEDeviceInUse = unchecked((int)0x8889000A);

    /// <param name="usbId">"VID_xxxx&amp;PID_xxxx" of the DAC.</param>
    /// <param name="nameHints">Fallback text to look for in the Windows device name.</param>
    /// <param name="mayProbeExclusive">
    /// When nothing plays in shared mode but something is playing somewhere, the check briefly asks
    /// Windows for exclusive access (without starting a stream): if another player already holds the
    /// DAC exclusively, Windows says so. The caller allows this only while media is playing, so an
    /// idle DAC is never opened.
    /// </param>
    public static SignalReport Check(string usbId, string[] nameHints, bool mayProbeExclusive)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var device = FindEndpoint(enumerator, usbId, nameHints);
            if (device is null)
                return new(SignalMode.NotFound, null, "Not set up as a Windows sound output", []);
            using (device)
                return Inspect(device, mayProbeExclusive);
        }
        catch (COMException ex)
        {
            return new(SignalMode.NotFound, null, "Signal check unavailable", [ex.Message]);
        }
    }

    private static MMDevice? FindEndpoint(MMDeviceEnumerator enumerator, string usbId, string[] nameHints)
    {
        MMDevice? byName = null;
        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            string parent = ReadString(device, ParentDeviceKey);
            if (parent.Contains(usbId, StringComparison.OrdinalIgnoreCase))
            {
                byName?.Dispose();
                return device;
            }
            string name = SafeName(device);
            if (byName is null && nameHints.Any(h => name.Contains(h, StringComparison.OrdinalIgnoreCase)))
                byName = device;
            else
                device.Dispose();
        }
        return byName;
    }

    private static SignalReport Inspect(MMDevice device, bool mayProbeExclusive)
    {
        var notes = new List<string>();
        byte[]? formatBlob = ReadDeviceFormatBlob(device);
        var deviceFormat = ToWaveFormat(formatBlob);
        string? format = formatBlob is null ? null : FormatText(formatBlob);
        int? sampleRate = formatBlob is null ? null : BitConverter.ToInt32(formatBlob, 4);

        // Apps playing through the shared-mode mixer on this DAC.
        var players = new List<string>();
        var quietApps = new List<string>();
        var sessions = device.AudioSessionManager.Sessions;
        for (int i = 0; i < sessions.Count; i++)
        {
            using var session = sessions[i];
            if (session.State != AudioSessionState.AudioSessionStateActive) continue;
            string app = session.IsSystemSoundsSession ? "System sounds" : ProcessName(session.GetProcessID);
            if (!players.Contains(app)) players.Add(app);
            float appVolume = session.SimpleAudioVolume.Volume;
            if (appVolume < 0.995f) quietApps.Add($"{app} at {Math.Round(appVolume * 100)}%");
        }

        if (players.Count > 0)
        {
            string rate = format is null ? "the default format" : format;
            string? issue = null;
            notes.Add($"Windows converts every track to {rate}. Tracks at another rate are resampled.");
            if (players.Count > 1)
            {
                notes.Add($"Mixing {string.Join(", ", players)}.");
                issue = "Mixing";
            }
            foreach (var quiet in quietApps) notes.Add($"App volume: {quiet} (scaled in software).");
            if (quietApps.Count > 0) issue ??= $"App volume {quietApps[0].Split(" at ").Last()}";
            var endpoint = device.AudioEndpointVolume;
            bool hardwareVolume = endpoint.HardwareSupport.HasFlag(EEndpointHardwareSupport.Volume);
            if (!hardwareVolume && endpoint.MasterVolumeLevelScalar < 0.995f)
            {
                int percent = (int)Math.Round(endpoint.MasterVolumeLevelScalar * 100);
                notes.Add($"Windows volume at {percent}% (scaled in software).");
                issue ??= $"Soft volume {percent}%";
            }
            if (ReadUInt(device, DisableSysFxKey) == 0)
            {
                notes.Add("Audio enhancements are on for this device.");
                issue ??= "Enhancements";
            }
            notes.Add("For bit-perfect output, use WASAPI exclusive mode in your player.");
            return new(SignalMode.Shared, format, $"Shared · {string.Join(", ", players)}", notes)
            {
                Apps = players,
                Issue = issue ?? (sampleRate is int hz ? $"Converts to {RateText(hz)}" : "Converts"),
                Altered = issue is not null,
                SampleRate = sampleRate
            };
        }

        if (mayProbeExclusive && deviceFormat is not null && HeldExclusively(device, deviceFormat))
            return new(SignalMode.Exclusive, null, "Exclusive · bit-perfect",
                ["A player has the DAC to itself in WASAPI exclusive mode. Windows' mixer and volume are bypassed."]);

        return new(SignalMode.Idle, format, "Idle", []) { SampleRate = sampleRate };
    }

    /// <summary>
    /// True when another app holds the endpoint in exclusive mode. The stream is only initialized,
    /// never started, and released at once.
    /// </summary>
    private static bool HeldExclusively(MMDevice device, WaveFormat format)
    {
        using var client = device.AudioClient;
        try
        {
            long period = client.DefaultDevicePeriod;
            client.Initialize(AudioClientShareMode.Exclusive, AudioClientStreamFlags.None, period, period, format, Guid.Empty);
            return false;
        }
        catch (COMException ex) when (ex.HResult == AudclntEDeviceInUse) { return true; }
        catch (Exception) { return false; }
    }

    private static byte[]? ReadDeviceFormatBlob(MMDevice device)
    {
        try
        {
            if (!device.Properties.Contains(DeviceFormatKey)) return null;
            return device.Properties[DeviceFormatKey].Value is byte[] { Length: >= 16 } blob ? blob : null;
        }
        catch (Exception) { return null; }
    }

    private static WaveFormat? ToWaveFormat(byte[]? blob)
    {
        if (blob is null) return null;
        var handle = GCHandle.Alloc(blob, GCHandleType.Pinned);
        try { return WaveFormat.MarshalFromPtr(handle.AddrOfPinnedObject()); }
        catch (Exception) { return null; }
        finally { handle.Free(); }
    }

    // KSDATAFORMAT_SUBTYPE_IEEE_FLOAT
    private static readonly Guid FloatSubtype = new("00000003-0000-0010-8000-00aa00389b71");

    /// <summary>"48 kHz · 24-bit" from a WAVEFORMATEX / WAVEFORMATEXTENSIBLE blob.</summary>
    internal static string FormatText(byte[] blob)
    {
        ushort tag = BitConverter.ToUInt16(blob, 0);
        int rate = BitConverter.ToInt32(blob, 4);
        int bits = BitConverter.ToUInt16(blob, 14);
        bool isFloat = tag == 3;
        if (tag == 0xFFFE && blob.Length >= 40)
        {
            // WAVEFORMATEXTENSIBLE: wValidBitsPerSample at 18, SubFormat at 24.
            int valid = BitConverter.ToUInt16(blob, 18);
            if (valid > 0) bits = valid;
            isFloat = new Guid(blob.AsSpan(24, 16)) == FloatSubtype;
        }
        return $"{RateText(rate)} · {bits}-bit{(isFloat ? " float" : "")}";
    }

    internal static string RateText(int hz) => hz % 1000 == 0
        ? $"{hz / 1000} kHz"
        : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{hz / 1000.0:0.#} kHz");

    private static string ReadString(MMDevice device, PropertyKey key)
    {
        try { return device.Properties.Contains(key) ? device.Properties[key].Value as string ?? "" : ""; }
        catch (Exception) { return ""; }
    }

    private static uint? ReadUInt(MMDevice device, PropertyKey key)
    {
        try
        {
            if (!device.Properties.Contains(key)) return null;
            return device.Properties[key].Value switch { uint u => u, int i => (uint)i, _ => null };
        }
        catch (Exception) { return null; }
    }

    private static string SafeName(MMDevice device)
    {
        try { return device.FriendlyName ?? ""; }
        catch (Exception) { return ""; }
    }

    private static string ProcessName(uint pid)
    {
        try
        {
            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName;
        }
        catch (Exception) { return $"Process {pid}"; }
    }
}
