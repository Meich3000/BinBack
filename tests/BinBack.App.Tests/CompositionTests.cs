using System.IO;
using Microsoft.Extensions.DependencyInjection;
using BinBack.App.Services;
using BinBack.App.ViewModels;
using BinBack.Core.Platform;
using BinBack.Core.Settings;

namespace BinBack.App.Tests;

/// <summary>The DI root resolves the uninstall flow over the real Core classes (nothing is run or changed).</summary>
public sealed class CompositionTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "BinBack.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void Uninstall_flow_services_resolve()
    {
        using var services = App.ConfigureServices(new WindowsSecureFolder(_temp), new AppStatus());

        var actions = services.GetRequiredService<IProgramActions>();
        Assert.IsType<UninstallFlowViewModel>(actions);
        Assert.Null(actions.UnavailableReason);
        Assert.Same(services.GetRequiredService<LeftoversViewModel>(), services.GetRequiredService<ILeftoverReview>());
        Assert.IsType<CoreUninstallService>(services.GetRequiredService<IUninstallService>());
        Assert.IsType<CoreScanService>(services.GetRequiredService<IScanService>());
        Assert.IsType<CoreBackupService>(services.GetRequiredService<IBackupService>());
        Assert.IsType<CoreRemovalService>(services.GetRequiredService<IRemovalService>());
        Assert.IsType<CoreRestorePointCreator>(services.GetRequiredService<IRestorePointCreator>());
        Assert.IsType<WpfDialogService>(services.GetRequiredService<IDialogService>());
        Assert.IsType<StoredUninstallSettings>(services.GetRequiredService<IUninstallSettings>());
    }

    [Fact]
    public void History_and_settings_services_resolve()
    {
        var secureFolder = new WindowsSecureFolder(_temp);
        using var services = App.ConfigureServices(secureFolder, new AppStatus());

        Assert.IsType<CoreBackupHistory>(services.GetRequiredService<IBackupHistory>());
        Assert.NotNull(services.GetRequiredService<HistoryViewModel>());
        var settings = services.GetRequiredService<SettingsViewModel>();
        Assert.Equal(secureFolder.BackupsFolder, settings.BackupFolder);
        Assert.Equal(secureFolder.LogsFolder, settings.LogFolder);
        var store = Assert.IsType<SettingsStore>(services.GetRequiredService<ISettingsStore>());
        Assert.Equal(Path.Combine(secureFolder.BaseFolder, "settings.json"), store.FilePath);
    }

    [Fact]
    public void Core_session_builds_for_known_and_unknown_profiles()
    {
        using var services = App.ConfigureServices(new WindowsSecureFolder(_temp), new AppStatus());
        var factory = services.GetRequiredService<CoreSessionFactory>();
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var known = factory.For(new SessionUser("S-1-5-21-1-2-3-1001", @"PC\anna", profile, false));
        Assert.Same(known, factory.For(new SessionUser("S-1-5-21-1-2-3-1001", @"PC\anna", profile, false)));

        var unknown = factory.For(new SessionUser("S-1-5-21-1-2-3-1002", @"PC\bob", "", false));
        Assert.NotSame(known, unknown);
        Assert.Equal(known.Folders.ProgramFiles, unknown.Folders.ProgramFiles);
    }

    public void Dispose()
    {
        if (Directory.Exists(_temp))
            Directory.Delete(_temp, recursive: true);
    }
}
