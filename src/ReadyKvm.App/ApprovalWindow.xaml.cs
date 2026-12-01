using System.Windows;
using ReadyKvm.Core.Net;

namespace ReadyKvm.App;

/// <summary>Asks the user whether a PC that arrived over the trusted network may connect.</summary>
public partial class ApprovalWindow : Window
{
    private readonly PeerManager _peers;
    private bool _decided;

    public ApprovalWindow(PendingApproval approval, PeerManager peers)
    {
        InitializeComponent();
        _peers = peers;
        Approval = approval;
        Fill(approval.PeerName, approval.Address, approval.Code);
    }

#if DEBUG
    /// <summary>Shows the prompt with sample text (design check, debug builds only).</summary>
    public void ShowPreview(string name, string address, string code)
    {
        Fill(name, address, code);
        Show();
    }
#endif

    private void Fill(string name, string address, string code)
    {
        PeerLine.Text = string.IsNullOrEmpty(address) ? name : $"{name} · {address}";
        Explanation.Text =
            $"{name} found this PC on your trusted network. If you allow it, it can use this PC's keyboard and mouse, " +
            "share the clipboard and send files. You only need to approve it once.";
        CodeText.Text = code;
        CodeHint.Text = $"{name} shows a code too. Allow only if both codes match. If they don't, something on the network is " +
                        "intercepting the connection: choose Block.";
    }

    public PendingApproval Approval { get; }

    /// <summary>Closes the prompt without a decision (the PC went away, or it was handled elsewhere).</summary>
    public void Dismiss()
    {
        _decided = true;
        Close();
    }

    private void Allow_Click(object sender, RoutedEventArgs e) => Decide(() => _peers.Approve(Approval.PeerId));

    private void NotNow_Click(object sender, RoutedEventArgs e) => Decide(() => _peers.Decline(Approval.PeerId, block: false));

    private void Block_Click(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(this,
            $"Block {Approval.PeerName}? It won't be able to connect to this PC until you unblock it under Network & security.",
            "Ready KVM", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (answer == MessageBoxResult.OK)
        {
            Decide(() => _peers.Decline(Approval.PeerId, block: true));
        }
    }

    private void Decide(Action action)
    {
        if (_decided)
        {
            return;
        }

        _decided = true;
        Task.Run(action); // approving does network and settings work; keep the UI responsive
        Close();
    }
}
