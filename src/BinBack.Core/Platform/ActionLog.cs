using System.Globalization;
using System.IO.Abstractions;
using System.Text;
using System.Text.RegularExpressions;

namespace BinBack.Core.Platform;

/// <summary>
/// Text log of all actions (spec §7.3): one file per local day, <c>BinBack_yyyy-MM-dd.log</c> in the logs folder
/// (<c>%ProgramData%\BinBack\Logs\</c>), one line per action <c>yyyy-MM-dd HH:mm:ss | action | detail</c> in local
/// time, CRLF, UTF-8 without BOM.
/// </summary>
/// <remarks>
/// <para><b>Production</b> uses the <see cref="ISecureFolder"/> constructor (R38/R41): the logs folder is passed through
/// <see cref="ISecureFolder.EnsureSecure"/> (R54: once per day file and instance; again whenever that file is missing),
/// a missing day file is created by <see cref="ISecureFolder.CreateFile"/>
/// (owner Administrators, protected DACL), and an existing one is only appended to if it is no reparse point and
/// <see cref="ISecureFolder.HasTrustedOwner"/> accepts it. The <see cref="IFileSystem"/>-only constructor (brief
/// signature, tests) writes plainly and only rejects reparse points.</para>
/// <para><see cref="Write"/> never throws. A line that cannot be written is kept in <see cref="Pending"/> (R54: at most
/// <see cref="MaxPending"/> lines; the oldest are dropped and counted in <see cref="DroppedCount"/>) and the reason
/// in <see cref="LastError"/>; pending lines are written before the next line once writing works again (they keep their
/// own timestamps). <c>|</c>, CR and LF in <c>action</c> and CR/LF in <c>detail</c> (plus the Unicode line separators
/// U+0085/U+2028/U+2029) become spaces, so no text can forge a line. All members are thread-safe.</para>
/// </remarks>
public sealed partial class ActionLog
{
    public const string FilePrefix = "BinBack_";
    public const string FileExtension = ".log";
    /// <summary>R54: cap of <see cref="Pending"/>.</summary>
    public const int MaxPending = 1000;

    private const string DateFormat = "yyyy-MM-dd";
    private const string NewLine = "\r\n";

    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private readonly IFileSystem _fs;
    private readonly ISecureFolder? _secureFolder;
    private readonly string _logDir;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private readonly List<string> _pending = [];
    private string? _lastError;
    private long _droppedCount;
    private string? _securedFile;

    /// <summary>Plain log over <paramref name="fs"/> (no owner checks; for tests and non-elevated use).</summary>
    public ActionLog(IFileSystem fs, string logDir, TimeProvider? clock = null)
        : this(fs, null, logDir, clock)
    {
    }

