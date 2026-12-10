using System.IO;
using HidSharp;

namespace DC07Pro.Wpf;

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
        var buffer = new byte[device.GetMaxInputReportLength()];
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
        if (device.GetMaxOutputReportLength() < 9) throw new InvalidOperationException("Unexpected HID output report length.");
        var report = new byte[device.GetMaxOutputReportLength()];
        report[0] = 0;
        Buffer.BlockCopy(packet, 0, report, 1, 8);
        stream.Write(report);
    }
}
