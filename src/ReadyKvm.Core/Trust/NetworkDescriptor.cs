namespace ReadyKvm.Core.Trust;

/// <summary>
/// A network this PC is connected to. On Windows, <see cref="Name"/> is the network profile name. Windows gives
/// the same profile to every connection that reaches the same router, so a wired connection can carry the
/// router's Wi-Fi name. <see cref="Via"/> says which adapter(s) actually connect to it.
/// </summary>
public sealed record NetworkDescriptor(string Id, string Name, string? Via = null, string? Category = null);
