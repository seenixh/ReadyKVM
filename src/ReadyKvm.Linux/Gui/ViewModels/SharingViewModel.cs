using ReadyKvm.Linux.Control;

namespace ReadyKvm.Linux.Gui.ViewModels;

/// <summary>The "Clipboard &amp; files" page. Each change is sent to the service at once.</summary>
internal sealed class SharingViewModel : ViewModel
{
    private readonly MainViewModel _main;
    private ServiceStatus? _status;
    private ServiceOptions? _shown;

    public SharingViewModel(MainViewModel main)
    {
        _main = main;
        ChangeFolderCommand = main.Act(ChangeFolderAsync, () => HasStatus);
        OpenFolderCommand = main.Act(OpenFolder, () => HasStatus);
        CancelTransferCommand = main.Act(() => main.SendAsync(new ControlRequest(ControlCommand.CancelTransfer)));
        DefaultFolderCommand = main.Act(() => main.ChangeOptionsAsync(o => o with { ReceivedFilesFolder = null }), () => HasStatus);
    }

    public bool HasStatus => _status is not null;

    public string ClipboardBackend => _status is null ? string.Empty
        : _status.Clipboard is { } backend ? $"Working, through {backend}."
        : "Ready KVM can't reach this desktop's clipboard. Install xclip (or wl-clipboard on Wayland), then restart Ready KVM from Settings.";

    public bool ClipboardWorks => _status?.Clipboard is not null;

    public bool ClipboardBroken => _status is not null && _status.Clipboard is null;

    public bool ShareClipboard
    {
        get => _shown?.ShareClipboard ?? false;
        set => Change(o => o with { ShareClipboard = value });
    }

    public bool ShareText
    {
        get => _shown?.ShareText ?? false;
        set => Change(o => o with { ShareText = value });
    }

    public bool ShareImages
    {
        get => _shown?.ShareImages ?? false;
        set => Change(o => o with { ShareImages = value });
    }

    public bool ShareFiles
    {
        get => _shown?.ShareFiles ?? false;
        set => Change(o => o with { ShareFiles = value });
    }

    /// <summary>What password managers mark as private stays on this PC.</summary>
    public bool KeepPrivateCopies
    {
        get => _shown?.KeepPrivateCopies ?? false;
        set => Change(o => o with { KeepPrivateCopies = value });
    }

    // ---- copied files on their way here

    public bool Copying => _status?.Transfer is not null;

    public string CopyingText => _status?.Transfer?.Text ?? string.Empty;

    public double CopyingProgress => _status?.Transfer?.Progress ?? 0;

    public Command CancelTransferCommand { get; }

    public decimal? MaxClipboardFilesMb
    {
        get => _shown?.MaxClipboardFilesMb;
        set
        {
            if (value is { } mb)
            {
                Change(o => o with { MaxClipboardFilesMb = (int)Math.Clamp(mb, 1, 1_000_000) });
            }
        }
    }

    public bool DragDrop
    {
        get => _shown?.DragDrop ?? false;
        set => Change(o => o with { DragDrop = value });
    }

    public decimal? MaxDragDropMb
    {
        get => _shown?.MaxDragDropMb;
        set
        {
            if (value is { } mb)
            {
                Change(o => o with { MaxDragDropMb = (int)Math.Clamp(mb, 1, 1_000_000) });
            }
        }
    }

    public string ReceivedFolder => _shown?.ReceivedFilesFolder ?? string.Empty;

    public Command ChangeFolderCommand { get; }

    public Command OpenFolderCommand { get; }

    public Command DefaultFolderCommand { get; }

    internal void Apply(ServiceStatus? status, bool force)
    {
        var before = _status;
        _status = status;
        if (force || (before is null) != (status is null) || before?.Clipboard != status?.Clipboard
            || (!_main.OptionsPending && status?.Options != _shown))
        {
            _shown = status?.Options;
            RaiseAll();
            ChangeFolderCommand.Refresh();
            OpenFolderCommand.Refresh();
            DefaultFolderCommand.Refresh();
        }
        else if (before?.Transfer != status?.Transfer)
        {
            Raise(nameof(Copying));
            Raise(nameof(CopyingText));
            Raise(nameof(CopyingProgress));
        }
    }

    /// <summary>Shows the change straight away and sends it (if it fails, the real settings come back).</summary>
    private void Change(Func<ServiceOptions, ServiceOptions> change)
    {
        if (_shown is null || change(_shown) == _shown)
        {
            return;
        }

        _shown = change(_shown);
        RaiseAll();
        _ = _main.ChangeOptionsAsync(change);
    }

    private async Task ChangeFolderAsync()
    {
        if (await _main.Desktop.PickFolderAsync(ReceivedFolder) is { } folder)
        {
            await _main.ChangeOptionsAsync(o => o with { ReceivedFilesFolder = folder });
        }
    }

    private void OpenFolder()
    {
        Directory.CreateDirectory(ReceivedFolder);
        _main.Desktop.Open(ReceivedFolder);
    }
}
