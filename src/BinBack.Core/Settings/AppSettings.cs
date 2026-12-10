using System.Text.Json;

namespace BinBack.Core.Settings;

/// <summary>
/// User settings (Task 16), stored as JSON in <c>%ProgramData%\BinBack\settings.json</c> by
/// <see cref="ISettingsStore"/>. Every setting defaults to off.
/// </summary>
public sealed record AppSettings
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    /// <summary>The settings used when no (valid, trusted) file exists.</summary>
    public static AppSettings Default { get; } = new();

    /// <summary>Create a restore point before uninstall/forced removal (spec §7.2 step 2).</summary>
    public bool CreateRestorePoint { get; init; }

    /// <summary>Default of the "Still deinstallieren" option in the confirmation dialog.</summary>
    public bool SilentByDefault { get; init; }

    public string Serialize() => JsonSerializer.Serialize(this, Options);

    /// <summary>Null if the text is not a JSON object with boolean settings (unknown properties are ignored).</summary>
    public static AppSettings? Deserialize(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<AppSettings>(json, Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
