using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using Jellyfin.Core.Contract;
using Microsoft.Extensions.Logging;
using Windows.Data.Json;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace Jellyfin.Core;

/// <summary>
/// Bridges player.* messages of the web UI to a native video player and reports its events back.
/// </summary>
public sealed class NativePlayerBridge : INativePlayerBridge
{
    private readonly Frame _frame;
    private readonly INativePlayerFactory _factory;
    private readonly ILogger<NativePlayerBridge> _logger;
    private INativeVideoPlayer _player;
    private PlayerMode _playerMode;
    private bool _audioOnly;

    // Music queue mirrored from the web UI, played natively while the web UI is closed in the background.
    private readonly List<NativePlayRequest> _upNext = new List<NativePlayRequest>();
    private readonly List<NativePlayRequest> _history = new List<NativePlayRequest>();
    private NativePlayRequest _current;
    private double _positionMs;
    private bool _paused;

    /// <summary>
    /// Initializes a new instance of the <see cref="NativePlayerBridge"/> class.
    /// </summary>
    /// <param name="frame">The frame used to access the UI dispatcher.</param>
    /// <param name="factory">The player factory.</param>
    /// <param name="logger">The logger.</param>
    public NativePlayerBridge(Frame frame, INativePlayerFactory factory, ILogger<NativePlayerBridge> logger)
    {
        _frame = frame;
        _factory = factory;
        _logger = logger;
    }

    /// <inheritdoc />
    public event EventHandler<FrameworkElement> SurfaceChanged;

    /// <inheritdoc />
    public event EventHandler<string> MessageToWeb;

    /// <inheritdoc />
    public bool IsPlayingMusic => _player != null && _audioOnly && _current != null && !_paused;

    /// <inheritdoc />
    public bool WebDetached { get; set; }

    /// <inheritdoc />
    public bool ResumePending { get; set; }

    /// <inheritdoc />
    public void HandleMessage(string type, JsonObject args)
    {
        _ = _frame.Dispatcher.RunAsync(CoreDispatcherPriority.Normal, async () =>
        {
            try
            {
                await HandleOnUiThreadAsync(type, args).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Native player command {Type} failed", type);
                Send("error", null, ex.Message);
            }
        });
    }

    /// <inheritdoc />
    public void Reset()
    {
        _ = _frame.Dispatcher.RunAsync(CoreDispatcherPriority.Normal, DestroyPlayer);
    }

    private async Task HandleOnUiThreadAsync(string type, JsonObject args)
    {
        switch (type)
        {
            case "player.play":
                await PlayAsync(args).ConfigureAwait(true);
                break;
            case "player.attached":
                SendResumeState();
                break;
            case "player.pause":
                _player?.Pause();
                break;
            case "player.unpause":
                _player?.Resume();
                break;
            case "player.stop":
            case "player.destroy":
                DestroyPlayer();
                break;
            case "player.seek":
                _player?.Seek(TimeSpan.FromMilliseconds(args.GetNamedNumber("positionMs", 0)));
                break;
            case "player.volume":
                _player?.SetVolume(args.GetNamedNumber("volume", 100), args.GetNamedBoolean("muted", false));
                break;
            case "player.audioTrack":
                _player?.SetAudioStream((int)args.GetNamedNumber("index", -1));
                break;
            case "player.subtitleTrack":
                _player?.SetSubtitleStream((int)args.GetNamedNumber("index", -1));
                break;
            default:
                _logger.LogWarning("Unknown player message {Type}", type);
                break;
        }
    }

    private async Task PlayAsync(JsonObject args)
    {
        // Music always uses the Windows MediaPlayer: Xbox only keeps a backgrounded app running
        // (backgroundMediaPlayback) while it plays through system media, which web audio isn't.
        var audioOnly = args.GetNamedBoolean("audioOnly", false);
        var mode = audioOnly ? PlayerMode.Native : Central.Settings.PlayerMode;
        if (mode == PlayerMode.Web)
        {
            Send("error", null, "Native player is disabled");
            return;
        }

        var request = new NativePlayRequest
        {
            Url = new Uri(args.GetNamedString("url")),
            StartPosition = TimeSpan.FromMilliseconds(args.GetNamedNumber("startPositionMs", 0)),
            AudioStreamIndex = (int)args.GetNamedNumber("audioStreamIndex", -1),
            SubtitleStreamIndex = (int)args.GetNamedNumber("subtitleStreamIndex", -1),
            AudioOnly = audioOnly,
            ItemId = args.GetNamedString("itemId", string.Empty),
            ServerId = args.GetNamedString("serverId", string.Empty),
            Title = args.GetNamedString("title", string.Empty),
            Artist = args.GetNamedString("artist", string.Empty),
            Album = args.GetNamedString("album", string.Empty),
        };
        var imageUrl = args.GetNamedString("imageUrl", string.Empty);
        if (Uri.TryCreate(imageUrl, UriKind.Absolute, out var image))
        {
            request.ImageUrl = image;
        }

        foreach (var value in args.GetNamedArray("audioStreams", new JsonArray()))
        {
            request.AudioStreams.Add((int)value.GetNumber());
        }

        foreach (var value in args.GetNamedArray("subtitles", new JsonArray()))
        {
            var item = value.GetObject();
            var url = item.GetNamedString("url", string.Empty);
            request.Subtitles.Add(new NativeSubtitle
            {
                Index = (int)item.GetNamedNumber("index"),
                Url = string.IsNullOrEmpty(url) ? null : new Uri(url),
            });
        }

        _current = audioOnly ? request : null;
        _positionMs = request.StartPosition.TotalMilliseconds;
        _paused = false;
        _history.Clear();
        _upNext.Clear();
        foreach (var value in args.GetNamedArray("upNext", new JsonArray()))
        {
            var next = value.GetObject();
            if (!Uri.TryCreate(next.GetNamedString("url", string.Empty), UriKind.Absolute, out var nextUrl))
            {
                continue;
            }

            Uri.TryCreate(next.GetNamedString("imageUrl", string.Empty), UriKind.Absolute, out var nextImage);
            _upNext.Add(new NativePlayRequest
            {
                Url = nextUrl,
                AudioOnly = true,
                ItemId = next.GetNamedString("itemId", string.Empty),
                ServerId = request.ServerId,
                Title = next.GetNamedString("title", string.Empty),
                Artist = next.GetNamedString("artist", string.Empty),
                Album = next.GetNamedString("album", string.Empty),
                ImageUrl = nextImage,
            });
        }

        if (_player == null || _playerMode != mode || _audioOnly != audioOnly)
        {
            _logger.LogInformation("Creating native player for mode {Mode} (audio only: {AudioOnly})", mode, audioOnly);
            DestroyPlayer();
            _playerMode = mode;
            _audioOnly = audioOnly;
            _player = _factory.Create(mode);
            _player.EventRaised += OnPlayerEvent;
            if (!audioOnly)
            {
                SurfaceChanged?.Invoke(this, _player.Surface);
            }
        }

        _logger.LogInformation("Starting native playback ({Mode}) of {Url} at {Start}", mode, request.Url, request.StartPosition);
        await _player.PlayAsync(request).ConfigureAwait(true);
    }

