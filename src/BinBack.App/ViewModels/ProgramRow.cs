using System.Globalization;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using BinBack.App.Resources;
using BinBack.Core.Model;

namespace BinBack.App.ViewModels;

/// <summary>One line of the program list (spec §7.1): an <see cref="InstalledProgram"/> plus UI state.</summary>
public sealed partial class ProgramRow : ObservableObject
{
    /// <param name="program">The inventory entry.</param>
    /// <param name="blockedReason">
    /// Why uninstall and forced removal are blocked for this row (foreign-admin case), or null if they are not.
    /// </param>
    public ProgramRow(InstalledProgram program, string? blockedReason)
    {
        ArgumentNullException.ThrowIfNull(program);
        Program = program;
        BlockedReason = blockedReason;
    }

    public InstalledProgram Program { get; }

    /// <summary>Icon from <c>DisplayIcon</c>; null = the view shows the default glyph. Set after loading (off-thread).</summary>
    [ObservableProperty]
    public partial ImageSource? Icon { get; set; }

    public string? BlockedReason { get; }

    public bool IsBlocked => BlockedReason is not null;

    public bool IsBroken => Program.IsBroken;

    /// <summary>Normal uninstall: not for orphans (their uninstaller is gone) and not when blocked.</summary>
    public bool CanUninstall => !IsBroken && !IsBlocked;

    /// <summary>
    /// Forced removal from the list (R63, spec §7.4): only for broken entries that are not blocked — the only action for
    /// orphans. Intact programs are uninstalled first; if that fails, the flow offers forced removal (AskForce).
    /// </summary>
    public bool CanForce => IsBroken && !IsBlocked;

    /// <summary>Hidden unless "show system entries": system components and patches/updates (<c>ParentKeyName</c>).</summary>
    public bool IsSystemEntry => Program.IsSystemComponent || Program.HasParent;

    public string Name => Program.DisplayName;

    public string Publisher => Program.Publisher ?? "";

    public string Version => Program.Version ?? "";

    /// <summary>Sort key of the size column (KB; null = unknown).</summary>
    public long? SizeKb => Program.EstimatedSizeKb;

    public string SizeText => FormatSize(Program.EstimatedSizeKb);

    /// <summary>Sort key of the date column.</summary>
    public DateOnly? InstallDate => Program.InstallDate;

    public string DateText => Program.InstallDate?.ToString("d", CultureInfo.CurrentCulture) ?? "";

    public string KindText => Program.Kind switch
    {
        ProgramKind.Msi => Strings.Kind_Msi,
        ProgramKind.Exe => Strings.Kind_Exe,
        _ => Strings.Kind_Store,
    };

    public string ArchText => Program.Arch == RegArch.X86 ? Strings.Arch_X86 : Strings.Arch_X64;

    /// <summary>"ok" / "defekt" / "gesperrt" (blocked wins: no action is possible then).</summary>
    public string StateText => IsBlocked ? Strings.State_Blocked : IsBroken ? Strings.State_Broken : Strings.State_Ok;

    /// <summary>Detail line "Version · Typ · Architektur · Zustand" (empty parts left out).</summary>
    public string SummaryText =>
        string.Join(" · ", new[] { Version, KindText, ArchText, StateText }.Where(s => s.Length > 0));

    /// <summary>Display names of the bundles this entry is chained into (spec §7.1 "gehört zu"); null if none.</summary>
    public string? BelongsTo { get; internal set; }

    /// <summary>Display names (or product codes) of the MSI packages chained into this bundle; null if none.</summary>
    public string? ChainedPackages { get; internal set; }

    internal static string FormatSize(long? kilobytes)
    {
        if (kilobytes is not { } kb || kb <= 0)
            return "";

        var culture = CultureInfo.CurrentCulture;
        return kb switch
        {
            < 1024 => string.Format(culture, "{0} KB", kb),
            < 1024 * 1024 => string.Format(culture, "{0:0.#} MB", kb / 1024d),
            _ => string.Format(culture, "{0:0.##} GB", kb / (1024d * 1024d)),
        };
    }
}
