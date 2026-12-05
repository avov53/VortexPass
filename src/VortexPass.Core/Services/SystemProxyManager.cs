using Microsoft.Win32;

namespace VortexPass.Core.Services;

/// <summary>Owns only the AutoConfigURL value it writes, never the user's other proxy settings.</summary>
public sealed class SystemProxyManager
{
    private const string InternetSettings = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private readonly string _registryPath;
    private readonly Action _notify;
    private readonly string _backupPath;
    private readonly string _ownerPath;
    private string? _ownedPacUrl;

    public SystemProxyManager(string appDataDirectory) : this(appDataDirectory, InternetSettings, NotifyWindows) {}
    internal SystemProxyManager(string appDataDirectory,string registryPath,Action notify)
    {
        _registryPath=registryPath; _notify=notify;
        Directory.CreateDirectory(appDataDirectory);
        _backupPath = Path.Combine(appDataDirectory, "proxy-backup.txt");
        _ownerPath = Path.Combine(appDataDirectory, "proxy-owner.txt");
        if (File.Exists(_ownerPath)) _ownedPacUrl = File.ReadAllText(_ownerPath);
    }

    public void ApplyPac(Uri pacUrl)
    {
        EnsureCanApply();
        using var key = Registry.CurrentUser.CreateSubKey(_registryPath, writable: true);
        var existing = key.GetValue("AutoConfigURL") as string;
        if (_ownedPacUrl is null || !string.Equals(existing, _ownedPacUrl, StringComparison.OrdinalIgnoreCase))
            File.WriteAllText(_backupPath, existing ?? string.Empty);
        _ownedPacUrl = pacUrl.AbsoluteUri;
        File.WriteAllText(_ownerPath, _ownedPacUrl);
        key.SetValue("AutoConfigURL", _ownedPacUrl, RegistryValueKind.String);
        _notify();
    }
    public void EnsureCanApply()
    {
        using var key=Registry.CurrentUser.OpenSubKey(_registryPath);
        var pac=key?.GetValue("AutoConfigURL") as string;
        var manual=Convert.ToInt32(key?.GetValue("ProxyEnable")??0)==1;
        if(manual||!string.IsNullOrWhiteSpace(pac)&&!string.Equals(pac,_ownedPacUrl,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Уже настроен другой системный прокси/PAC. VortexPass не заменяет его автоматически. Отключите конфликтующий прокси и повторите подключение.");
    }

    public void RestoreIfOwned()
    {
        if (_ownedPacUrl is null) return;
        using var key = Registry.CurrentUser.CreateSubKey(_registryPath, writable: true);
        var current = key.GetValue("AutoConfigURL") as string;
        if (!string.Equals(current, _ownedPacUrl, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(_backupPath);
            File.Delete(_ownerPath);
            _ownedPacUrl = null;
            return;
        }
        // Older builds omitted the empty backup on the first install of a PAC.
        // EnsureCanApply permits taking ownership only when the previous PAC is empty.
        var previous = File.Exists(_backupPath) ? File.ReadAllText(_backupPath) : string.Empty;
        if (string.IsNullOrWhiteSpace(previous)) key.DeleteValue("AutoConfigURL", throwOnMissingValue: false);
        else key.SetValue("AutoConfigURL", previous, RegistryValueKind.String);
        File.Delete(_backupPath);
        File.Delete(_ownerPath);
        _ownedPacUrl = null;
        _notify();
    }

    private static void NotifyWindows()
    {
        // Notify both WinINet and applications watching the newer proxy-change
        // signal. Existing browser processes can then reload the versioned PAC
        // without requiring a restart.
        NativeMethods.InternetSetOption(IntPtr.Zero, 95, IntPtr.Zero, 0);
        NativeMethods.InternetSetOption(IntPtr.Zero, 39, IntPtr.Zero, 0);
        NativeMethods.InternetSetOption(IntPtr.Zero, 37, IntPtr.Zero, 0);
    }

    public bool IsOwnedPacApplied()
    {
        if (string.IsNullOrWhiteSpace(_ownedPacUrl)) return false;
        using var key = Registry.CurrentUser.OpenSubKey(_registryPath, writable: false);
        return string.Equals(key?.GetValue("AutoConfigURL") as string, _ownedPacUrl, StringComparison.OrdinalIgnoreCase);
    }

    private static class NativeMethods
    {
        [System.Runtime.InteropServices.DllImport("wininet.dll", SetLastError = true)]
        internal static extern bool InternetSetOption(IntPtr handle, int option, IntPtr buffer, int length);
    }
}
