using Microsoft.Win32;
using BinBack.Core.Model;
using BinBack.Core.Platform;

namespace BinBack.Core.Tests.Fakes;

/// <summary>
/// In-memory <see cref="IRegistryView"/>. Keys, paths and value names are case-insensitive;
/// the X64 and X86 views are separate stores. Setting a value or adding a key creates all parent keys.
/// Mirrors <c>WindowsRegistryView</c>: only HKLM/HKCU/HKU/HKCR prefixes are accepted, a bare hive root
/// cannot be deleted, and keys added via <see cref="AddUnreadableKey"/> behave like access-denied keys
/// (reads empty, writes throw <see cref="UnauthorizedAccessException"/>).
/// <para>
/// Value kinds: values set via the helper <see cref="SetValue(string,string,object?,RegArch)"/> get their kind from
/// the CLR type (string → String, int → DWord, long → QWord, byte[] → Binary, string[] → MultiString, null/other →
/// Unknown); the interface <see cref="SetValue(string,string,RegistryValueKind,object,RegArch)"/> stores the given
/// kind and, like the real registry, requires an existing key.
/// </para>
/// <para>
/// Deleting: like the real registry, a tree containing an unreadable key, or a value of an unreadable key, cannot be
/// deleted (<see cref="UnauthorizedAccessException"/>, nothing deleted). Keys marked with <see cref="AddLink"/> are
/// registry symbolic links for <see cref="IsLink"/>; <see cref="FailLinkCheck"/> makes <see cref="IsLink"/> throw.
/// Deletions are written to <see cref="Log"/> (<c>key &lt;path&gt;</c>, <c>value &lt;path&gt; [&lt;name&gt;]</c>).
/// </para>
/// </summary>
public sealed class FakeRegistryView : IRegistryView
{
    private static readonly string[] Hives = ["HKLM", "HKCU", "HKU", "HKCR"];

    private readonly HashSet<string> _links = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _failingLinkChecks = new(StringComparer.OrdinalIgnoreCase);

    public List<string>? Log { get; set; }

    /// <summary>Marks an existing or future key as a registry symbolic link (X64 view).</summary>
    public FakeRegistryView AddLink(string path)
    {
        _links.Add(Normalize(path));
        return this;
    }

    /// <summary><see cref="IsLink"/> throws <see cref="IOException"/> for this key.</summary>
    public FakeRegistryView FailLinkCheck(string path)
    {
        _failingLinkChecks.Add(Normalize(path));
        return this;
    }

    public bool IsLink(string path, RegArch view)
    {
        var key = Normalize(path);
        if (_failingLinkChecks.Contains(key))
            throw new IOException($"fake: link check of '{path}' failed");
        return view == RegArch.X64 && _links.Contains(key);
    }

    private readonly record struct Entry(object? Data, RegistryValueKind? Kind);

    private readonly Dictionary<RegArch, Dictionary<string, Dictionary<string, Entry>>> _stores = new()
    {
        [RegArch.X64] = new(StringComparer.OrdinalIgnoreCase),
        [RegArch.X86] = new(StringComparer.OrdinalIgnoreCase),
    };

    private readonly Dictionary<RegArch, HashSet<string>> _unreadable = new()
    {
        [RegArch.X64] = new(StringComparer.OrdinalIgnoreCase),
        [RegArch.X86] = new(StringComparer.OrdinalIgnoreCase),
    };

    private readonly Dictionary<RegArch, HashSet<string>> _failingValueReads = new()
    {
        [RegArch.X64] = new(StringComparer.OrdinalIgnoreCase),
        [RegArch.X86] = new(StringComparer.OrdinalIgnoreCase),
    };

    public FakeRegistryView AddKey(string path, RegArch view = RegArch.X64)
    {
        var store = _stores[view];
        var segments = Normalize(path).Split('\\');
        for (var i = 1; i <= segments.Length; i++)
        {
            var current = string.Join('\\', segments[..i]);
            if (!store.ContainsKey(current))
                store[current] = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        }
        return this;
    }

