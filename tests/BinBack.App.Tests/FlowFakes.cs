using System.IO.Abstractions.TestingHelpers;
using BinBack.App.Services;
using BinBack.Core.Backup;
using BinBack.Core.Model;
using BinBack.Core.Platform;
using BinBack.Core.Scan;
using BinBack.Core.Settings;
using BinBack.Core.Uninstall;

namespace BinBack.App.Tests;

/// <summary>Shared test data and fakes of the uninstall flow seams.</summary>
internal static class FlowData
{
    public static SessionUser User(bool foreign = false) =>
        new("S-1-5-21-1000-2000-3000-1001", @"PC\anna", @"C:\Users\anna", foreign);

    public static InstalledProgram Program(string name, ProgramKind kind = ProgramKind.Exe,
        ProgramScope scope = ProgramScope.Machine, string? productCode = null, string? installLocation = null) =>
        new(Id: $"{kind}|{name}", DisplayName: name, Publisher: "Contoso", Version: "1.0", Kind: kind, Scope: scope,
            Arch: RegArch.X64, InstallLocation: installLocation, UninstallString: $@"C:\Program Files\{name}\uninst.exe",
            QuietUninstallString: null, DisplayIcon: null, EstimatedSizeKb: null, InstallDate: null,
            ProductCode: productCode, RegistryKeyPath: $@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{name}",
            IsSystemComponent: false, HasParent: false, BundleProviderKey: null, PackageFullName: null,
            PackageFamilyName: null);

    public static Leftover Item(string path, Confidence confidence = Confidence.Safe,
        LeftoverKind kind = LeftoverKind.Directory, string reason = ScanReasonKeys.InInstallFolder,
        bool locked = false, bool isProtected = false) =>
        new(kind, path, null, confidence, reason, 1024, locked, isProtected);

    /// <summary>A log on a mock file system; <see cref="Text"/> reads today's file.</summary>
    public sealed class Log
    {
        private readonly MockFileSystem _fs = new();

        public Log() => Instance = new ActionLog(_fs, @"C:\Logs");

        public ActionLog Instance { get; }

        public string Text
        {
            get
            {
                var path = Instance.FilePathFor(DateTime.Now);
                return _fs.File.Exists(path) ? _fs.File.ReadAllText(path) : "";
            }
        }
    }
}

/// <summary>Answers every dialog from <see cref="Answer"/> (default: yes) and records what was shown.</summary>
internal sealed class FakeDialogs : IDialogService
{
    public Func<DialogRequest, DialogAnswer> Answer { get; set; } = _ => new DialogAnswer(true);

    /// <summary>Indices returned by <see cref="SelectAsync"/>.</summary>
    public IReadOnlyList<int> Selection { get; set; } = [];

    public List<DialogRequest> Confirmations { get; } = [];

    public List<(DialogKind Kind, string Message)> Messages { get; } = [];

    public List<IReadOnlyList<SelectableOption>> SelectionOffers { get; } = [];

    public List<FakeBusy> Busy { get; } = [];

    /// <summary>Every dialog kind in the order shown (confirmations, messages and selections).</summary>
    public List<DialogKind> Shown { get; } = [];

    public Task<DialogAnswer> ConfirmAsync(DialogRequest request)
    {
        lock (Shown)
        {
            Confirmations.Add(request);
            Shown.Add(request.Kind);
        }
        return Task.FromResult(Answer(request));
    }

