using BinBack.App.Services;
using BinBack.Core.Model;
using BinBack.Core.Msi;
using BinBack.Core.Platform;
using BinBack.Core.Scan;
using static BinBack.App.Tests.FlowData;

namespace BinBack.App.Tests;

public class ScanContextBuilderTests
{
    private const string ToolCode = "{11111111-1111-1111-1111-111111111111}";
    private const string SharedCode = "{33333333-3333-3333-3333-333333333333}";

    [Fact]
    public void Context_uses_snapshot_objects_and_one_population_instance()
    {
        var tool = Program("Tool", ProgramKind.Msi, productCode: ToolCode, installLocation: @"C:\Program Files\Tool");
        var other = Program("Other");
        var snapshot = new ProgramSnapshot(User(), [tool, other]);
        IReadOnlyList<InstalledProgram>? passed = null;
        var msi = new FakeMsi { LocalPackages = { [ToolCode] = @"C:\Windows\Installer\abc.msi" } };

        var ctx = ScanContextBuilder.Build(tool, snapshot, (p, all) =>
        {
            passed = all;
            return new InstallFolder(p.InstallLocation!, true);
        }, msi, new FakeServices());

        Assert.Same(snapshot.Programs, passed);
        Assert.Same(tool, ctx.Program);
        Assert.Same(snapshot.User, ctx.User);
        Assert.Equal(new InstallFolder(@"C:\Program Files\Tool", true), ctx.Folder);
        Assert.Equal([other], ctx.OtherPrograms);
        Assert.Equal(@"C:\Windows\Installer\abc.msi", ctx.CachedMsiPath);
    }

    [Fact]
    public void Bundle_scan_keeps_its_chained_msis_protected()
    {
        var own = Program("Suite Core", ProgramKind.Msi, productCode: ToolCode);
        var shared = Program("Shared Runtime", ProgramKind.Msi, productCode: SharedCode);
        var bundle = Program("Suite") with { ChainedProductCodes = [ToolCode, SharedCode] };
        var otherBundle = Program("Other Suite") with { ChainedProductCodes = [SharedCode] };
        var snapshot = new ProgramSnapshot(User(), [bundle, own, shared, otherBundle]);

        var ctx = ScanContextBuilder.Build(bundle, snapshot, (_, _) => null, new FakeMsi(), new FakeServices());

        Assert.Equal([own, shared, otherBundle], ctx.OtherPrograms); // R58: only the bundle itself is excluded
        Assert.Null(ctx.CachedMsiPath); // EXE bundle

        var chainedCtx = ScanContextBuilder.Build(own, snapshot, (_, _) => null, new FakeMsi(), new FakeServices());
        Assert.Equal([bundle, shared, otherBundle], chainedCtx.OtherPrograms);
    }

    [Fact]
    public void Services_only_from_reliable_install_folder()
    {
        var tool = Program("Tool", installLocation: @"C:\Program Files\Tool");
        var snapshot = new ProgramSnapshot(User(), [tool]);
        var services = new FakeServices(
            new ServiceInfo("ToolSvc", @"""C:\Program Files\Tool\svc.exe"" -run", false),
            new ServiceInfo("ToolUpd", @"C:\Program Files\Tool\upd.exe", false),
            new ServiceInfo("OtherSvc", @"C:\Program Files\Other\svc.exe", false),
            new ServiceInfo("Mixed", @"C:\Windows\b.exe C:\Program Files\Tool\a.exe", false));

        var reliable = ScanContextBuilder.Build(tool, snapshot, (_, _) => new InstallFolder(@"C:\Program Files\Tool", true),
            new FakeMsi(), services);
        Assert.Equal(["ToolSvc", "ToolUpd"], reliable.ServiceNames);

        var unreliable = ScanContextBuilder.Build(tool, snapshot,
            (_, _) => new InstallFolder(@"C:\Program Files\Tool", false), new FakeMsi(), services);
        Assert.Empty(unreliable.ServiceNames);
    }

    [Fact]
    public void Per_user_entry_never_gets_the_machine_cached_package_C1()
    {
        // HKCU\…\Uninstall\{GUID of an HKLM MSI}: the machine product's cached package must never become a finding.
        var spoof = Program("Spotify", ProgramKind.Msi, ProgramScope.User, productCode: ToolCode);
        var snapshot = new ProgramSnapshot(User(), [spoof]);
        var msi = new FakeMsi { LocalPackages = { [ToolCode] = @"C:\Windows\Installer\machine.msi" } };

        var ctx = ScanContextBuilder.Build(spoof, snapshot, (_, _) => null, msi, new FakeServices());

        Assert.Null(ctx.CachedMsiPath);
        Assert.Empty(msi.MachineCalls);

        msi.UserPackages[$"{User().Sid} {ToolCode}"] = @"C:\Windows\Installer\user.msi";
        var registered = ScanContextBuilder.Build(spoof, snapshot, (_, _) => null, msi, new FakeServices());

        Assert.Equal(@"C:\Windows\Installer\user.msi", registered.CachedMsiPath);
        Assert.Empty(msi.MachineCalls);
    }

    [Fact]
    public void Msi_lookup_failure_leaves_cached_package_empty()
    {
        var tool = Program("Tool", ProgramKind.Msi, productCode: ToolCode);
        var ctx = ScanContextBuilder.Build(tool, new ProgramSnapshot(User(), [tool]), (_, _) => null,
            new FakeMsi { Throw = true }, new FakeServices());

        Assert.Null(ctx.CachedMsiPath);
    }

    private sealed class FakeMsi : IMsiApi
    {
        public Dictionary<string, string> LocalPackages { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool Throw { get; init; }

        /// <summary>"&lt;sid&gt; &lt;code&gt;" → LocalPackage of products registered in a per-user context (C1).</summary>
        public Dictionary<string, string> UserPackages { get; } = new(StringComparer.OrdinalIgnoreCase);

        public List<string> MachineCalls { get; } = [];

        public MsiProductState QueryProductState(string productCode) => MsiProductState.Installed;

        public string? GetLocalPackage(string productCode)
        {
            MachineCalls.Add(productCode);
            return Throw ? throw new InvalidOperationException("msi") : LocalPackages.GetValueOrDefault(productCode);
        }

        public int ConfigureProductAbsent(string productCode) => throw new InvalidOperationException("never called");

        public MsiProductState QueryUserProductState(string productCode, string userSid) =>
            UserPackages.ContainsKey($"{userSid} {productCode}") ? MsiProductState.Installed : MsiProductState.Unknown;

        public string? GetUserLocalPackage(string productCode, string userSid) =>
            UserPackages.GetValueOrDefault($"{userSid} {productCode}");
    }

    private sealed class FakeServices(params ServiceInfo[] services) : IServiceView
    {
        public IReadOnlyList<ServiceInfo> List() => services;
    }
}
