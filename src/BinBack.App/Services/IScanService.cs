using BinBack.Core.Model;
using BinBack.Core.Scan;

namespace BinBack.App.Services;

/// <summary>Seam over <see cref="LeftoverScanner.Scan"/>; runs off the UI thread.</summary>
public interface IScanService
{
    Task<IReadOnlyList<Leftover>> ScanAsync(ScanContext context);
}
