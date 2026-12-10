using BinBack.Core.Model;

namespace BinBack.App.Services;

/// <summary>One line of the detail area's value list: name, registry type (empty for package fields), data as text.</summary>
public sealed record DetailValue(string Name, string Kind, string Data);

/// <summary>All registry values of a program's Uninstall key (spec §7.1 detail area).</summary>
public interface IProgramDetailsSource
{
    /// <summary>
    /// The values of <see cref="InstalledProgram.RegistryKeyPath"/> (view <see cref="InstalledProgram.Arch"/>), sorted by
    /// name, the default value first. Read-only. Blocking: call off the UI thread. Throws if the key cannot be read
    /// (an unreadable key is never shown as empty).
    /// </summary>
    IReadOnlyList<DetailValue> Load(InstalledProgram program);
}
