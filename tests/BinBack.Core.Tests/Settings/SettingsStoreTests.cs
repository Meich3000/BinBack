using System.IO.Abstractions.TestingHelpers;
using BinBack.Core.Platform;
using BinBack.Core.Settings;
using BinBack.Core.Tests.Fakes;

namespace BinBack.Core.Tests.Settings;

public class SettingsStoreTests
{
    private const string Base = @"C:\ProgramData\BinBack";
    private const string FilePath = $@"{Base}\settings.json";
    private const string LogDir = $@"{Base}\Logs";
    private const string OtherUser = "S-1-5-21-1000-2000-3000-1002";

    private readonly MockFileSystem _fs = new();
    private readonly FakeSecureFolder _secure;
    private readonly ActionLog _log;

    public SettingsStoreTests()
    {
        _fs.AddDirectory(Base);
        _secure = new FakeSecureFolder(_fs);
        _log = new ActionLog(_fs, LogDir);
    }

    private SettingsStore Store() => new(_fs, _secure, FilePath, _log);

    private string LogText()
    {
        var path = _log.FilePathFor(DateTime.Now);
        return _fs.File.Exists(path) ? _fs.File.ReadAllText(path) : "";
    }

    [Fact]
    public void Missing_file_gives_the_defaults()
    {
        var settings = Store().Load();

        Assert.False(settings.CreateRestorePoint);
        Assert.False(settings.SilentByDefault);
        Assert.Equal(AppSettings.Default, settings);
    }

    [Fact]
    public void Save_writes_through_the_secure_folder_and_Load_reads_it_back()
    {
        var store = Store();

        Assert.True(store.Save(new AppSettings { CreateRestorePoint = true }));
        Assert.True(store.Save(new AppSettings { SilentByDefault = true })); // replaces the existing file

        Assert.Equal(new AppSettings { SilentByDefault = true }, store.Load());
        Assert.Contains(Base, _secure.Ensured);
        Assert.Equal([FilePath], _fs.Directory.GetFiles(Base)); // no temp file left
        Assert.Contains("\"SilentByDefault\": true", _fs.File.ReadAllText(FilePath), StringComparison.Ordinal);
    }

    [Fact]
    public void Save_failure_returns_false_logs_and_leaves_the_old_file()
    {
        var store = Store();
        store.Save(new AppSettings { CreateRestorePoint = true });
        _secure.FailCreate = _ => true;

        Assert.False(store.Save(new AppSettings()));

        Assert.Equal(new AppSettings { CreateRestorePoint = true }, store.Load());
        Assert.Contains("Einstellungen nicht gespeichert", LogText(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Save_replaces_a_reparse_point_or_foreign_owned_file_instead_of_writing_into_it(bool reparsePoint)
    {
        _fs.AddFile(FilePath, new MockFileData("{\"CreateRestorePoint\": true}"));
        if (reparsePoint)
            _fs.File.SetAttributes(FilePath, FileAttributes.ReparsePoint);
        else
            _secure.Owners[FilePath] = OtherUser;
        var written = new List<string>();
        _secure.FailCreate = path =>
        {
            written.Add(path);
            return false;
        };

        Assert.True(Store().Save(new AppSettings { SilentByDefault = true }));

        Assert.Single(written); // only the new temp file was created through the secure folder …
        Assert.NotEqual(FilePath, written[0]);
        Assert.Equal(new AppSettings { SilentByDefault = true }.Serialize(), _fs.File.ReadAllText(FilePath)); // … and renamed over the old entry
        Assert.Equal(0, (int)(_fs.File.GetAttributes(FilePath) & FileAttributes.ReparsePoint));
        Assert.Equal([FilePath], _fs.Directory.GetFiles(Base));
    }

    [Fact]
    public void Save_refuses_an_unsafe_folder()
    {
        _secure.Unsafe.Add(Base);

        Assert.False(Store().Save(new AppSettings { CreateRestorePoint = true }));
        Assert.False(_fs.File.Exists(FilePath));
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{\"CreateRestorePoint\": \"yes\"}")]
    public void Malformed_file_gives_the_defaults_and_is_logged(string content)
    {
        _fs.AddFile(FilePath, new MockFileData(content));

        Assert.Equal(AppSettings.Default, Store().Load());
        Assert.Contains("Einstellungen ungültig", LogText(), StringComparison.Ordinal);
    }

    [Fact]
    public void Untrusted_owner_reparse_point_or_unsafe_folder_give_the_defaults()
    {
        _fs.AddFile(FilePath, new MockFileData("{\"CreateRestorePoint\": true, \"SilentByDefault\": true}"));
        Assert.True(Store().Load().CreateRestorePoint);

        _secure.Owners[FilePath] = OtherUser;
        Assert.Equal(AppSettings.Default, Store().Load());
        Assert.Contains("Einstellungen nicht vertrauenswürdig", LogText(), StringComparison.Ordinal);

        _secure.Owners.Clear();
        _fs.File.SetAttributes(FilePath, FileAttributes.ReparsePoint);
        Assert.Equal(AppSettings.Default, Store().Load());

        _fs.File.SetAttributes(FilePath, FileAttributes.Normal);
        _secure.Unsafe.Add(Base);
        Assert.Equal(AppSettings.Default, Store().Load());
    }

    [Fact]
    public void Unknown_properties_are_ignored()
    {
        _fs.AddFile(FilePath, new MockFileData("{\"SilentByDefault\": true, \"Future\": 1}"));

        Assert.Equal(new AppSettings { SilentByDefault = true }, Store().Load());
    }
}
