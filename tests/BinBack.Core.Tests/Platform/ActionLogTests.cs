using System.IO.Abstractions.TestingHelpers;
using System.Text;
using BinBack.Core.Platform;
using BinBack.Core.Tests.Fakes;

namespace BinBack.Core.Tests.Platform;

public class ActionLogTests
{
    private const string LogDir = @"C:\ProgramData\BinBack\Logs";
    private const string UserSid = "S-1-5-21-1000-1000-1000-1001";

    private static readonly string Day1File = Path.Combine(LogDir, "BinBack_2026-12-10.log");

    private readonly MockFileSystem _fs = new();
    private readonly FixedClock _clock = new(new DateTimeOffset(2026, 12, 10, 14, 5, 9, TimeSpan.Zero));

    [Fact]
    public void ActionLog_appends_timestamped_line()
    {
        var log = new ActionLog(_fs, LogDir, _clock);

        log.Write("Deinstallation", "7-Zip 24.09 (x64)");
        _clock.Now = _clock.Now.AddSeconds(51);
        log.Write("Restsuche", "3 Funde");

        Assert.Equal(
            "2026-12-10 14:05:09 | Deinstallation | 7-Zip 24.09 (x64)\r\n" +
            "2026-12-10 14:06:00 | Restsuche | 3 Funde\r\n",
            _fs.File.ReadAllText(Day1File));
        Assert.Empty(log.Pending);
        Assert.Null(log.LastError);
    }

