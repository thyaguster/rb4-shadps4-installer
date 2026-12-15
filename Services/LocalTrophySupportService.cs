using System.Text;

namespace RB4ShadPS4Installer.Services;

internal static class LocalTrophySupportService
{
    internal static bool HasBundledLinkedContentCore() =>
        HasMarker(Path.Combine(AppContext.BaseDirectory, "Experimental", "keyboard-guitar", "shadPS4.exe"), "RB4_LINKED_CONTENT_V1") ||
        typeof(LocalTrophySupportService).Assembly.GetManifestResourceInfo("RB4.ExperimentalCore") is not null;

    public static bool Supports(string? executable) => HasMarker(executable, "RB4_LOCAL_TROPHIES_V1");
    internal static bool HasMarker(string? executable, string capability)
    {
        if (executable is null || !File.Exists(executable)) return false;
        var marker = Encoding.ASCII.GetBytes(capability);
        using var stream = File.OpenRead(executable);
        var buffer = new byte[65536 + marker.Length]; var carry = 0;
        int read;
        while ((read = stream.Read(buffer, carry, 65536)) > 0)
        {
            var length = read + carry;
            if (buffer.AsSpan(0, length).IndexOf(marker) >= 0) return true;
            carry = Math.Min(marker.Length - 1, length);
            buffer.AsSpan(length - carry, carry).CopyTo(buffer);
        }
        return false;
    }
    public static string Install(string executable, string requiredCapability = "RB4_LOCAL_TROPHIES_V1")
    {
        if (ShadPs4ProcessGuard.FindRunning().Count > 0) throw new InvalidOperationException("Close shadPS4 before installing the RB4 support core.");
        if (!Path.GetFileName(executable).Equals("shadPS4.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Select a standalone RB4 emulator core first.");
        var bundled = Path.Combine(AppContext.BaseDirectory, "Experimental", "keyboard-guitar", "shadPS4.exe");
        if (!HasMarker(bundled, requiredCapability))
        {
            using var payload = typeof(LocalTrophySupportService).Assembly.GetManifestResourceStream("RB4.ExperimentalCore");
            if (payload is not null)
            {
                var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RB4ShadPS4Installer", "tools", "experimental-core");
                Directory.CreateDirectory(directory);
                bundled = Path.Combine(directory, "shadPS4.exe");
                var temporaryPayload = bundled + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using (var output = File.Create(temporaryPayload)) payload.CopyTo(output);
                    File.Move(temporaryPayload, bundled, true);
                }
                finally { if (File.Exists(temporaryPayload)) File.Delete(temporaryPayload); }
            }
        }
        if (!HasMarker(bundled, requiredCapability)) throw new FileNotFoundException("This app build has no bundled core with the required RB4 support. Use the complete experimental RB4 build.");
        var backup = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RB4ShadPS4Installer", "emulator-backups", "trophies-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(backup); File.Copy(executable, Path.Combine(backup, "shadPS4.exe"));
        var temporary = executable + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.Copy(bundled, temporary); File.Move(temporary, executable, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        return backup;
    }
}
