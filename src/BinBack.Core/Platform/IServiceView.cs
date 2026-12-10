namespace BinBack.Core.Platform;

/// <summary>One Windows service as registered under <c>HKLM\SYSTEM\CurrentControlSet\Services</c>.</summary>
/// <param name="Name">Service (key) name.</param>
/// <param name="ImagePath">
/// Command line of the service binary with the kernel prefixes resolved: <c>\SystemRoot\</c> → <c>%SystemRoot%\</c>,
/// a <c>System32\…</c>-relative path → <c>%SystemRoot%\System32\…</c>, <c>\??\</c> removed. May still contain
/// quotes, arguments and environment variables.
/// </param>
/// <param name="IsDriver">
/// True for kernel/file-system/adapter/recognizer drivers (<c>Type &amp; 0xF ≠ 0</c>) and whenever <c>Type</c> cannot be
/// read (fail-safe: drivers are only ever shown, never deleted).
/// </param>
public sealed record ServiceInfo(string Name, string ImagePath, bool IsDriver);

/// <summary>Read-only list of the registered services.</summary>
public interface IServiceView
{
    /// <summary>All services with a readable, non-empty <c>ImagePath</c>. Never throws; failures yield fewer entries.</summary>
    IReadOnlyList<ServiceInfo> List();
}
