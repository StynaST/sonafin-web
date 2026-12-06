using System;
using System.Collections.Generic;

namespace Jellyfin.Core;

/// <summary>
/// Describes what a native player should play.
/// </summary>
public sealed class NativePlayRequest
{
    /// <summary>
    /// Gets or sets the stream url.
    /// </summary>
    public Uri Url { get; set; }

    /// <summary>
    /// Gets or sets the position to start playback at.
    /// </summary>
    public TimeSpan StartPosition { get; set; }

    /// <summary>
    /// Gets or sets the jellyfin stream index of the audio stream to select. -1 for the container default.
    /// </summary>
    public int AudioStreamIndex { get; set; } = -1;

    /// <summary>
    /// Gets or sets the jellyfin stream index of the subtitle stream to select. -1 for none.
    /// </summary>
    public int SubtitleStreamIndex { get; set; } = -1;

    /// <summary>
    /// Gets the jellyfin stream indices of all audio streams in container order.
    /// </summary>
    public IList<int> AudioStreams { get; } = new List<int>();

    /// <summary>
    /// Gets all subtitle streams in container order.
    /// </summary>
    public IList<NativeSubtitle> Subtitles { get; } = new List<NativeSubtitle>();

    /// <summary>
    /// Gets or sets a value indicating whether this is music played without a video surface.
    /// </summary>
    public bool AudioOnly { get; set; }

    /// <summary>
    /// Gets or sets the Jellyfin item id.
    /// </summary>
    public string ItemId { get; set; }

    /// <summary>
    /// Gets or sets the Jellyfin server id of the item.
    /// </summary>
    public string ServerId { get; set; }

    /// <summary>
    /// Gets or sets the track title shown in the system media controls.
    /// </summary>
    public string Title { get; set; }

    /// <summary>
    /// Gets or sets the artist shown in the system media controls.
    /// </summary>
    public string Artist { get; set; }

    /// <summary>
    /// Gets or sets the album shown in the system media controls.
    /// </summary>
    public string Album { get; set; }

    /// <summary>
    /// Gets or sets the cover art shown in the system media controls.
    /// </summary>
    public Uri ImageUrl { get; set; }
}
