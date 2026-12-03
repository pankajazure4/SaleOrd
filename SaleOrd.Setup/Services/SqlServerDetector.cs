using Microsoft.Win32;

namespace SaleOrd.Setup.Services;

/// <summary>
/// Detects locally installed SQL Server instances via the registry.
/// Ported verbatim from SyncMast.Setup — same detection mechanism applies
/// to any SQL Server install, nothing SaleOrd-specific here.
/// </summary>
public static class SqlServerDetector
{
    private const string InstanceKey =
        @"SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL";

    /// <summary>Returns installed instance names (e.g. "MSSQLSERVER", "SQLEXPRESS").</summary>
    public static IReadOnlyList<string> GetInstances()
    {
        try
        {
            using var key = RegistryKey
                .OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                .OpenSubKey(InstanceKey);
            return key?.GetValueNames() ?? Array.Empty<string>();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>Turns an instance name into a usable server string (".\\SQLEXPRESS" etc.).</summary>
    public static string ToServerString(string instance) =>
        instance.Equals("MSSQLSERVER", StringComparison.OrdinalIgnoreCase)
            ? "localhost"
            : $".\\{instance}";
}