    [Fact]
    public void Brief_constructor_uses_the_system_clock()
    {
        var log = new ActionLog(_fs, LogDir);
        var before = DateTime.Now;

        log.Write("a", "b");

        var file = Assert.Single(_fs.Directory.GetFiles(LogDir));
        Assert.Matches(@"\\BinBack_\d{4}-\d{2}-\d{2}\.log$", file);
        Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2} \| a \| b\r\n$", _fs.File.ReadAllText(file));
        Assert.True(DateTime.Now - before < TimeSpan.FromMinutes(1));
    }

    [Fact]
    public void A_new_day_starts_a_new_file()
    {
        var log = new ActionLog(_fs, LogDir, _clock);

        log.Write("a", "1");
        _clock.Now = new DateTimeOffset(2026, 12, 11, 0, 0, 1, TimeSpan.Zero);
        log.Write("b", "2");

        Assert.Equal("2026-12-10 14:05:09 | a | 1\r\n", _fs.File.ReadAllText(Day1File));
        Assert.Equal("2026-12-11 00:00:01 | b | 2\r\n",
            _fs.File.ReadAllText(Path.Combine(LogDir, "BinBack_2026-12-11.log")));
    }

    [Fact]
    public void Local_time_is_used_for_line_and_file_name()
    {
        var plusTwo = TimeZoneInfo.CreateCustomTimeZone("Test+2", TimeSpan.FromHours(2), "Test+2", "Test+2");
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 10, 23, 30, 0, TimeSpan.Zero), plusTwo);

        new ActionLog(_fs, LogDir, clock).Write("a", "b");

        Assert.Equal("2026-12-11 01:30:00 | a | b\r\n",
            _fs.File.ReadAllText(Path.Combine(LogDir, "BinBack_2026-12-11.log")));
    }

    [Fact]
    public void Line_breaks_and_separators_cannot_forge_lines()
    {
        var log = new ActionLog(_fs, LogDir, _clock);

        log.Write("Lösch|en\r\n2026-12-10 00:00:00 | fake", "Pfad C:\\x\r\n2026-12-10 00:00:00 | fake | a|b");

        Assert.Equal(
            "2026-12-10 14:05:09 | Lösch en  2026-12-10 00:00:00   fake | Pfad C:\\x  2026-12-10 00:00:00 | fake | a|b\r\n",
            _fs.File.ReadAllText(Day1File));
    }

    [Fact]
    public void Null_texts_are_written_as_empty()
    {
        new ActionLog(_fs, LogDir, _clock).Write(null!, null!);

        Assert.Equal("2026-12-10 14:05:09 |  | \r\n", _fs.File.ReadAllText(Day1File));
    }

    [Fact]
    public void File_is_utf8_without_bom()
    {
        var log = new ActionLog(_fs, LogDir, _clock);

        log.Write("Größe", "Ä");
        log.Write("x", "ü");

        var bytes = _fs.File.ReadAllBytes(Day1File);
        Assert.NotEqual(0xEF, bytes[0]);
        Assert.Equal("2026-12-10 14:05:09 | Größe | Ä\r\n2026-12-10 14:05:09 | x | ü\r\n",
            new UTF8Encoding(false, true).GetString(bytes));
    }

    [Fact]
    public void Existing_file_of_the_day_is_appended_to()
    {
        _fs.AddFile(Day1File, new MockFileData("earlier\r\n"));

        new ActionLog(_fs, LogDir, _clock).Write("a", "b");

        Assert.Equal("earlier\r\n2026-12-10 14:05:09 | a | b\r\n", _fs.File.ReadAllText(Day1File));
    }

    [Fact]
    public void Concurrent_writes_do_not_lose_or_mix_lines()
    {
        var log = new ActionLog(_fs, LogDir, _clock);

        Parallel.For(0, 200, i => log.Write("t", i.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        var lines = _fs.File.ReadAllLines(Day1File);
        Assert.Equal(200, lines.Length);
        Assert.Equal(Enumerable.Range(0, 200).Select(i => $"2026-12-10 14:05:09 | t | {i}").Order(),
            lines.Order());
    }

    // --- secure folder (production constructor) ---

    [Fact]
    public void Secure_log_creates_the_file_through_the_secure_folder()
    {
        var secure = SecureFolder();
        var created = new List<string>();
        secure.FailCreate = p => { created.Add(p); return false; };

        var log = new ActionLog(_fs, secure, LogDir, _clock);
        log.Write("a", "b");
        log.Write("c", "d");

        Assert.Equal([Day1File], created); // only the first write creates; the second appends
        Assert.Contains(LogDir, secure.Ensured);
        Assert.Equal("2026-12-10 14:05:09 | a | b\r\n2026-12-10 14:05:09 | c | d\r\n", _fs.File.ReadAllText(Day1File));
        Assert.Null(log.LastError);
    }

    [Fact]
    public void Existing_file_with_untrusted_owner_is_not_written_and_lines_are_kept_in_memory()
    {
        _fs.AddFile(Day1File, new MockFileData("planted\r\n"));
        var secure = SecureFolder();
        secure.Owners[Day1File] = UserSid;

        var log = new ActionLog(_fs, secure, LogDir, _clock);
        log.Write("a", "b");

        Assert.Equal("planted\r\n", _fs.File.ReadAllText(Day1File));
        Assert.Equal(["2026-12-10 14:05:09 | a | b"], log.Pending);
        Assert.Contains(Day1File, log.LastError);
    }

    [Fact]
    public void Unsafe_log_folder_falls_back_to_memory_without_throwing()
    {
        var secure = SecureFolder();
        secure.Unsafe.Add(LogDir);

        var log = new ActionLog(_fs, secure, LogDir, _clock);
        log.Write("a", "b");

        Assert.False(_fs.File.Exists(Day1File));
        Assert.Equal(["2026-12-10 14:05:09 | a | b"], log.Pending);
        Assert.Contains("unsafe", log.LastError);
    }

    [Fact]
    public void Failed_create_falls_back_to_memory_and_pending_lines_are_written_later()
    {
        var secure = SecureFolder();
        secure.FailCreate = _ => true;
        var log = new ActionLog(_fs, secure, LogDir, _clock);

        log.Write("a", "1");
        Assert.Equal(["2026-12-10 14:05:09 | a | 1"], log.Pending);
        Assert.NotNull(log.LastError);

        secure.FailCreate = null;
        log.Write("b", "2");

        Assert.Empty(log.Pending);
        Assert.Null(log.LastError);
        Assert.Equal("2026-12-10 14:05:09 | a | 1\r\n2026-12-10 14:05:09 | b | 2\r\n", _fs.File.ReadAllText(Day1File));
    }

    [Fact]
    public void Pending_is_capped_and_drops_the_oldest_lines()
    {
        var secure = SecureFolder();
        secure.FailCreate = _ => true;
        var log = new ActionLog(_fs, secure, LogDir, _clock);

        for (var i = 0; i < ActionLog.MaxPending + 5; i++)
            log.Write("a", i.ToString(System.Globalization.CultureInfo.InvariantCulture));

        Assert.Equal(1000, ActionLog.MaxPending); // R54
        Assert.Equal(ActionLog.MaxPending, log.Pending.Count);
        Assert.Equal(5, log.DroppedCount);
        Assert.Equal("2026-12-10 14:05:09 | a | 5", log.Pending[0]);
        Assert.Equal("2026-12-10 14:05:09 | a | 1004", log.Pending[^1]);
    }

    [Fact]
    public void Folder_check_runs_once_per_day_file_and_again_when_the_file_is_missing()
    {
        var secure = SecureFolder();
        var log = new ActionLog(_fs, secure, LogDir, _clock);

        log.Write("a", "1");
        log.Write("a", "2");
        Assert.Single(secure.Ensured); // R54: cached for the day file

        _fs.File.Delete(Day1File);
        log.Write("a", "3");
        Assert.Equal(2, secure.Ensured.Count);

        _clock.Now = _clock.Now.AddDays(1);
        log.Write("a", "4");
        Assert.Equal(3, secure.Ensured.Count);
        Assert.Equal("2026-12-10 14:05:09 | a | 3\r\n", _fs.File.ReadAllText(Day1File));
    }

    [Fact]
    public void Failed_folder_check_is_not_cached()
    {
        var secure = SecureFolder();
        secure.Unsafe.Add(LogDir);
        var log = new ActionLog(_fs, secure, LogDir, _clock);

        log.Write("a", "1");
        secure.Unsafe.Clear();
        log.Write("a", "2");

        Assert.Equal(2, secure.Ensured.Count);
        Assert.Equal("2026-12-10 14:05:09 | a | 1\r\n2026-12-10 14:05:09 | a | 2\r\n", _fs.File.ReadAllText(Day1File));
    }

    [Fact]
    public void Reparse_point_log_file_is_not_written()
    {
        _fs.AddFile(Day1File, new MockFileData("x") { Attributes = FileAttributes.ReparsePoint | FileAttributes.Archive });

        var log = new ActionLog(_fs, LogDir, _clock);
        log.Write("a", "b");

        Assert.Equal("x", _fs.File.ReadAllText(Day1File));
        Assert.Single(log.Pending);
        Assert.NotNull(log.LastError);
    }

    // --- retention ---

    [Fact]
    public void DeleteOlderThan_deletes_only_dated_log_files_older_than_the_age()
    {
        var keepToday = Path.Combine(LogDir, "BinBack_2026-12-10.log");
        var keepCutoff = Path.Combine(LogDir, "BinBack_2026-11-10.log");
        var old1 = Path.Combine(LogDir, "BinBack_2026-11-09.log");
        var old2 = Path.Combine(LogDir, "BinBack_2025-01-31.log");
        var msiLog = Path.Combine(LogDir, "msi-20250101-000000-7-Zip.log");
        var badDate = Path.Combine(LogDir, "BinBack_2025-02-30.log");
        var suffix = Path.Combine(LogDir, "BinBack_2025-01-01.log.bak");
        var prefixed = Path.Combine(LogDir, "xBinBack_2025-01-01.log");
        var nested = Path.Combine(LogDir, "sub", "BinBack_2025-01-01.log");
        foreach (var f in new[] { keepToday, keepCutoff, old1, old2, msiLog, badDate, suffix, prefixed, nested })
            _fs.AddFile(f, new MockFileData("x"));

        var deleted = new ActionLog(_fs, LogDir, _clock).DeleteOlderThan(TimeSpan.FromDays(30));

        Assert.Equal(2, deleted);
        Assert.False(_fs.File.Exists(old1));
        Assert.False(_fs.File.Exists(old2));
        foreach (var f in new[] { keepToday, keepCutoff, msiLog, badDate, suffix, prefixed, nested })
            Assert.True(_fs.File.Exists(f), f);
    }

    [Fact]
    public void DeleteOlderThan_skips_a_file_that_vanished_and_continues()
    {
        var first = Path.Combine(LogDir, "BinBack_2025-01-01.log");
        var vanishing = Path.Combine(LogDir, "BinBack_2025-01-02.log");
        var last = Path.Combine(LogDir, "BinBack_2025-01-03.log");
        foreach (var f in new[] { first, vanishing, last })
            _fs.AddFile(f, new MockFileData("x"));
        // another instance deletes a file between the listing and its owner check (Windows: file not found)
        var secure = new VanishingSecureFolder(SecureFolder(), onCheck: path =>
        {
            if (path != vanishing)
                return;
            _fs.File.Delete(vanishing);
            throw new FileNotFoundException("gone", vanishing);
        });

        var log = new ActionLog(_fs, secure, LogDir, _clock);
        var deleted = log.DeleteOlderThan(TimeSpan.FromDays(30));

        Assert.Equal(2, deleted);
        Assert.False(_fs.File.Exists(first));
        Assert.False(_fs.File.Exists(last));
        Assert.Null(log.LastError);
    }

    private sealed class VanishingSecureFolder(ISecureFolder inner, Action<string> onCheck) : ISecureFolder
    {
        public void EnsureSecure(string path) => inner.EnsureSecure(path);

        public bool CreateDirectory(string path) => inner.CreateDirectory(path);

        public Stream CreateFile(string path) => inner.CreateFile(path);

        public bool HasTrustedOwner(string path)
        {
            onCheck(path);
            return inner.HasTrustedOwner(path);
        }
    }

    [Fact]
    public void DeleteOlderThan_skips_reparse_points_and_untrusted_owners()
    {
        var link = Path.Combine(LogDir, "BinBack_2025-01-01.log");
        var foreign = Path.Combine(LogDir, "BinBack_2025-01-02.log");
        var own = Path.Combine(LogDir, "BinBack_2025-01-03.log");
        _fs.AddFile(link, new MockFileData("x") { Attributes = FileAttributes.ReparsePoint });
        _fs.AddFile(foreign, new MockFileData("x"));
        _fs.AddFile(own, new MockFileData("x"));
        var secure = SecureFolder();
        secure.Owners[foreign] = UserSid;

        var deleted = new ActionLog(_fs, secure, LogDir, _clock).DeleteOlderThan(TimeSpan.FromDays(30));

        Assert.Equal(1, deleted);
        Assert.True(_fs.File.Exists(link));
        Assert.True(_fs.File.Exists(foreign));
        Assert.False(_fs.File.Exists(own));
    }

    [Fact]
    public void DeleteOlderThan_does_nothing_in_an_untrusted_log_folder()
    {
        var old = Path.Combine(LogDir, "BinBack_2025-01-01.log");
        _fs.AddFile(old, new MockFileData("x"));
        var secure = SecureFolder();
        secure.Owners[LogDir] = UserSid;

        var log = new ActionLog(_fs, secure, LogDir, _clock);

        Assert.Equal(0, log.DeleteOlderThan(TimeSpan.FromDays(30)));
        Assert.True(_fs.File.Exists(old));
        Assert.NotNull(log.LastError);
    }

    [Fact]
    public void DeleteOlderThan_with_missing_folder_returns_zero()
    {
        Assert.Equal(0, new ActionLog(_fs, LogDir, _clock).DeleteOlderThan(TimeSpan.FromDays(30)));
    }

    [Fact]
    public void DeleteOlderThan_rejects_negative_age()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new ActionLog(_fs, LogDir, _clock).DeleteOlderThan(TimeSpan.FromDays(-1)));
    }

    /// <summary>Like the real <see cref="ISecureFolder.EnsureSecure"/>, which creates the logs folder.</summary>
    private FakeSecureFolder SecureFolder()
    {
        _fs.Directory.CreateDirectory(LogDir);
        return new FakeSecureFolder(_fs);
    }

    private sealed class FixedClock(DateTimeOffset now, TimeZoneInfo? zone = null) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;

        public override TimeZoneInfo LocalTimeZone => zone ?? TimeZoneInfo.Utc;
    }
}