    /// <summary>Production log: folder and files secured through <paramref name="secureFolder"/> (R38/R41).</summary>
    public ActionLog(IFileSystem fs, ISecureFolder? secureFolder, string logDir, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(fs);
        ArgumentException.ThrowIfNullOrWhiteSpace(logDir);
        _fs = fs;
        _secureFolder = secureFolder;
        _logDir = logDir;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Lines not yet written (oldest first), without line breaks.</summary>
    public IReadOnlyList<string> Pending
    {
        get
        {
            lock (_gate)
                return _pending.ToArray();
        }
    }

    /// <summary>Unwritten lines dropped (oldest first) because <see cref="Pending"/> was full.</summary>
    public long DroppedCount
    {
        get
        {
            lock (_gate)
                return _droppedCount;
        }
    }

    /// <summary>Why the last <see cref="Write"/> or <see cref="DeleteOlderThan"/> failed; null after success.</summary>
    public string? LastError
    {
        get
        {
            lock (_gate)
                return _lastError;
        }
    }

    /// <summary>Path of the log file for the given local day.</summary>
    public string FilePathFor(DateTime localDay) =>
        _fs.Path.Combine(_logDir, FilePrefix + localDay.ToString(DateFormat, CultureInfo.InvariantCulture) + FileExtension);

    /// <summary>Appends one line to today's file. Never throws.</summary>
    public void Write(string action, string detail)
    {
        lock (_gate)
        {
            string line;
            DateTime now;
            try
            {
                now = _clock.GetLocalNow().DateTime;
                line = string.Create(CultureInfo.InvariantCulture,
                    $"{now:yyyy-MM-dd HH:mm:ss} | {Clean(action, removePipe: true)} | {Clean(detail, removePipe: false)}");
            }
            catch (Exception ex)
            {
                _lastError = $"Log line could not be formatted: {ex.Message}";
                return;
            }

            _pending.Add(line);
            if (_pending.Count > MaxPending)
            {
                _droppedCount += _pending.Count - MaxPending;
                _pending.RemoveRange(0, _pending.Count - MaxPending);
            }
            try
            {
                var text = new StringBuilder();
                foreach (var pendingLine in _pending)
                    text.Append(pendingLine).Append(NewLine);
                AppendToDayFile(FilePathFor(now), Utf8NoBom.GetBytes(text.ToString()));
                _pending.Clear();
                _lastError = null;
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
            }
        }
    }

    /// <summary>
    /// Deletes this log's day files (<c>BinBack_yyyy-MM-dd.log</c>, exact name, valid date) whose date lies before
    /// the local day of now − <paramref name="maxAge"/>. Only the log folder itself (non-recursive); reparse points,
    /// files the secure folder does not trust and a reparse-point/untrusted log folder are skipped. Other files are never
    /// touched. Returns the number of deleted files; errors go to <see cref="LastError"/>, never thrown.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxAge"/> is negative.</exception>
    public int DeleteOlderThan(TimeSpan maxAge)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAge, TimeSpan.Zero);
        lock (_gate)
        {
            var deleted = 0;
            try
            {
                if (!_fs.Directory.Exists(_logDir))
                    return 0;
                if (!IsTrustedExisting(_logDir))
                {
                    _lastError = $"Log folder '{_logDir}' is a reparse point or not owned by Administrators/SYSTEM.";
                    return 0;
                }

                var cutoff = (_clock.GetLocalNow().DateTime - maxAge).Date;
                foreach (var file in _fs.Directory.EnumerateFiles(_logDir, FilePrefix + "*" + FileExtension,
                             SearchOption.TopDirectoryOnly).ToArray())
                {
                    var match = DayFileName().Match(_fs.Path.GetFileName(file));
                    if (!match.Success
                        || !DateTime.TryParseExact(match.Groups[1].Value, DateFormat, CultureInfo.InvariantCulture,
                            DateTimeStyles.None, out var day)
                        || day >= cutoff)
                        continue;
                    try
                    {
                        if (!IsTrustedExisting(file))
                            continue;
                        _fs.File.Delete(file);
                        deleted++;
                    }
                    catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                    {
                        // vanished since the listing (e.g. a second instance): nothing to delete, next file
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        _lastError = ex.Message;
                    }
                }
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
            }
            return deleted;
        }
    }

    private void AppendToDayFile(string path, byte[] bytes)
    {
        // R54: the folder check runs once per day file; a missing file (new day, deleted) is checked again
        if (_secureFolder is not null && !(_securedFile == path && _fs.File.Exists(path)))
        {
            _securedFile = null;
            _secureFolder.EnsureSecure(_logDir);
            _securedFile = path;
        }
        if (_secureFolder is null && !_fs.Directory.Exists(_logDir))
            _fs.Directory.CreateDirectory(_logDir);

        if (!_fs.File.Exists(path))
        {
            try
            {
                using var created = _secureFolder?.CreateFile(path)
                                    ?? _fs.File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                created.Write(bytes);
                return;
            }
            catch (IOException) when (_fs.File.Exists(path))
            {
                // created by someone else in the meantime: append below, after the same checks as any existing file
            }
        }

        if (!IsTrustedExisting(path))
            throw new IOException($"Log file '{path}' is a reparse point or not owned by Administrators/SYSTEM.");
        using var stream = _fs.File.Open(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        stream.Write(bytes);
    }

    /// <summary>No reparse point, and (with a secure folder) owned by Administrators or SYSTEM.</summary>
    private bool IsTrustedExisting(string path) =>
        (_fs.File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0
        && (_secureFolder is null || _secureFolder.HasTrustedOwner(path));

    private static string Clean(string? text, bool removePipe)
    {
        if (string.IsNullOrEmpty(text))
            return "";
        var builder = new StringBuilder(text.Length);
        foreach (var c in text)
            builder.Append(IsLineBreak(c) || (removePipe && c == '|') ? ' ' : c);
        return builder.ToString();
    }

    // CR, LF, NEL, LINE SEPARATOR, PARAGRAPH SEPARATOR
    private static bool IsLineBreak(char c) => c is (char)0x0D or (char)0x0A or (char)0x85 or (char)0x2028 or (char)0x2029;

    [GeneratedRegex(@"\ABinBack_(\d{4}-\d{2}-\d{2})\.log\z", RegexOptions.CultureInvariant)]
    private static partial Regex DayFileName();
}
