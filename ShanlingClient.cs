using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Buffers.Binary;
using System.Globalization;

namespace DC07Pro.Wpf;

internal sealed record ShanlingState(
    int MaxVolume, int Volume, bool Muted, bool LineOut,
    string Title, string Artist, string Album,
    int Position, int Duration, int PlayStatus,
    int QueueIndex, int QueueTotal, int PlayMode, int Favorite = 0,
    string Path = "", string Quality = "", int CueOffset = 0, int SongId = 0)
{
    /// <summary>"4 of 52" while the player plays from a list. The index counts from 0.</summary>
    public string QueueText => QueueTotal > 0 && QueueIndex >= 0 && QueueIndex < QueueTotal
        ? $"{QueueIndex + 1} of {QueueTotal}"
        : "";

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
    private const uint PlayControlReq = 787, SeekReq = 790, PlayUrlReq = 792;
    private const uint GetAllSongReq = 513, GetAllSongResp = 514;
    private const uint GetHiResReq = 1288, GetHiResResp = 1289;
    private const uint GetFavoritesReq = 1290, GetFavoritesResp = 1291;
    private const uint GetRecentReq = 1292, GetRecentResp = 1293;
    internal const int DefaultPort = 1751;
    private const uint GetStatusReq = 803, GetStatusResp = 804;
    private const uint SetFavoriteReq = 1298;
    // Channel balance (SlSetting.Balance in the Synoc Music app): a signed int in field 1,
    // -12 (left) to 12 (right), 0 centre. Not yet seen on a real M1 Plus.
    private const uint SetBalanceReq = 1546, SetBalanceResp = 1547, GetBalanceReq = 1548, GetBalanceResp = 1549;
    internal const int BalanceLimit = 12;

    // Keep one authenticated SyncLink TCP session alive after Connect, over the USB DAC's
    // network or Wi-Fi alone. Every call takes SessionGate, so requests never interleave.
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

    /// <summary>
    /// The player's channel balance, -12 (left) to 12 (right), or null when the player doesn't
    /// answer, so the app can leave the balance control hidden for players without one.
    /// </summary>
    public static int? ReadBalance(string host)
    {
        lock (SessionGate)
        {
            EnsureSession(host);
            try
            {
                return ParseBalance(_activeSession!.Request(GetBalanceReq, [], GetBalanceResp, TimeSpan.FromSeconds(3)));
            }
            catch (Exception ex) when (IsNoAnswer(ex))
            {
                // A timed-out read leaves the stream mid-frame: start over on the next request.
                CloseSession();
                return null;
            }
            catch
            {
                CloseSession();
                throw;
            }
        }
    }

    /// <summary>Set the channel balance, then read it back so the app shows what the player kept.</summary>
    public static int SetBalance(string host, int value)
    {
        value = Math.Clamp(value, -BalanceLimit, BalanceLimit);
        lock (SessionGate)
        {
            EnsureSession(host);
            try
            {
                _activeSession!.Request(SetBalanceReq, ProtoInt(1, value), SetBalanceResp);
                return ParseBalance(_activeSession.Request(GetBalanceReq, [], GetBalanceResp));
            }
            catch
            {
                CloseSession();
                throw;
            }
        }
    }

    // An empty message means 0. Negative values arrive as 64-bit sign-extended varints.
    private static int ParseBalance(byte[] payload) =>
        ParseFields(payload).TryGetValue(1, out var values) && values.LastOrDefault() is ulong n
            ? (int)Math.Clamp((long)n, -BalanceLimit, BalanceLimit)
            : 0;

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
        if (!TryParseEndpoint(host, out var endpoint))
            throw new ArgumentException("Enter a valid IPv4 address for the Shanling M1 Plus.");
        if (_activeSession is not null && string.Equals(_activeHost, host, StringComparison.OrdinalIgnoreCase)) return;
        CloseSession();
        _activeSession = new SyncSession(endpoint);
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

    /// <summary>play, pause, toggle, next or previous on the M1 Plus's own player.</summary>
    public static ShanlingState Control(string host, string action) => WithActiveSession(host, session =>
    {
        var current = _cachedPlayback ?? session.ReadState();
        if (action == "toggle") action = current.PlayStatus == 0 ? "pause" : "play";
        int command = action switch
        {
            "play" => 0,
            "next" => 1,
            "previous" => 2,
            "pause" => 5,
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        // The player answers with notifications, not a fixed reply; read the result shortly after.
        session.Send(PlayControlReq, ProtoInt(1, command));
        Thread.Sleep(action is "next" or "previous" ? 400 : 200);
        _cachedPlayback = session.ReadState();
    });

    /// <summary>Jump to a position, in seconds from the start of the track.</summary>
    public static ShanlingState Seek(string host, int position) => WithActiveSession(host, session =>
    {
        var current = _cachedPlayback ?? session.ReadState();
        int seconds = Math.Max(0, position) + Math.Max(0, current.CueOffset);
        session.Send(SeekReq, ProtoInt(1, seconds));
        _cachedPlayback = current with { Position = Math.Max(0, position) };
    });

    /// <summary>
    /// One page of a list on the player: "all", "hires", "favorites" or "recent". The player
    /// gives at most 50 songs per request.
    /// </summary>
    public static LibraryPage ReadLibrary(string host, string category, int offset, int size)
    {
        var (request, response, playType) = category switch
        {
            "all" => (GetAllSongReq, GetAllSongResp, 2),
            "hires" => (GetHiResReq, GetHiResResp, 3),
            "favorites" => (GetFavoritesReq, GetFavoritesResp, 4),
            "recent" => (GetRecentReq, GetRecentResp, 5),
            _ => throw new ArgumentOutOfRangeException(nameof(category))
        };
        offset = Math.Max(0, offset);
        byte[] payload = ProtoInt(1, offset).Concat(ProtoInt(2, Math.Clamp(size, 1, 50))).ToArray();
        lock (SessionGate)
        {
            EnsureSession(host);
            try
            {
                // A large list can take the player a while to build.
                var fields = ParseFields(_activeSession!.Request(request, payload, response, TimeSpan.FromSeconds(12)));
                var songs = fields.TryGetValue(2, out var items)
                    ? items.OfType<byte[]>().Select(ParseSong).ToList()
                    : [];
                return new LibraryPage(category, playType, offset, GetInt(fields, 1), songs);
            }
            catch
            {
                CloseSession();
                throw;
            }
        }
    }

    /// <summary>
    /// Play a song from a list. position is the song's place in that list, and playType says
    /// which list (2 all, 3 hi-res, 4 favorites, 5 recent), as the player expects.
    /// </summary>
    public static ShanlingState PlaySong(string host, LibrarySong song, int playType, int position) =>
        WithActiveSession(host, session =>
        {
            byte[] payload = ProtoInt(1, playType)
                .Concat(ProtoBytes(3, Encoding.UTF8.GetBytes(song.Path)))
                .Concat(ProtoInt(4, Math.Max(0, position)))
                .Concat(ProtoInt(6, song.Id))
                .Concat(ProtoBytes(7, Encoding.UTF8.GetBytes(song.ParentPath)))
                .ToArray();
            session.Send(PlayUrlReq, payload);
            Thread.Sleep(500);
            _cachedPlayback = session.ReadState();
        });

    /// <summary>Parse "192.168.1.16" or "192.168.1.16:1751".</summary>
    internal static bool TryParseEndpoint(string text, out IPEndPoint endpoint)
    {
        text = text.Trim();
        if (IPAddress.TryParse(text, out var address) && address.AddressFamily == AddressFamily.InterNetwork)
        {
            endpoint = new IPEndPoint(address, DefaultPort);
            return true;
        }
        if (IPEndPoint.TryParse(text, out var parsed) && parsed.AddressFamily == AddressFamily.InterNetwork && parsed.Port > 0)
        {
            endpoint = parsed;
            return true;
        }
        endpoint = new IPEndPoint(IPAddress.None, 0);
        return false;
    }

    private sealed class SyncSession : IDisposable
    {
        private readonly TcpClient _client = new(AddressFamily.InterNetwork);
        private readonly NetworkStream _stream;
        private int _sequence = 1000;

        public SyncSession(IPEndPoint endpoint)
        {
            _client.NoDelay = true; // Disable Nagle buffering for low-latency slider updates.
            _client.ReceiveTimeout = 1500;
            _client.SendTimeout = 1500;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                _client.ConnectAsync(endpoint.Address, endpoint.Port, timeout.Token).AsTask().GetAwaiter().GetResult();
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
                GetInt(status, 1), GetInt(status, 2), GetInt(status, 3), GetInt(mode, 1), info.Favorite,
                info.Path, info.Quality, info.CueOffset, info.SongId);
        }

        public byte[] Request(uint command, byte[] payload, uint response)
        {
            Send(command, payload);
            return ReadExpected(response, TimeSpan.FromSeconds(5));
        }

        /// <summary>A request whose reply can take longer than the usual socket timeout.</summary>
        public byte[] Request(uint command, byte[] payload, uint response, TimeSpan timeout)
        {
            int saved = _client.ReceiveTimeout;
            _client.ReceiveTimeout = (int)timeout.TotalMilliseconds;
            try
            {
                Send(command, payload);
                return ReadExpected(response, timeout);
            }
            finally { _client.ReceiveTimeout = saved; }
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
                if (command == 260) throw new SyncLinkEndedException();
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
    private sealed record PlaybackData(string Title, string Artist, string Album, int Position, int Duration, int Favorite,
        string Path, string Quality, int CueOffset, int SongId);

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
        string path = GetString(fields, 3);
        return new PlaybackData(GetString(fields, 4), GetString(fields, 5), GetString(fields, 6),
            GetInt(fields, 15),
            GetInt(fields, 16) is > 0 and var duration ? duration : Math.Max(0, GetInt(fields, 11) - GetInt(fields, 10)),
            GetInt(fields, 19),
            path, QualityText(path, GetInt(fields, 12), GetInt(fields, 13), GetInt(fields, 14)),
            GetInt(fields, 10), GetInt(fields, 1));
    }

    private static LibrarySong ParseSong(byte[] payload)
    {
        var fields = ParseFields(payload);
        string path = GetString(fields, 3);
        string filename = GetString(fields, 2);
        string title = GetString(fields, 4);
        if (title.Length == 0)
        {
            string name = (filename.Length > 0 ? filename : path).Split('/').Last();
            title = name.Contains('.') ? name[..name.LastIndexOf('.')] : name;
        }
        int slash = path.LastIndexOf('/');
        return new LibrarySong(GetInt(fields, 1), path, slash >= 0 ? path[..slash] : "", title,
            GetString(fields, 5), GetString(fields, 6));
    }

    private static readonly string[] LossyExtensions = ["mp3", "ogg", "opus", "aac", "wma"];

    /// <summary>The track's quality, e.g. "FLAC · 24-bit · 96 kHz · 3.2 Mbps".</summary>
    internal static string QualityText(string path, int bits, int rate, int bitrate)
    {
        string file = path.Split('/').Last();
        string extension = file.Contains('.') ? file[(file.LastIndexOf('.') + 1)..].ToLowerInvariant() : "";
        var parts = new List<string>();
        if (extension.Length is > 0 and <= 5) parts.Add(extension.ToUpperInvariant());
        if (bits == 1 || extension is "dsf" or "dff")
        {
            int multiple = (int)Math.Round(rate / 44100.0);
            if (multiple >= 64) parts.Add($"DSD{multiple}");
        }
        else
        {
            // Lossy files have no bit depth of their own; the player reports its decoder's.
            if (bits is >= 8 and <= 64 && !LossyExtensions.Contains(extension)) parts.Add($"{bits}-bit");
            if (rate > 0) parts.Add(string.Create(CultureInfo.InvariantCulture, $"{rate / 1000.0:0.###} kHz"));
        }
        if (bitrate >= 1_000_000) parts.Add(string.Create(CultureInfo.InvariantCulture, $"{bitrate / 1_000_000.0:0.0} Mbps"));
        else if (bitrate >= 1000) parts.Add(string.Create(CultureInfo.InvariantCulture, $"{bitrate / 1000.0:0} kbps"));
        return string.Join(" · ", parts);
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

    // C strings: everything up to the first NUL.
    private static string GetString(Dictionary<int, List<object>> fields, int field)
    {
        if (!fields.TryGetValue(field, out var values) || values.LastOrDefault() is not byte[] bytes) return "";
        int end = Array.IndexOf(bytes, (byte)0);
        return Encoding.UTF8.GetString(bytes, 0, end < 0 ? bytes.Length : end).Trim();
    }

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

internal sealed record LibrarySong(int Id, string Path, string ParentPath, string Title, string Artist, string Album);

internal sealed record LibraryPage(string Category, int PlayType, int Offset, int Total, IReadOnlyList<LibrarySong> Songs);

/// <summary>The M1 Plus ended the session, usually because another app (such as Eddict) took it over.</summary>
internal sealed class SyncLinkEndedException() : IOException("The M1 Plus ended this SyncLink session. Another app may be using it.");
