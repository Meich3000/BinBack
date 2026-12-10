using BinBack.Core.Model;

namespace BinBack.Core.Inventory;

/// <summary>Installed Store (MSIX/AppX) packages of one user.</summary>
public interface IStoreAppSource
{
    /// <summary>
    /// All packages registered for the user with SID <paramref name="userSid"/> as <see cref="ProgramKind.Store"/>
    /// programs, frameworks/resource packages/system apps included (flagged <see cref="InstalledProgram.IsSystemComponent"/>).
    /// Never throws; packages that cannot be read are skipped, a failing enumeration yields an empty list.
    /// </summary>
    IReadOnlyList<InstalledProgram> List(string userSid);

    /// <summary>Removes the package for the current user; true only if the removal succeeded.</summary>
    Task<bool> RemoveAsync(string packageFullName);
}
