namespace ReadyKvm.Linux.Input.Capture;

/// <summary>
/// Which virtual machine this PC is, if it is one, as its firmware says (/sys/class/dmi/id). On GNOME it matters: a
/// virtual machine's mouse usually reports where the pointer is rather than how it moves, so the pointer stops at the
/// screen's edge and slides out of the virtual machine's window, and GNOME never sees it pushed past the edge.
/// </summary>
internal static class VirtualMachine
{
    private const string DmiDirectory = "/sys/class/dmi/id";

    /// <summary>"VMware", "VirtualBox", "QEMU", "Hyper-V", "Parallels" or "Xen", or null if this isn't a known one.</summary>
    public static string? Detect(Func<string, string?>? read = null)
    {
        read ??= ReadDmi;
        return Identify(read("sys_vendor"), read("product_name"));
    }

    internal static string? Identify(string? vendor, string? product)
    {
        bool Has(string? value, string text) => value?.Contains(text, StringComparison.OrdinalIgnoreCase) == true;

        if (Has(vendor, "VMware") || Has(product, "VMware"))
        {
            return "VMware";
        }

        if (Has(vendor, "innotek") || Has(product, "VirtualBox"))
        {
            return "VirtualBox";
        }

        if (Has(vendor, "QEMU") || Has(product, "KVM") || Has(product, "QEMU"))
        {
            return "QEMU";
        }

        if (Has(vendor, "Microsoft") && Has(product, "Virtual Machine"))
        {
            return "Hyper-V";
        }

        if (Has(vendor, "Parallels") || Has(product, "Parallels"))
        {
            return "Parallels";
        }

        return Has(vendor, "Xen") || Has(product, "HVM domU") ? "Xen" : null;
    }

    /// <summary>What to change in the virtual machine so GNOME sees the pointer pushed past an edge, or null.</summary>
    public static string? MouseHint(string? machine) => machine switch
    {
        null => null,
        "VMware" =>
            "This PC is a VMware virtual machine. GNOME only notices the pointer pushed past an edge when VMware sends " +
            "the mouse's movement rather than where the pointer is: in VMware Workstation, set Edit → Preferences → " +
            "Input → Optimize mouse for games to Always, then click in the virtual machine (Ctrl+Alt gives the mouse back).",
        "VirtualBox" =>
            "This PC is a VirtualBox virtual machine. GNOME only notices the pointer pushed past an edge when VirtualBox " +
            "sends the mouse's movement rather than where the pointer is: turn off Input → Mouse Integration in the " +
            "virtual machine's window (Host key+I), then click in it (the Host key gives the mouse back).",
        "QEMU" =>
            "This PC is a QEMU/KVM virtual machine. GNOME only notices the pointer pushed past an edge when the virtual " +
            "machine sends the mouse's movement rather than where the pointer is: remove its tablet device (in " +
            "virt-manager, the \"Tablet\" input), so it uses a plain mouse.",
        _ =>
            $"This PC is a {machine} virtual machine. GNOME only notices the pointer pushed past an edge when the " +
            "virtual machine sends the mouse's movement rather than where the pointer is: turn off its mouse " +
            "integration, if it has that setting.",
    };

    private static string? ReadDmi(string name)
    {
        try
        {
            var path = Path.Combine(DmiDirectory, name);
            return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
