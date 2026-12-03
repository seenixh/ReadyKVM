using System.Collections.ObjectModel;
using System.Globalization;
using ReadyKvm.Core.Security;
using ReadyKvm.Linux.Control;

namespace ReadyKvm.Linux.Gui.ViewModels;

/// <summary>The Security page: the security key, and the PCs paired or blocked.</summary>
internal sealed class SecurityViewModel : ViewModel
{
    private readonly MainViewModel _main;
    private ServiceStatus? _status;
    private IReadOnlyList<ApprovedStatus> _approved = [];
    private IReadOnlyList<BlockedStatus> _blocked = [];
    private string _otherKey = string.Empty;
    private bool _confirmingNewKey;
    private string? _keyNote;
    private int _noteNumber;

    public SecurityViewModel(MainViewModel main)
    {
        _main = main;
        CopyKeyCommand = main.Act(async () =>
        {
            await _main.Desktop.CopyTextAsync(SecurityKeyText);
            await ShowNoteAsync("Copied.");
        }, () => HasStatus);
        UseKeyCommand = main.Act(UseKeyAsync, () => HasStatus && SecurityKey.IsValid(_otherKey));
        AskNewKeyCommand = new Command(() => ConfirmingNewKey = true, () => HasStatus);
        CancelNewKeyCommand = new Command(() => ConfirmingNewKey = false);
        NewKeyCommand = main.Act(async () =>
        {
            if (await _main.SendAsync(new ControlRequest(ControlCommand.NewKey)))
            {
                ConfirmingNewKey = false;
                await ShowNoteAsync("This PC has a new key. Enter it on your other PCs.");
            }
        }, () => HasStatus);
    }

    public bool HasStatus => _status is not null;

    public string SecurityKeyText => _status?.SecurityKey ?? string.Empty;

    /// <summary>A short note after copying or changing the key.</summary>
    public string? KeyNote
    {
        get => _keyNote;
        private set
        {
            if (Set(ref _keyNote, value))
            {
                Raise(nameof(HasKeyNote));
            }
        }
    }

    public bool HasKeyNote => _keyNote is not null;

    public string OtherKey
    {
        get => _otherKey;
        set
        {
            if (Set(ref _otherKey, value ?? string.Empty))
            {
                UseKeyCommand.Refresh();
            }
        }
    }

    public bool ConfirmingNewKey
    {
        get => _confirmingNewKey;
        set
        {
            if (Set(ref _confirmingNewKey, value))
            {
                Raise(nameof(NotConfirmingNewKey));
            }
        }
    }

    public bool NotConfirmingNewKey => !_confirmingNewKey;

    public ObservableCollection<ApprovedItem> Approved { get; } = [];

    public bool HasApproved => Approved.Count > 0;

    public ObservableCollection<BlockedItem> Blocked { get; } = [];

    public bool HasBlocked => Blocked.Count > 0;

    public Command CopyKeyCommand { get; }

    public Command UseKeyCommand { get; }

    public Command AskNewKeyCommand { get; }

    public Command CancelNewKeyCommand { get; }

    public Command NewKeyCommand { get; }

    internal void Apply(ServiceStatus? status)
    {
        var before = _status;
        _status = status;
        var approved = status?.Approved ?? [];
        var blocked = status?.Blocked ?? [];
        var listsChanged = !approved.SequenceEqual(_approved) || !blocked.SequenceEqual(_blocked);
        if (listsChanged)
        {
            _approved = approved;
            _blocked = blocked;
            Approved.Clear();
            foreach (var a in approved.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                Approved.Add(new ApprovedItem(a, _main));
            }

            Blocked.Clear();
            foreach (var b in blocked.OrderBy(b => b.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                Blocked.Add(new BlockedItem(b, _main));
            }
        }

        if (listsChanged || before?.SecurityKey != status?.SecurityKey || (before is null) != (status is null))
        {
            if (status is null)
            {
                ConfirmingNewKey = false;
            }

            RaiseAll();
            CopyKeyCommand.Refresh();
            UseKeyCommand.Refresh();
            AskNewKeyCommand.Refresh();
            NewKeyCommand.Refresh();
        }
    }

    private async Task UseKeyAsync()
    {
        if (await _main.SendAsync(new ControlRequest(ControlCommand.SetKey) { Text = OtherKey }))
        {
            OtherKey = string.Empty;
            await ShowNoteAsync("This PC now uses that key.");
        }
    }

    private async Task ShowNoteAsync(string note)
    {
        var number = ++_noteNumber;
        KeyNote = note;
        await Task.Delay(TimeSpan.FromSeconds(4));
        if (number == _noteNumber)
        {
            KeyNote = null;
        }
    }
}

/// <summary>A PC paired with this one.</summary>
internal sealed class ApprovedItem(ApprovedStatus approved, MainViewModel main)
{
    public string Name => approved.Name;

    public string Detail => (approved.OwnKey ? "Paired with its own key" : "Approved") + " on "
        + approved.ApprovedUtc.ToLocalTime().ToString("d MMMM yyyy", CultureInfo.InvariantCulture);

    public Command ForgetCommand { get; } = main.Act(() => main.SendAsync(new ControlRequest(ControlCommand.Forget) { Peer = approved.Id }));
}

/// <summary>A PC this one refuses.</summary>
internal sealed class BlockedItem(BlockedStatus blocked, MainViewModel main)
{
    public string Name => blocked.Name;

    public Command UnblockCommand { get; } = main.Act(() => main.SendAsync(new ControlRequest(ControlCommand.Unblock) { Peer = blocked.Id }));
}
