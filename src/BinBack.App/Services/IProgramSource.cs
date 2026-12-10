using BinBack.Core.Model;
using BinBack.Core.Platform;

namespace BinBack.App.Services;

/// <summary>Result of one program list load: the session user it was read for and the full (unfiltered) list.</summary>
public sealed record ProgramSnapshot(SessionUser User, IReadOnlyList<InstalledProgram> Programs);

/// <summary>Seam between the program list UI and the blocking Core inventory (replaced by fakes in tests).</summary>
public interface IProgramSource
{
    /// <summary>Loads the complete program list off the calling (UI) thread.</summary>
    Task<ProgramSnapshot> LoadAsync();
}