    /// <summary>Adds a key that exists but cannot be read (access denied): KeyExists true, CanRead false, reads empty.</summary>
    public FakeRegistryView AddUnreadableKey(string path, RegArch view = RegArch.X64)
    {
        AddKey(path, view);
        _unreadable[view].Add(Normalize(path));
        return this;
    }

    /// <summary>Test helper: sets a value (kind inferred from the CLR type), creating the key and its parents.</summary>
    public FakeRegistryView SetValue(string path, string name, object? value, RegArch view = RegArch.X64)
    {
        AddKey(path, view);
        _stores[view][Normalize(path)][name] = new Entry(value, null);
        return this;
    }

    /// <summary>Runs at the start of every <see cref="KeyExists"/> call (e.g. to let a key vanish after some polls).</summary>
    public Action<string, RegArch>? BeforeKeyExists { get; set; }

    public bool KeyExists(string path, RegArch view)
    {
        BeforeKeyExists?.Invoke(path, view);
        return _stores[view].ContainsKey(Normalize(path));
    }

    public bool CanRead(string path, RegArch view)
    {
        var key = Normalize(path);
        return _stores[view].ContainsKey(key) && !_unreadable[view].Contains(key);
    }

    private readonly Dictionary<RegArch, HashSet<string>> _failingSubKeyReads = new()
    {
        [RegArch.X64] = new(StringComparer.OrdinalIgnoreCase),
        [RegArch.X86] = new(StringComparer.OrdinalIgnoreCase),
    };

