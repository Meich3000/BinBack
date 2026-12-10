using CommunityToolkit.Mvvm.ComponentModel;
using BinBack.App.Resources;
using BinBack.App.Services;
using BinBack.Core.Model;

namespace BinBack.App.ViewModels;

/// <summary>One finding on the leftovers page (spec §7.3 "Darstellung": path, size, rating, reason, check box).</summary>
public sealed partial class LeftoverRow : ObservableObject
{
    private bool _isSelected;

    public LeftoverRow(Leftover item)
    {
        ArgumentNullException.ThrowIfNull(item);
        Item = item;
        IsSelectable = item.Kind != LeftoverKind.InfoOnly && !item.Protected && !item.Locked;
        _isSelected = IsSelectable && item.Confidence is Confidence.Safe or Confidence.Likely;
    }

    public Leftover Item { get; }

    /// <summary>False for protected, locked and info-only findings: they can never be selected, not even manually.</summary>
    public bool IsSelectable { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value && IsSelectable);
    }

    /// <summary>Path; a value finding as <c>Key [Name]</c> (default value <c>[@]</c>).</summary>
    public string DisplayPath => Item.ValueName is null
        ? Item.Path
        : $"{Item.Path} [{(Item.ValueName.Length == 0 ? "@" : Item.ValueName)}]";

    public string SizeText => Item.SizeBytes is { } bytes and > 0
        ? ProgramRow.FormatSize(Math.Max(1, (bytes + 1023) / 1024))
        : "";

    public string ConfidenceText => Item.Kind == LeftoverKind.InfoOnly
        ? ""
        : Item.Confidence switch
        {
            Confidence.Safe => Strings.Confidence_Safe,
            Confidence.Likely => Strings.Confidence_Likely,
            _ => Strings.Confidence_Unsafe,
        };

    public string ReasonText => ReasonTexts.For(Item.ReasonKey);

    /// <summary>Why the finding cannot be selected; null if it can.</summary>
    public string? StateText =>
        Item.Kind == LeftoverKind.InfoOnly ? Strings.Leftover_InfoOnly
        : Item.Protected ? Strings.Leftover_Protected
        : Item.Locked ? Strings.Leftover_Locked
        : null;

    /// <summary>Outcome after deleting ("Entfernt", "Wird beim Neustart entfernt", error text); null before.</summary>
    [ObservableProperty]
    public partial string? ResultText { get; set; }

    [ObservableProperty]
    public partial bool HasError { get; set; }
}

/// <summary>A group of the leftovers page (Registry; Dateien und Ordner; Dienste und Aufgaben; Verknüpfungen; Nur zur Info).</summary>
public sealed record LeftoverGroup(string Title, IReadOnlyList<LeftoverRow> Rows);
