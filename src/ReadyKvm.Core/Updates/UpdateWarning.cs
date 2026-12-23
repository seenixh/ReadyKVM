namespace ReadyKvm.Core.Updates;

/// <summary>
/// What installing an update right now would interrupt. It's said before the update goes in, and the user decides: Ready
/// KVM closes for it, so this PC loses its connection to the others.
/// </summary>
/// <param name="CutsOffCopy">Files are being copied, which starts over afterwards.</param>
public sealed record UpdateWarning(string Text, bool CutsOffCopy = false)
{
    public const string Title = "Update Ready KVM now? The connection will be lost.";
    public const string GoAhead = "Update now";
    public const string NotNow = "Not now";

    /// <summary>Said when the user agreed to nothing, but the update is already downloaded.</summary>
    public const string Downloaded = "The update is downloaded, but not installed. Click Download and install when you're ready.";

    /// <summary>Whether the user who went ahead after this warning needn't be asked again for <paramref name="later"/>.</summary>
    public bool Covers(UpdateWarning later) => CutsOffCopy || !later.CutsOffCopy;

    /// <summary>The warning for now, or null if the PCs aren't using each other.</summary>
    /// <param name="away">How long the connection is lost, e.g. "about a minute".</param>
    public static UpdateWarning? For(ReadyKvmHost host, string away)
    {
        var engine = host.Engine;
        Guid by = engine.ControlledBy, active = engine.ActiveMachine;
        return Write(
            by == Guid.Empty ? null : host.NameOf(by) ?? "Another PC",
            active == host.LocalId ? null : host.NameOf(active) ?? "another PC",
            host.Files.IsBusy || engine.IsReceivingDrag,
            away);
    }

    public static UpdateWarning? Write(string? usedBy, string? usedFromHere, bool copying, string away)
    {
        var closes = $"Updating closes Ready KVM on this PC, so it loses its connection to your other PCs for {away}.";
        var copy = "Files are being copied between your PCs. That's cut off too, and has to be started again.";
        return (usedBy, usedFromHere, copying) switch
        {
            ({ } name, _, _) => new UpdateWarning(
                $"{name} is using this PC right now. {closes} The pointer goes back to {name}, and you can come back here once the PCs have connected again by themselves."
                + (copying ? "\n\n" + copy : string.Empty), copying),
            (_, { } name, _) => new UpdateWarning(
                $"Your keyboard and mouse are on {name} right now. {closes} They come back to this PC, and the PCs connect again by themselves."
                + (copying ? "\n\n" + copy : string.Empty), copying),
            (_, _, true) => new UpdateWarning($"{closes} They connect again by themselves.\n\n{copy}", true),
            _ => null,
        };
    }
}
