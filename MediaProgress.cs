using Windows.Media.Control;

namespace DC07Pro.Wpf;

/// <summary>What the system media session reports: the app, track and how far it has played.</summary>
internal sealed record MediaSnapshot(string AppId, string Title, string Artist, bool Playing, TimeSpan Position, TimeSpan Duration)
{
    public double Fraction => Duration > TimeSpan.Zero
        ? Math.Clamp(Position.TotalSeconds / Duration.TotalSeconds, 0, 1)
        : 0;
}

/// <summary>
/// Follows the Windows system media session (the one shown in the volume flyout and on the lock
/// screen), so the song progress works with any player that reports to Windows: Spotify,
/// foobar2000, MusicBee, browsers, the Media Player app and so on.
/// </summary>
internal sealed class MediaSessionWatcher : IDisposable
{
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _session;
    private string _title = "", _artist = "";
    private bool _disposed;
    private readonly object _gate = new();

    /// <summary>Raised on a background thread when the session, track, play state or timeline changes.</summary>
    public event Action? Changed;

    public async Task StartAsync()
    {
        try
        {
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            _manager.CurrentSessionChanged += (_, _) => Attach();
            _manager.SessionsChanged += (_, _) => Attach();
            Attach();
        }
        catch (Exception) { _manager = null; /* Media sessions are optional; progress stays hidden. */ }
    }

    public MediaSnapshot? Read()
    {
        var session = PickSession();
        if (session is null) return null;
        try
        {
            var playback = session.GetPlaybackInfo();
            var timeline = session.GetTimelineProperties();
            bool playing = playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            var duration = timeline.EndTime - timeline.StartTime;
            var position = timeline.Position - timeline.StartTime;
            // Players update the timeline every few seconds at most; move it on locally while playing.
            if (playing && timeline.LastUpdatedTime.Year > 2000)
            {
                double rate = playback.PlaybackRate ?? 1.0;
                position += TimeSpan.FromSeconds((DateTimeOffset.Now - timeline.LastUpdatedTime).TotalSeconds * rate);
            }
            if (duration > TimeSpan.Zero) position = TimeSpan.FromTicks(Math.Clamp(position.Ticks, 0, duration.Ticks));
            return new MediaSnapshot(session.SourceAppUserModelId ?? "", _title, _artist, playing, position, duration);
        }
        catch (Exception) { return null; }
    }

    // Prefer the session that is playing; Windows' "current" session can be a paused one.
    private GlobalSystemMediaTransportControlsSession? PickSession()
    {
        if (_manager is null) return null;
        try
        {
            var current = _manager.GetCurrentSession();
            if (IsPlaying(current)) return current;
            return _manager.GetSessions().FirstOrDefault(IsPlaying) ?? current;
        }
        catch (Exception) { return null; }
    }

    private static bool IsPlaying(GlobalSystemMediaTransportControlsSession? session)
    {
        try
        {
            return session?.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        }
        catch (Exception) { return false; }
    }

    private void Attach()
    {
        lock (_gate) AttachLocked();
        Changed?.Invoke();
    }

    private void AttachLocked()
    {
        if (_disposed) return;
        var next = PickSession();
        if (!ReferenceEquals(next, _session))
        {
            if (_session is not null)
            {
                _session.PlaybackInfoChanged -= OnPlaybackChanged;
                _session.TimelinePropertiesChanged -= OnTimelineChanged;
                _session.MediaPropertiesChanged -= OnMediaPropertiesChanged;
            }
            _session = next;
            _title = _artist = "";
            if (_session is not null)
            {
                _session.PlaybackInfoChanged += OnPlaybackChanged;
                _session.TimelinePropertiesChanged += OnTimelineChanged;
                _session.MediaPropertiesChanged += OnMediaPropertiesChanged;
                _ = LoadMediaPropertiesAsync(_session);
            }
        }
    }

    // A different session may have started playing, so re-pick on every play state change.
    private void OnPlaybackChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args) => Attach();

    private void OnTimelineChanged(GlobalSystemMediaTransportControlsSession sender, TimelinePropertiesChangedEventArgs args) =>
        Changed?.Invoke();

    private void OnMediaPropertiesChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args) =>
        _ = LoadMediaPropertiesAsync(sender);

    private async Task LoadMediaPropertiesAsync(GlobalSystemMediaTransportControlsSession session)
    {
        try
        {
            var props = await session.TryGetMediaPropertiesAsync();
            if (!ReferenceEquals(session, _session)) return;
            _title = props?.Title ?? "";
            _artist = props?.Artist ?? "";
            Changed?.Invoke();
        }
        catch (Exception) { /* Title and artist are optional. */ }
    }

    public void Dispose()
    {
        lock (_gate) DisposeLocked();
    }

    private void DisposeLocked()
    {
        _disposed = true;
        if (_session is not null)
        {
            _session.PlaybackInfoChanged -= OnPlaybackChanged;
            _session.TimelinePropertiesChanged -= OnTimelineChanged;
            _session.MediaPropertiesChanged -= OnMediaPropertiesChanged;
        }
        _session = null;
        _manager = null;
    }
}
