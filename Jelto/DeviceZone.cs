using System.Numerics;
using System.Runtime.InteropServices;

namespace Jelto;

/// <summary>The device's current UTC offset. TimeZoneInfo.Local keeps the zone the process started in, and
/// TimeZoneInfo.ClearCachedData would invalidate the zone objects the host app holds, so the zone is
/// looked up again each time instead.</summary>
internal static class DeviceZone
{
    private const string LocalTimeLink = "/etc/localtime", ZoneDirectory = "/zoneinfo/";
    private const long FileTimeAtUnixEpoch = 116444736000000000;
    private static readonly long minMs = DateTimeOffset.MinValue.ToUnixTimeMilliseconds(), maxMs = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();

    // An instant outside the platform calendar has offset 0, which makes its local day the UTC day.
    internal static long OffsetMs(BigInteger instant, bool pinned)
    {
        if (instant < minMs || instant > maxMs) return 0;
        var ms = (long)instant;
        try
        {
            // Windows converts with its live setting. That is the offset of now, which is what an
            // unpinned clock asks for.
            if (!pinned && OperatingSystem.IsWindows())
            {
                var utc = ms * 10000 + FileTimeAtUnixEpoch;
                if (FileTimeToLocalFileTime(in utc, out var local) != 0) return (local - utc) / 10000;
            }
            return (long)Zone(pinned).GetUtcOffset(DateTimeOffset.FromUnixTimeMilliseconds(ms)).TotalMilliseconds;
        }
        catch { return 0; }
    }
    private static TimeZoneInfo Zone(bool pinned)
    {
        // The Windows runtime ignores TZ. A pinned clock honours it everywhere.
        if ((pinned || !OperatingSystem.IsWindows()) && Environment.GetEnvironmentVariable("TZ") is { } name)
        {
            name = name.TrimStart(':');
            if (name == "") return TimeZoneInfo.Utc;
            return TimeZoneInfo.TryFindSystemTimeZoneById(name, out var named) ? named : TimeZoneInfo.Local;
        }
        if (!OperatingSystem.IsWindows() && File.ResolveLinkTarget(LocalTimeLink, false)?.FullName is { } target
            && target.LastIndexOf(ZoneDirectory, StringComparison.Ordinal) is >= 0 and var at
            && TimeZoneInfo.TryFindSystemTimeZoneById(target[(at + ZoneDirectory.Length)..], out var linked)) return linked;
        return TimeZoneInfo.Local;
    }

    [DllImport("kernel32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int FileTimeToLocalFileTime(in long utc, out long local);
}