    private void DestroyPlayer()
    {
        var player = _player;
        if (player == null)
        {
            return;
        }

        _player = null;
        _current = null;
        _upNext.Clear();
        _history.Clear();
        _logger.LogInformation("Destroying native player");
        player.EventRaised -= OnPlayerEvent;
        player.Stop();
        SurfaceChanged?.Invoke(this, null);
        player.Dispose();
    }

    private void OnPlayerEvent(object sender, NativePlayerEventArgs e)
    {
        _positionMs = e.PositionMs;
        if (e.Name == "pause")
        {
            _paused = true;
        }
        else if (e.Name == "unpause" || e.Name == "opened")
        {
            _paused = false;
        }

        if (WebDetached && _audioOnly && (e.Name == "ended" || e.Name == "next" || e.Name == "previous"))
        {
            var name = e.Name;
            _ = _frame.Dispatcher.RunAsync(CoreDispatcherPriority.Normal, async () =>
            {
                try
                {
                    await StepAsync(name == "previous" ? -1 : 1).ConfigureAwait(true);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Background queue step failed");
                }
            });
            return;
        }

        if (e.Name != "timeupdate")
        {
            _logger.LogInformation("Native player event {Name} at {Position}ms: {Message}", e.Name, e.PositionMs, e.Message);
        }

        Send(e.Name, e, e.Message);
    }

    private async Task StepAsync(int direction)
    {
        if (_player == null)
        {
            return;
        }

        if (direction < 0)
        {
            // Like most players: restart the song unless it only just began.
            if (_history.Count == 0 || _positionMs > 5000)
            {
                _player.Seek(TimeSpan.Zero);
                return;
            }

            _upNext.Insert(0, _current);
            _current = _history[_history.Count - 1];
            _history.RemoveAt(_history.Count - 1);
        }
        else
        {
            if (_upNext.Count == 0)
            {
                _logger.LogInformation("Background queue finished");
                return;
            }

            _history.Add(_current);
            _current = _upNext[0];
            _upNext.RemoveAt(0);
        }

        _current.StartPosition = TimeSpan.Zero;
        _positionMs = 0;
        _paused = false;
        _logger.LogInformation("Background queue: playing {ItemId}", _current.ItemId);
        await _player.PlayAsync(_current).ConfigureAwait(true);
    }

    private void SendResumeState()
    {
        if (!ResumePending)
        {
            return;
        }

        ResumePending = false;
        if (_player == null || !_audioOnly || string.IsNullOrEmpty(_current?.ItemId))
        {
            return;
        }

        var ids = new JsonArray { JsonValue.CreateStringValue(_current.ItemId) };
        foreach (var next in _upNext)
        {
            ids.Add(JsonValue.CreateStringValue(next.ItemId));
        }

        var root = new JsonObject
        {
            ["type"] = JsonValue.CreateStringValue("host.resumeMusic"),
            ["args"] = new JsonObject
            {
                ["itemIds"] = ids,
                ["serverId"] = JsonValue.CreateStringValue(_current.ServerId ?? string.Empty),
                ["positionMs"] = JsonValue.CreateNumberValue(_positionMs),
                ["paused"] = JsonValue.CreateBooleanValue(_paused),
            },
        };
        _logger.LogInformation("Handing {Count} queued songs back to the web UI", ids.Count);
        MessageToWeb?.Invoke(this, root.Stringify());
    }

    private void Send(string name, NativePlayerEventArgs e, string message)
    {
        var args = new JsonObject
        {
            ["name"] = JsonValue.CreateStringValue(name),
            ["positionMs"] = JsonValue.CreateNumberValue(e?.PositionMs ?? 0),
            ["durationMs"] = JsonValue.CreateNumberValue(e?.DurationMs ?? 0),
            ["paused"] = JsonValue.CreateBooleanValue(e?.IsPaused ?? false),
            ["volume"] = JsonValue.CreateNumberValue(e?.Volume ?? 0),
            ["muted"] = JsonValue.CreateBooleanValue(e?.IsMuted ?? false),
            ["message"] = JsonValue.CreateStringValue(message ?? string.Empty),
        };
        var root = new JsonObject
        {
            ["type"] = JsonValue.CreateStringValue("player.event"),
            ["args"] = args,
        };
        MessageToWeb?.Invoke(this, root.Stringify());
    }
}
