using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace Soda.Installation;

// Only the volume is selectable. Never accept an arbitrary registry or command-line path.
public sealed class ManagedInstallLocation
{
    public const string Scanner = "Scanner";
    public const string QuickRead = "AssetQuickRead";
    private readonly string product;
    private readonly string local;
    private readonly string userFolder;
    private string? chosen;
    private const string Uninstall = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\SodaTerminal";

    public ManagedInstallLocation(string product)
    {
        if (product != Scanner && product != QuickRead) throw new ArgumentException(nameof(product));
        this.product = product;
        local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SodaTerminal", product);
        if (!OperatingSystem.IsWindows()) { userFolder = ""; return; }
        using var identity = WindowsIdentity.GetCurrent();
        var id = identity.User?.Value ?? throw new InvalidOperationException("windows_user_required");
        userFolder = "SodaTerminal-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..12];
    }

    private string? Registered()
    {
        if (!OperatingSystem.IsWindows()) return null;
        using var key = Registry.CurrentUser.OpenSubKey(Uninstall + product);
        return key?.GetValue("InstallLocation", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
    }

    internal string OnDrive(string drive)
    {
        if (drive.Length != 3 || !char.IsAsciiLetter(drive[0]) || drive[1..] != @":\")
            throw new ArgumentException("fixed_drive_required");
        return string.Equals(Path.GetPathRoot(local), drive, StringComparison.OrdinalIgnoreCase)
            ? local : Path.Combine(drive, userFolder, product);
    }

    internal string Resolve(string? registered)
    {
        if (string.IsNullOrWhiteSpace(registered)) return local;
        if (registered.Length >= 3 && char.IsAsciiLetter(registered[0]) && registered[1..3] == @":\"
            && string.Equals(registered, OnDrive(registered[..3]), StringComparison.OrdinalIgnoreCase))
            return registered;
        // Existing registration checks reject a foreign owner before installing/removing files.
        return local;
    }

    public string Root => chosen ?? Resolve(Registered());

    public IEnumerable<string> Choices(bool existing)
    {
        var current = Root;
        yield return current;
        if (existing || Registered() != null || !OperatingSystem.IsWindows()) yield break;
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (!IsCandidate(drive) || drive.Name.Equals(Path.GetPathRoot(local), StringComparison.OrdinalIgnoreCase)) continue;
            yield return OnDrive(drive.Name);
        }
    }

    private static bool IsCandidate(DriveInfo drive)
    {
        try { return drive.DriveType == DriveType.Fixed && drive.IsReady && drive.DriveFormat == "NTFS"; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    public void SelectFirstInstall(string root)
    {
        if (Registered() != null || !Choices(false).Contains(root, StringComparer.OrdinalIgnoreCase))
            throw new IOException("managed_install_root_required");
        chosen = root;
    }
}
