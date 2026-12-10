using BinBack.Core.Msi;

namespace BinBack.Core.Tests.Fakes;

/// <summary>
/// Scripted <see cref="IMsiApi"/> (never touches Windows Installer). Every call is written to <see cref="Log"/>
/// (<c>state &lt;code&gt;</c>, <c>local &lt;code&gt;</c>, <c>configure &lt;code&gt;</c>, <c>userstate &lt;sid&gt; &lt;code&gt;</c>,
/// <c>userlocal &lt;sid&gt; &lt;code&gt;</c>); per-user contexts know only <see cref="UserProducts"/>. <see cref="ConfigureProductAbsent"/>
/// returns <see cref="ConfigureResult"/> and afterwards reports <see cref="StateAfterConfigure"/>.
/// </summary>
public sealed class FakeMsiApi : IMsiApi
{
    private bool _configured;

    public List<string> Log { get; set; } = [];

    public MsiProductState StateBefore { get; set; } = MsiProductState.Installed;

    public MsiProductState StateAfterConfigure { get; set; } = MsiProductState.Absent;

    public int ConfigureResult { get; set; }

    public string? LocalPackage { get; set; }

    public Exception? ConfigureThrows { get; set; }

    public MsiProductState QueryProductState(string productCode)
    {
        Log.Add($"state {productCode}");
        if (_configured && QueryStateThrows is not null)
            throw QueryStateThrows;
        return _configured ? StateAfterConfigure : StateBefore;
    }

    public string? GetLocalPackage(string productCode)
    {
        Log.Add($"local {productCode}");
        return _configured ? null : LocalPackage;
    }

    public int ConfigureProductAbsent(string productCode)
    {
        Log.Add($"configure {productCode}");
        if (ConfigureThrows is not null)
            throw ConfigureThrows;
        _configured = true;
        return ConfigureResult;
    }

    /// <summary>"&lt;sid&gt; &lt;code&gt;" pairs registered in a per-user context (C1); everything else is Unknown there.</summary>
    public HashSet<string> UserProducts { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Exception? QueryStateThrows { get; set; }

    public MsiProductState QueryUserProductState(string productCode, string userSid)
    {
        Log.Add($"userstate {userSid} {productCode}");
        if (!UserProducts.Contains($"{userSid} {productCode}"))
            return MsiProductState.Unknown;
        return _configured ? StateAfterConfigure : StateBefore;
    }

    public string? GetUserLocalPackage(string productCode, string userSid)
    {
        Log.Add($"userlocal {userSid} {productCode}");
        return !_configured && UserProducts.Contains($"{userSid} {productCode}") ? LocalPackage : null;
    }
}
