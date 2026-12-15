using System.ComponentModel;

namespace CORA.Data.Email;

/// <summary>
/// Metadata for an attachment on an email message. Content is not loaded
/// eagerly; use <see cref="IEmailService.DownloadAttachmentAsync"/> with the
/// <see cref="FolderName"/>, <see cref="Uid"/> and <see cref="PartSpecifier"/>
/// to stream the bytes on demand.
/// </summary>
public class AttachmentInfo : INotifyPropertyChanged
{
    public string FolderName { get; set; } = string.Empty;
    public uint Uid { get; set; }

    /// <summary>IMAP body part specifier used to fetch just this part.</summary>
    public string PartSpecifier { get; set; } = string.Empty;

    public string FileName { get; set; } = string.Empty;
    public string ContentType { get; set; } = "application/octet-stream";
    public long Size { get; set; }

    /// <summary>
    /// Local cache file path of an attachment saved on this device. Empty for an IMAP
    /// attachment over 5 MB in a big message, fetched from the server when opened
    /// (claude/design-imap-headers-first.md).
    /// </summary>
    public string CachePath { get; set; } = string.Empty;

    /// <summary>Normalized Content-ID of a picture shown inside the email (cid:); empty for an attachment.</summary>
    public string ContentId { get; set; } = string.Empty;

    private bool _savedSinceShown;
    private string? _status;

    /// <summary>On this device: saved with the message, or downloaded since it was shown.</summary>
    public bool IsOnDevice => _savedSinceShown || !string.IsNullOrEmpty(CachePath);

    /// <summary>The attachment was just downloaded: the ☁ goes away.</summary>
    public void MarkOnDevice()
    {
        _savedSinceShown = true;
        OnDisplayChanged();
    }

    /// <summary>
    /// Shown after the size while something happens to the attachment (the app passes its own
    /// text, e.g. "Downloading…"); null when nothing is going on.
    /// </summary>
    public string? Status
    {
        get => _status;
        set
        {
            if (_status == value)
                return;
            _status = value;
            OnDisplayChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnDisplayChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsOnDevice)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Display)));
    }

    public string DisplaySize => Size switch
    {
        >= 1024 * 1024 => $"{Size / (1024d * 1024d):0.0} MB",
        >= 1024 => $"{Size / 1024d:0.0} KB",
        _ => $"{Size} B",
    };

    /// <summary>"name (7.5 MB)", then " ☁" if it downloads when opened, or " — Downloading…" while it does.</summary>
    public string Display =>
        !string.IsNullOrEmpty(Status) ? $"{FileName} ({DisplaySize}) — {Status}"
        : IsOnDevice ? $"{FileName} ({DisplaySize})"
        : $"{FileName} ({DisplaySize}) ☁";
}

/// <summary>
/// A file to attach to an outgoing message. The file is streamed from
/// <see cref="FilePath"/> at send time rather than buffered in memory.
/// </summary>
public class OutgoingAttachment
{
    public string FileName { get; set; } = string.Empty;
    public string ContentType { get; set; } = "application/octet-stream";
    public string FilePath { get; set; } = string.Empty;
}