    public IReadOnlyList<string> GetSubKeyNames(string path, RegArch view)
    {
        if (!CanRead(path, view) || _failingSubKeyReads[view].Contains(Normalize(path)))
            return [];

        var prefix = Normalize(path) + "\\";
        return _stores[view].Keys
            .Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && k.IndexOf('\\', prefix.Length) < 0)
            .Select(k => k[prefix.Length..])
            .ToList();
    }

    public IReadOnlyDictionary<string, object?> GetValues(string path, RegArch view) =>
        CanRead(path, view)
            ? _stores[view][Normalize(path)].ToDictionary(e => e.Key, e => e.Value.Data, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Like the real view: missing key → empty; unreadable key → <see cref="UnauthorizedAccessException"/>; key added via
    /// <see cref="FailValueReads"/> → <see cref="IOException"/> although <see cref="CanRead"/> is true.
    /// </summary>
    public IReadOnlyDictionary<string, RegistryValueData> GetTypedValues(string path, RegArch view)
    {
        var key = Normalize(path);
        if (!_stores[view].TryGetValue(key, out var values))
            return new Dictionary<string, RegistryValueData>(StringComparer.OrdinalIgnoreCase);
        if (_unreadable[view].Contains(key))
            throw new UnauthorizedAccessException($"Access denied: '{path}'.");
        if (_failingValueReads[view].Contains(key))
            throw new IOException($"Values of '{path}' cannot be read.");
        return values.ToDictionary(
            e => e.Key, e => new RegistryValueData(e.Value.Kind ?? InferKind(e.Value.Data), e.Value.Data),
            StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Like the real view: missing key → empty; unreadable key → <see cref="UnauthorizedAccessException"/>; key added via
    /// <see cref="FailSubKeyReads"/> → <see cref="IOException"/> although <see cref="CanRead"/> is true.
    /// </summary>
    public IReadOnlyList<string> GetSubKeyNamesOrThrow(string path, RegArch view)
    {
        var key = Normalize(path);
        if (!_stores[view].ContainsKey(key))
            return [];
        if (_unreadable[view].Contains(key))
            throw new UnauthorizedAccessException($"Access denied: '{path}'.");
        if (_failingSubKeyReads[view].Contains(key))
            throw new IOException($"Subkeys of '{path}' cannot be enumerated.");
        return GetSubKeyNames(path, view);
    }

    /// <summary>The key opens (CanRead true) but enumerating its subkeys fails; <see cref="GetSubKeyNames"/> stays empty.</summary>
    public FakeRegistryView FailSubKeyReads(string path, RegArch view = RegArch.X64)
    {
        AddKey(path, view);
        _failingSubKeyReads[view].Add(Normalize(path));
        return this;
    }

    /// <summary>The key opens (CanRead true) but reading its values fails (M2).</summary>
    public FakeRegistryView FailValueReads(string path, RegArch view = RegArch.X64)
    {
        AddKey(path, view);
        _failingValueReads[view].Add(Normalize(path));
        return this;
    }

    public void CreateKey(string path, RegArch view)
    {
        if (_unreadable[view].Contains(Normalize(path)))
            throw new UnauthorizedAccessException($"Access denied: '{path}'.");
        AddKey(path, view);
    }

    public void SetValue(string path, string name, RegistryValueKind kind, object data, RegArch view)
    {
        var key = Normalize(path);
        if (!_stores[view].TryGetValue(key, out var values))
            throw new IOException($"Registry key not found: '{path}'.");
        if (_unreadable[view].Contains(key))
            throw new UnauthorizedAccessException($"Access denied: '{path}'.");
        var valid = kind switch
        {
            RegistryValueKind.String or RegistryValueKind.ExpandString => data is string,
            RegistryValueKind.DWord => data is int,
            RegistryValueKind.QWord => data is long,
            RegistryValueKind.Binary or RegistryValueKind.None => data is byte[],
            RegistryValueKind.MultiString => data is string[],
            _ => false,
        };
        if (!valid)
            throw new ArgumentException($"Data of type {data.GetType().Name} does not fit {kind}.", nameof(data));
        values[name] = new Entry(data, kind);
    }

    public void DeleteKeyTree(string path, RegArch view)
    {
        var key = Normalize(path);
        if (!key.Contains('\\'))
            throw new ArgumentException($"Refusing to delete a registry hive root: '{path}'.", nameof(path));

        var prefix = key + "\\";
        bool InTree(string k) => k.Equals(key, StringComparison.OrdinalIgnoreCase)
                                 || k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);

        var store = _stores[view];
        if (_unreadable[view].Any(InTree))
            throw new UnauthorizedAccessException($"Access denied: '{path}'.");
        Log?.Add($"key {path}");
        foreach (var k in store.Keys.Where(InTree).ToList())
            store.Remove(k);
    }

    public void DeleteKey(string path, RegArch view)
    {
        var key = Normalize(path);
        if (!key.Contains('\\'))
            throw new ArgumentException($"Refusing to delete a registry hive root: '{path}'.", nameof(path));
        if (!_stores[view].ContainsKey(key))
            return;
        if (_unreadable[view].Contains(key))
            throw new UnauthorizedAccessException($"Access denied: '{path}'.");
        if (_stores[view].Keys.Any(k => k.StartsWith(key + "\\", StringComparison.OrdinalIgnoreCase)))
            throw new IOException($"Registry key '{path}' has subkeys.");
        Log?.Add($"key {path}");
        _stores[view].Remove(key);
    }

    public void DeleteValue(string path, string name, RegArch view)
    {
        var key = Normalize(path);
        if (!_stores[view].TryGetValue(key, out var values))
            return;
        if (_unreadable[view].Contains(key))
            throw new UnauthorizedAccessException($"Access denied: '{path}'.");
        Log?.Add($"value {path} [{name}]");
        values.Remove(name);
    }

    private static RegistryValueKind InferKind(object? data) => data switch
    {
        string => RegistryValueKind.String,
        int => RegistryValueKind.DWord,
        long => RegistryValueKind.QWord,
        byte[] => RegistryValueKind.Binary,
        string[] => RegistryValueKind.MultiString,
        _ => RegistryValueKind.Unknown,
    };

    private static string Normalize(string path)
    {
        var trimmed = path.Trim('\\'); // M4: separators only; key names may start or end with spaces
        var sep = trimmed.IndexOf('\\');
        var hive = sep < 0 ? trimmed : trimmed[..sep];
        if (!Hives.Contains(hive, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException($"Unsupported registry hive prefix in '{path}'.", nameof(path));
        return trimmed;
    }
}