    public Task ShowMessageAsync(DialogKind kind, string title, string message)
    {
        lock (Shown)
        {
            Messages.Add((kind, message));
            Shown.Add(kind);
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<int>> SelectAsync(DialogRequest request, IReadOnlyList<SelectableOption> options)
    {
        lock (Shown)
        {
            SelectionOffers.Add(options);
            Shown.Add(request.Kind);
        }
        return Task.FromResult(Selection);
    }

    public IBusyIndicator ShowBusy(string title, string message, string? stopText = null, Action? onStop = null)
    {
        var busy = new FakeBusy(stopText, onStop);
        lock (Shown)
            Busy.Add(busy);
        return busy;
    }

    public sealed class FakeBusy(string? stopText, Action? onStop) : IBusyIndicator
    {
        public string? StopText { get; } = stopText;

        public bool Disposed { get; private set; }

        public void Stop() => onStop?.Invoke();

        public void Report(string text)
        {
        }

        public void Dispose() => Disposed = true;
    }
}

/// <summary>Returns <see cref="Snapshot"/> (changeable between loads) and counts the loads.</summary>
internal sealed class FakeProgramSource : IProgramSource
{
    public ProgramSnapshot Snapshot { get; set; } = new(FlowData.User(), []);

    public int Loads { get; private set; }

    public Task<ProgramSnapshot> LoadAsync()
    {
        Loads++;
        return Task.FromResult(Snapshot);
    }
}

internal sealed class FakeUninstall : IUninstallService
{
    public List<string> Calls { get; } = [];

    public UninstallResult Result { get; set; } = new(UninstallOutcome.Removed, 0, false);

    public string? WritablePath { get; set; }

    public ForcedPlan Plan { get; set; } = new([], false, []);

    public Exception? ForcedError { get; set; }

    /// <summary>Runs inside <see cref="RunAsync"/> (e.g. the uninstaller removes the registry entry).</summary>
    public Action? DuringRun { get; set; }

    /// <summary>Blocks <see cref="RunAsync"/> until set (null = no wait); honours the stop token.</summary>
    public TaskCompletionSource? RunGate { get; set; }

    public List<ScanContext> Prepared { get; } = [];

    public CancellationToken RunToken { get; private set; }

    public bool? RunSilent { get; private set; }

    public Task<UninstallPreparation> PrepareAsync(InstalledProgram program, ProgramSnapshot population)
    {
        Calls.Add($"prepare:{program.DisplayName}");
        var others = population.Programs.Where(p => p.Id != program.Id).ToList();
        var context = new ScanContext(program, null, population.User, others, [], null);
        Prepared.Add(context);
        return Task.FromResult(new UninstallPreparation(context, WritablePath));
    }

    public async Task<UninstallResult> RunAsync(InstalledProgram program, bool silent, SessionUser user,
        CancellationToken stopWaiting, IProgress<string>? progress)
    {
        Calls.Add($"run:{program.DisplayName}");
        RunToken = stopWaiting;
        RunSilent = silent;
        DuringRun?.Invoke();
        if (RunGate is { } gate)
        {
            var stopped = new TaskCompletionSource();
            using var registration = stopWaiting.Register(() => stopped.TrySetResult());
            await Task.WhenAny(gate.Task, stopped.Task);
        }
        return Result;
    }

    public Task<ForcedPlan> PrepareForcedAsync(InstalledProgram program, ScanContext context)
    {
        Calls.Add($"forced:{program.DisplayName}");
        return ForcedError is null ? Task.FromResult(Plan) : Task.FromException<ForcedPlan>(ForcedError);
    }
}

internal sealed class FakeScan : IScanService
{
    public IReadOnlyList<Leftover> Items { get; set; } = [FlowData.Item(@"C:\Program Files\Tool")];

    public List<ScanContext> Contexts { get; } = [];

    public Task<IReadOnlyList<Leftover>> ScanAsync(ScanContext context)
    {
        Contexts.Add(context);
        return Task.FromResult(Items);
    }
}

internal sealed class FakeReview : ILeftoverReview
{
    public List<LeftoverReviewRequest> Requests { get; } = [];

    public bool IsPending { get; set; }

    public int ShowCount { get; private set; }

    public void Show() => ShowCount++;

    public Task ReviewAsync(LeftoverReviewRequest request)
    {
        Requests.Add(request);
        return Task.CompletedTask;
    }
}

internal sealed class FakeRestorePoints(RestorePointResult result = RestorePointResult.Created) : IRestorePointCreator
{
    public int Calls { get; private set; }

    public Task<RestorePointOutcome> CreateAsync(string description)
    {
        Calls++;
        return Task.FromResult(new RestorePointOutcome(result, result == RestorePointResult.Created ? null : "note"));
    }
}

internal sealed class FakeSettings(bool restorePoint = false, bool silent = false) : IUninstallSettings
{
    public int Loads { get; private set; }

    public Task<AppSettings> LoadAsync()
    {
        Loads++;
        return Task.FromResult(new AppSettings { CreateRestorePoint = restorePoint, SilentByDefault = silent });
    }
}

internal sealed class FakeBackup : IBackupService
{
    public BackupEstimate Estimate { get; set; } = BackupEstimate.Evaluate(1024, 100L * 1024 * 1024 * 1024);

    /// <summary>Paths recorded in the manifest as not backed up (with the given failure reason).</summary>
    public Dictionary<string, string> NotBackedUp { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>File entries recorded for a finding (path → entries); otherwise none.</summary>
    public Dictionary<string, IReadOnlyList<BackupFileEntry>> Files { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Exception? EstimateError { get; set; }

    public List<IReadOnlyList<Leftover>> Created { get; } = [];

    public Exception? CreateError { get; set; }

    public Task<BackupEstimate> EstimateAsync(IReadOnlyList<Leftover> items) =>
        EstimateError is null ? Task.FromResult(Estimate) : Task.FromException<BackupEstimate>(EstimateError);

    public Task<BackupSet> CreateAsync(string programName, IReadOnlyList<Leftover> items)
    {
        if (CreateError is not null)
            return Task.FromException<BackupSet>(CreateError);
        Created.Add(items);
        var manifest = new BackupManifest
        {
            ProgramName = programName,
            Items = items.Where(i => i.Kind != LeftoverKind.InfoOnly).Select(i => new BackupItem
            {
                Kind = i.Kind,
                Path = i.Path,
                ValueName = i.ValueName,
                Confidence = i.Confidence,
                ReasonKey = i.ReasonKey,
                BackedUp = !NotBackedUp.ContainsKey(i.Path),
                FailureReason = NotBackedUp.TryGetValue(i.Path, out var reason) ? reason : null,
                Files = Files.GetValueOrDefault(i.Path),
            }).ToList(),
        };
        return Task.FromResult(new BackupSet(@"C:\ProgramData\BinBack\Backups\20261210-120000_Tool", manifest));
    }
}

internal sealed class FakeRemoval : IRemovalService
{
    public List<(IReadOnlyList<Leftover> Items, IReadOnlyCollection<Leftover> WithoutBackup)> Calls { get; } = [];

    public Exception? Error { get; set; }

    /// <summary>Paths that end as "pending reboot".</summary>
    public HashSet<string> PendingReboot { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Paths that fail with this text.</summary>
    public Dictionary<string, string> Errors { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Returned as is (e.g. malformed results that break the result display).</summary>
    public IReadOnlyList<RemovalResult>? Results { get; set; }

    public Task<IReadOnlyList<RemovalResult>> RemoveAsync(IReadOnlyList<Leftover> items, BackupSet backup,
        IReadOnlyCollection<Leftover> confirmedWithoutBackup, SessionUser user)
    {
        Calls.Add((items, confirmedWithoutBackup));
        if (Error is not null)
            return Task.FromException<IReadOnlyList<RemovalResult>>(Error);
        if (Results is not null)
            return Task.FromResult(Results);
        IReadOnlyList<RemovalResult> results = items.Select(i => Errors.TryGetValue(i.Path, out var error)
                ? new RemovalResult(i, false, false, error)
                : new RemovalResult(i, true, PendingReboot.Contains(i.Path), null))
            .ToList();
        return Task.FromResult(results);
    }
}

internal sealed class FakeNavigator : IPageNavigator
{
    public List<string> Calls { get; } = [];

    public void ShowLeftovers() => Calls.Add("leftovers");

    public void ReturnFromLeftovers() => Calls.Add("return");
}

/// <summary>Backups for the history page; <see cref="OlderThanAsync"/> compares with <see cref="Now"/>.</summary>
internal sealed class FakeBackupHistory : IBackupHistory
{
    public List<BackupSet> Sets { get; } = [];

    public DateTime Now { get; set; } = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    public Exception? ListError { get; set; }

    public RestoreReport Report { get; set; } = new([], [], []);

    public Exception? RestoreError { get; set; }

    public List<TimeSpan> OlderThanCalls { get; } = [];

    public List<BackupSet> Restored { get; } = [];

    public List<BackupSet> Deleted { get; } = [];

    /// <summary>Folders whose deletion leaves this entry behind.</summary>
    public Dictionary<string, string> KeepOnDelete { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static BackupSet Set(string program, DateTime createdUtc, params BackupItem[] items) =>
        new($@"C:\ProgramData\BinBack\Backups\{createdUtc:yyyyMMdd-HHmmss}_{program}",
            new BackupManifest { ProgramName = program, CreatedUtc = createdUtc, Items = items });

    public Task<IReadOnlyList<BackupSet>> ListAsync() =>
        ListError is null ? Task.FromResult<IReadOnlyList<BackupSet>>(Sets.ToList()) : Task.FromException<IReadOnlyList<BackupSet>>(ListError);

    public Task<IReadOnlyList<BackupSet>> OlderThanAsync(TimeSpan age)
    {
        OlderThanCalls.Add(age);
        return Task.FromResult<IReadOnlyList<BackupSet>>(Sets.Where(s => Now - s.Manifest.CreatedUtc > age).ToList());
    }

    public Task<RestoreReport> RestoreAsync(BackupSet set)
    {
        Restored.Add(set);
        return RestoreError is null ? Task.FromResult(Report) : Task.FromException<RestoreReport>(RestoreError);
    }

    /// <summary>Blocks <see cref="DeleteAsync"/> until set (null = no wait).</summary>
    public TaskCompletionSource? DeleteGate { get; set; }

    public async Task<BackupDeleteReport> DeleteAsync(BackupSet set)
    {
        Deleted.Add(set);
        if (DeleteGate is { } gate)
            await gate.Task;
        if (KeepOnDelete.TryGetValue(set.Folder, out var kept))
            return new BackupDeleteReport(false, [], [kept]);
        Sets.Remove(set);
        return new BackupDeleteReport(true, [$@"{set.Folder}\manifest.json"], []);
    }
}

/// <summary>Settings in memory; <see cref="FailSave"/> makes <see cref="Save"/> return false.</summary>
internal sealed class FakeSettingsStore : ISettingsStore
{
    public AppSettings Stored { get; set; } = AppSettings.Default;

    public bool FailSave { get; set; }

    public List<AppSettings> Saves { get; } = [];

    public AppSettings Load() => Stored;

    public bool Save(AppSettings settings)
    {
        Saves.Add(settings);
        if (FailSave)
            return false;
        Stored = settings;
        return true;
    }
}
