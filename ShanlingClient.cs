using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Buffers.Binary;

namespace DC07Pro.Wpf;

internal sealed record ShanlingState(
    int MaxVolume, int Volume, bool Muted, bool LineOut,
    string Title, string Artist, string Album,
    int Position, int Duration, int PlayStatus,
    int QueueIndex, int QueueTotal, int PlayMode, int Favorite = 0)
{
    /// <summary>True while the M1 Plus's own player is playing (SyncLink play status 0).</summary>
    public bool Playing => PlayStatus == 0 && Duration > 0;

    public string PlayModeLabel => PlayMode switch
    {
        0 => "Sequential",
        1 => "Repeat one",
        2 => "Random",
        3 => "Repeat all",
        _ => "Unknown"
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
    private const uint SetFavoriteReq = 1298;

    // Keep one authenticated SyncLink TCP session alive after Connect. The M1 Plus
    // is used in DAC mode, so this client deliberately sends volume commands only.
    private static readonly object SessionGate = new();
    private static SyncSession? _activeSession;
    private static string? _activeHost;
    private static VolumeData? _cachedVolume;
    private static ShanlingState? _cachedPlayback;
    // Some firmware may not answer the playback queries. After one unanswered query the client
    // stops asking that player for a while, so a missing answer never stalls volume control.
    // This survives reconnects: the session is reopened after a timeout, and asking again at
    // once would time out again.
    private static string? _playbackUnavailableHost;
    private static DateTime _playbackRetryAtUtc;
    private static readonly TimeSpan PlaybackRetryAfter = TimeSpan.FromMinutes(10);

    public static ShanlingState Refresh(string host)
    {
        lock (SessionGate)
        {
            try
            {
                EnsureSession(host);
                _cachedVolume = _activeSession!.ReadVolumeState();
                if (_playbackUnavailableHost != host || DateTime.UtcNow >= _playbackRetryAtUtc)
                {
                    try
                    {
                        _cachedPlayback = _activeSession.ReadPlayback(_cachedVolume);
                        _playbackUnavailableHost = null;
                    }
                    catch (Exception ex) when (IsNoAnswer(ex))
                    {
                        // A timed-out read leaves the stream mid-frame, so start a fresh session
                        // for volume control and stop asking this player for playback for a while.
                        CloseSession();
                        _playbackUnavailableHost = host;
                        _playbackRetryAtUtc = DateTime.UtcNow + PlaybackRetryAfter;
                        EnsureSession(host);
                        _cachedVolume = _activeSession!.ReadVolumeState();
                    }
                }
                return ToUiState(_cachedVolume!);
            }
            catch
            {
                CloseSession();
                throw;
            }
        }
    }

    // NetworkStream reports a receive timeout as an IOException wrapping a SocketException.
    private static bool IsNoAnswer(Exception ex) => ex is TimeoutException or InvalidDataException ||
        ex is IOException { InnerException: SocketException { SocketErrorCode: SocketError.TimedOut } };

    /// <summary>Mute or unmute the player through SyncLink's own mute flag.</summary>
    public static ShanlingState SetMute(string host, bool muted)
    {
        lock (SessionGate)
        {
            EnsureSession(host);
            try
            {
                var current = _activeSession!.ReadVolumeState();
                if (current.LineOut) throw new InvalidOperationException("M1 Plus is in Line Out mode; its player volume is fixed.");
                byte[] nested = ProtoInt(1, current.Max).Concat(ProtoInt(2, current.Volume)).Concat(ProtoInt(3, muted ? 1 : 0)).ToArray();
                _activeSession.Request(SetVolumeReq, ProtoBytes(1, nested), SetVolumeResp);
                _cachedVolume = current with { Muted = muted };
                return ToUiState(_cachedVolume);
            }
            catch
            {
                CloseSession();
                throw;
            }
        }
    }

    /// <summary>Set the M1 Plus player's play mode: 0 sequential, 1 repeat one, 2 shuffle, 3 repeat all.</summary>
    public static ShanlingState SetPlayMode(string host, int mode)
    {
        if (mode is < 0 or > 3) throw new ArgumentOutOfRangeException(nameof(mode));
        return WithActiveSession(host, session =>
        {
            session.Request(SetModeReq, ProtoInt(1, mode), SetModeResp);
            _cachedPlayback = (_cachedPlayback ?? session.ReadState()) with { PlayMode = mode };
        });
    }

    /// <summary>Add the playing track to the M1 Plus favorites, or remove it.</summary>
    public static ShanlingState ToggleFavorite(string host) => WithActiveSession(host, session =>
    {
        var state = session.ReadState();
        int value = state.Favorite == 1 ? 0 : 1;
        // The player answers with a favorite notification rather than a fixed response, so the
        // new value is shown straight away and confirmed by the next periodic refresh.
        session.Send(SetFavoriteReq, ProtoInt(1, value));
        _cachedPlayback = state with { Favorite = value };
    });

    private static ShanlingState WithActiveSession(string host, Action<SyncSession> action)
    {
        lock (SessionGate)
        {
            EnsureSession(host);
            try
            {
                action(_activeSession!);
                _cachedVolume ??= _activeSession!.ReadVolumeState();
                return ToUiState(_cachedVolume);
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

    private static ShanlingState ToUiState(VolumeData v) => _cachedPlayback is { } p
        ? p with { MaxVolume = v.Max, Volume = v.Volume, Muted = v.Muted, LineOut = v.LineOut }
        : new(v.Max, v.Volume, v.Muted, v.LineOut, "", "", "", 0, 0, 3, 0, 0, 0);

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
        _cachedPlayback = null;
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

        public ShanlingState ReadState() => ReadPlayback(ReadVolumeState());

        public ShanlingState ReadPlayback(VolumeData volume)
        {
            var info = ParsePlayback(Request(GetInfoReq, [], GetInfoResp));
            var status = ParseFields(Request(GetStatusReq, [], GetStatusResp));
            var mode = ParseFields(Request(GetModeReq, [], GetModeResp));
            return new ShanlingState(
                volume.Max, volume.Volume, volume.Muted, volume.LineOut,
                info.Title, info.Artist, info.Album, info.Position, info.Duration,
                GetInt(status, 1), GetInt(status, 2), GetInt(status, 3), GetInt(mode, 1), info.Favorite);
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
    private sealed record PlaybackData(string Title, string Artist, string Album, int Position, int Duration, int Favorite);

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
            GetInt(fields, 15),
            GetInt(fields, 16) is > 0 and var duration ? duration : Math.Max(0, GetInt(fields, 11) - GetInt(fields, 10)),
            GetInt(fields, 19));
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
