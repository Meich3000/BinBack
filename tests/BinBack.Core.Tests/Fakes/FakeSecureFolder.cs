using System.IO.Abstractions;
using System.Security.Principal;
using BinBack.Core.Platform;

namespace BinBack.Core.Tests.Fakes;

/// <summary>
/// <see cref="ISecureFolder"/> over an <see cref="IFileSystem"/>: every path is safe unless listed in
/// <see cref="Unsafe"/> (<see cref="EnsureSecure"/> throws). Owners are SID strings in <see cref="Owners"/> (default:
/// Administrators) judged by the production rule <see cref="TrustedOwners.IsTrusted"/>. <see cref="EnsureSecure"/>
/// creates nothing; <see cref="CreateDirectory"/>/<see cref="CreateFile"/> write to the file system (owner stays the
/// default Administrators) and fail for paths matching <see cref="FailCreate"/>.
/// </summary>
public sealed class FakeSecureFolder(IFileSystem fs) : ISecureFolder
{
    public HashSet<string> Unsafe { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Path → owner SID; paths not listed are owned by BUILTIN\Administrators.</summary>
    public Dictionary<string, string> Owners { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<string> Ensured { get; } = [];

    /// <summary>Runs inside <see cref="EnsureSecure"/> (e.g. to simulate a folder swapped for a junction).</summary>
    public Action<string>? OnEnsure { get; set; }

    /// <summary><see cref="CreateFile"/> throws an <see cref="IOException"/> for matching paths (e.g. a full disk).</summary>
    public Func<string, bool>? FailCreate { get; set; }

    public void EnsureSecure(string path)
    {
        Ensured.Add(path);
        OnEnsure?.Invoke(path);
        if (Unsafe.Contains(path.TrimEnd('\\')))
            throw new UnsafeBackupFolderException(path, "fake: unsafe");
    }

    /// <summary>Runs inside <see cref="CreateDirectory"/> before the folder is created (e.g. someone else is first).</summary>
    public Action<string>? BeforeCreateDirectory { get; set; }

    public bool CreateDirectory(string path)
    {
        BeforeCreateDirectory?.Invoke(path);
        if (fs.Directory.Exists(path))
            return false;
        fs.Directory.CreateDirectory(path);
        return true;
    }

    public Stream CreateFile(string path) =>
        FailCreate?.Invoke(path) == true
            ? throw new IOException($"fake: cannot create '{path}'")
            : fs.File.Open(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);

    public bool HasTrustedOwner(string path)
    {
        var owner = Owners.GetValueOrDefault(path.TrimEnd('\\'), TrustedOwners.Administrators.Value);
        return TrustedOwners.IsTrusted(new SecurityIdentifier(owner));
    }
}
