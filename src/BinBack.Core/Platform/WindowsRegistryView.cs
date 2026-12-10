using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using BinBack.Core.Model;

namespace BinBack.Core.Platform;

/// <summary><see cref="IRegistryView"/> over the live Windows registry (64-bit or 32-bit view).</summary>
public sealed class WindowsRegistryView : IRegistryView
{
    public bool KeyExists(string path, RegArch view)
    {
        try
        {
            using var key = OpenKey(path, view, writable: false);
            return key is not null;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException)
        {
            return true; // exists, but not readable for this user (CanRead = false)
        }
    }

    public bool CanRead(string path, RegArch view)
    {
        try
        {
            using var key = OpenKey(path, view, writable: false);
            return key is not null;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public IReadOnlyList<string> GetSubKeyNames(string path, RegArch view)
    {
        try
        {
            using var key = OpenKey(path, view, writable: false);
            return key?.GetSubKeyNames() ?? [];
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return [];
        }
    }

    public IReadOnlyDictionary<string, object?> GetValues(string path, RegArch view)
    {
        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        RegistryKey? key;
        string[] names;
        try
        {
            key = OpenKey(path, view, writable: false);
            if (key is null)
                return result;
            names = key.GetValueNames();
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return result;
        }

        using (key)
        {
            foreach (var name in names)
            {
                try
                {
                    result[name] = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                }
                catch (Exception)
                {
                    result[name] = null; // a single unreadable/malformed value must not abort the whole read
                }
            }
        }

        return result;
    }

    public IReadOnlyDictionary<string, RegistryValueData> GetTypedValues(string path, RegArch view)
    {
        var result = new Dictionary<string, RegistryValueData>(StringComparer.OrdinalIgnoreCase);
        // M2: unlike GetValues, open/enumeration failures of an existing key propagate (never "empty = complete")
        using var key = OpenKey(path, view, writable: false);
        if (key is null)
            return result;
        foreach (var name in key.GetValueNames())
        {
            try
            {
                var kind = key.GetValueKind(name);
                var data = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                result[name] = kind == RegistryValueKind.Unknown || data is null
                    ? new RegistryValueData(RegistryValueKind.Unknown, null)
                    : new RegistryValueData(kind, data);
            }
            catch (Exception)
            {
                result[name] = new RegistryValueData(RegistryValueKind.Unknown, null); // backup: item not complete
            }
        }
        return result;
    }

    public IReadOnlyList<string> GetSubKeyNamesOrThrow(string path, RegArch view)
    {
        using var key = OpenKey(path, view, writable: false);
        return key?.GetSubKeyNames() ?? [];
    }

    public void CreateKey(string path, RegArch view)
    {
        var (hive, subPath) = Parse(path);
        if (subPath.Length == 0)
            return; // a hive root always exists

        using var baseKey = RegistryKey.OpenBaseKey(hive, ToRegistryView(view));
        using var created = baseKey.CreateSubKey(subPath, writable: false);
    }

    public void SetValue(string path, string name, RegistryValueKind kind, object data, RegArch view)
    {
        if (kind == RegistryValueKind.Unknown)
            throw new ArgumentException("A concrete registry value kind is required.", nameof(kind));

        using var key = OpenKey(path, view, writable: true)
                        ?? throw new IOException($"Registry key not found: '{path}'.");
        key.SetValue(name, data, kind);
    }

    /// <remarks>
    /// R44: unlike <c>RegDeleteTree</c>/<see cref="RegistryKey.DeleteSubKeyTree(string)"/> (which open subkeys by name and
    /// thereby follow registry symbolic links — a user-writable key could link to <c>HKLM\SYSTEM\…</c>), every key of
    /// the tree is opened relative to its parent handle with <c>REG_OPTION_OPEN_LINK</c> and deleted bottom-up through
    /// its own handle (<c>NtDeleteKey</c>); a link is deleted as the link itself.
    /// </remarks>
    public void DeleteKeyTree(string path, RegArch view)
    {
        var (hive, subPath) = Parse(path);
        if (subPath.Length == 0)
            throw new ArgumentException($"Refusing to delete a registry hive root: '{path}'.", nameof(path));

        using var key = OpenNoFollow(hive, subPath, view, KeyRead | Delete);
        if (key is not null)
            DeleteTree(key, path, view);
    }

    public void DeleteKey(string path, RegArch view)
    {
        var (hive, subPath) = Parse(path);
        if (subPath.Length == 0)
            throw new ArgumentException($"Refusing to delete a registry hive root: '{path}'.", nameof(path));

        using var key = OpenNoFollow(hive, subPath, view, KeyRead | Delete);
        if (key is null)
            return;
        if (!IsLinkKey(key, path) && key.SubKeyCount > 0)
            throw new IOException($"Registry key '{path}' has subkeys and is not deleted.");
        DeleteByHandle(key, path); // NtDeleteKey itself also refuses a key that has subkeys by now
    }

    public void DeleteValue(string path, string name, RegArch view)
    {
        var (hive, subPath) = Parse(path);
        if (subPath.Length == 0)
        {
            using var root = RegistryKey.OpenBaseKey(hive, ToRegistryView(view));
            root.DeleteValue(name, throwOnMissingValue: false);
            return;
        }

        using var key = OpenNoFollow(hive, subPath, view, KeyQueryValue | KeySetValue);
        if (key is null)
            return;
        if (IsLinkKey(key, path))
            throw new IOException($"Registry key '{path}' is a symbolic link; the value is not deleted.");
        key.DeleteValue(name, throwOnMissingValue: false);
    }

    public bool IsLink(string path, RegArch view)
    {
        var (hive, subPath) = Parse(path);
        if (subPath.Length == 0)
            return false;
        using var key = OpenNoFollow(hive, subPath, view, KeyQueryValue);
        return key is not null && IsLinkKey(key, path);
    }

    /// <summary>Deletes the opened key's subtree bottom-up, then the key; links are deleted as links, never descended.</summary>
    private static void DeleteTree(RegistryKey key, string path, RegArch view)
    {
        if (!IsLinkKey(key, path))
        {
            foreach (var name in key.GetSubKeyNames())
            {
                using var child = OpenRelative(key.Handle, name, view, KeyRead | Delete);
                if (child is not null)
                    DeleteTree(child, $@"{path}\{name}", view);
            }
        }
        DeleteByHandle(key, path);
    }

    /// <summary>
    /// Opens the key at <paramref name="subPath"/>: the keys above it by path (links there are followed, as for every
    /// open — e.g. <c>CurrentControlSet</c>), the key itself relative to its parent with <c>REG_OPTION_OPEN_LINK</c>, so a
    /// link is opened as the link. Null if the parent or the key is missing.
    /// </summary>
    private static RegistryKey? OpenNoFollow(RegistryHive hive, string subPath, RegArch view, int access)
    {
        var split = subPath.LastIndexOf('\\');
        if (split < 0)
            return OpenRelative(new SafeRegistryHandle(PredefinedKey(hive), ownsHandle: false), subPath, view, access);

        using var baseKey = RegistryKey.OpenBaseKey(hive, ToRegistryView(view));
        using var parent = baseKey.OpenSubKey(subPath[..split], writable: false);
        return parent is null ? null : OpenRelative(parent.Handle, subPath[(split + 1)..], view, access);
    }

    /// <summary>One key below <paramref name="parent"/>, opened without following it; null if missing.</summary>
    private static RegistryKey? OpenRelative(SafeRegistryHandle parent, string name, RegArch view, int access)
    {
        var error = RegOpenKeyExW(parent, name, RegOptionOpenLink, access | (view == RegArch.X86 ? KeyWow6432 : KeyWow6464),
            out var handle);
        if (error == 0)
            return RegistryKey.FromHandle(handle, ToRegistryView(view));
        handle.Dispose();
        return error switch
        {
            ErrorFileNotFound => null,
            ErrorAccessDenied => throw new UnauthorizedAccessException($"Access denied: registry key '{name}'."),
            _ => throw new IOException($"Registry key '{name}' cannot be opened: {new Win32Exception(error).Message}",
                unchecked((int)0x80070000 | error)),
        };
    }

    /// <summary>The key's own flags (<c>NtQueryKey(KeyFlagsInformation)</c>): <c>REG_FLAG_LINK</c>. Throws if unreadable.</summary>
    private static bool IsLinkKey(RegistryKey key, string path)
    {
        var status = NtQueryKey(key.Handle, KeyFlagsInformation, out var info, Marshal.SizeOf<KEY_FLAGS_INFORMATION>(), out _);
        if (status < 0)
            throw new IOException($"Registry key flags of '{path}' cannot be read (NTSTATUS 0x{status:X8}).");
        return (info.KeyFlags & RegFlagLink) != 0;
    }

    private static void DeleteByHandle(RegistryKey key, string path)
    {
        var status = NtDeleteKey(key.Handle);
        if (status >= 0)
            return;
        var error = RtlNtStatusToDosError(status);
        if (error == ErrorAccessDenied)
            throw new UnauthorizedAccessException($"Access denied: registry key '{path}' cannot be deleted.");
        throw new IOException($"Registry key '{path}' cannot be deleted: {new Win32Exception(error).Message}",
            unchecked((int)0x80070000 | error));
    }

    private static IntPtr PredefinedKey(RegistryHive hive) => hive switch
    {
        RegistryHive.ClassesRoot => unchecked((IntPtr)(int)0x80000000),
        RegistryHive.CurrentUser => unchecked((IntPtr)(int)0x80000001),
        RegistryHive.LocalMachine => unchecked((IntPtr)(int)0x80000002),
        RegistryHive.Users => unchecked((IntPtr)(int)0x80000003),
        _ => throw new ArgumentOutOfRangeException(nameof(hive)),
    };

    private const int KeyQueryValue = 0x0001;
    private const int KeySetValue = 0x0002;
    private const int KeyRead = 0x20019;
    private const int Delete = 0x10000;
    private const int KeyWow6464 = 0x0100;
    private const int KeyWow6432 = 0x0200;
    private const uint RegOptionOpenLink = 0x8;
    private const int KeyFlagsInformation = 5;
    private const uint RegFlagLink = 0x2;
    private const int ErrorFileNotFound = 2;
    private const int ErrorAccessDenied = 5;

    [StructLayout(LayoutKind.Sequential)]
    private struct KEY_FLAGS_INFORMATION
    {
        public uint Wow64Flags;
        public uint KeyFlags;
        public uint ControlFlags;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyExW(SafeRegistryHandle key, string subKey, uint options, int samDesired,
        out SafeRegistryHandle result);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryKey(SafeRegistryHandle key, int keyInformationClass, out KEY_FLAGS_INFORMATION info,
        int length, out int resultLength);

    [DllImport("ntdll.dll")]
    private static extern int NtDeleteKey(SafeRegistryHandle key);

    [DllImport("ntdll.dll")]
    private static extern int RtlNtStatusToDosError(int status);

    private static RegistryKey? OpenKey(string path, RegArch view, bool writable)
    {
        var (hive, subPath) = Parse(path);
        var baseKey = RegistryKey.OpenBaseKey(hive, ToRegistryView(view));
        if (subPath.Length == 0)
            return baseKey;

        using (baseKey)
            return baseKey.OpenSubKey(subPath, writable);
    }

    private static RegistryView ToRegistryView(RegArch view) =>
        view == RegArch.X86 ? RegistryView.Registry32 : RegistryView.Registry64;

    private static (RegistryHive Hive, string SubPath) Parse(string path)
    {
        var trimmed = path.Trim('\\'); // M4: separators only; key names may start or end with spaces
        var sep = trimmed.IndexOf('\\');
        var hiveName = sep < 0 ? trimmed : trimmed[..sep];
        var subPath = sep < 0 ? "" : trimmed[(sep + 1)..];

        var hive = hiveName.ToUpperInvariant() switch
        {
            "HKLM" => RegistryHive.LocalMachine,
            "HKCU" => RegistryHive.CurrentUser,
            "HKU" => RegistryHive.Users,
            "HKCR" => RegistryHive.ClassesRoot,
            _ => throw new ArgumentException($"Unsupported registry hive prefix in '{path}'.", nameof(path)),
        };
        return (hive, subPath);
    }
}
