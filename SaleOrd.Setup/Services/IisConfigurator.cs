using System.Diagnostics;
using Microsoft.Web.Administration;
using SaleOrd.Setup.Models;

namespace SaleOrd.Setup.Services;

/// <summary>
/// Creates/updates the IIS site + app pool for the SaleOrd web app.
/// Requires the IIS role and the ASP.NET Core Hosting Bundle (installed by the
/// Inno prerequisite step before this runs). Ported from SyncMast.Setup's
/// IisConfigurator — the IIS mechanics are identical for any ASP.NET Core
/// app, only the site/pool names and physical path (ctx.WebAppDir) differ.
/// </summary>
public static class IisConfigurator
{
    /// <summary>True if IIS is installed (W3SVC service / inetsrv present).</summary>
    public static bool IsIisInstalled()
    {
        try
        {
            using var _ = new ServerManager();
            return File.Exists(Environment.ExpandEnvironmentVariables(
                @"%windir%\system32\inetsrv\appcmd.exe"));
        }
        catch
        {
            return false; // Microsoft.Web.Administration throws if IIS isn't present
        }
    }

    /// <summary>
    /// Enables the IIS Windows features required to host an ASP.NET Core app (via DISM).
    /// The ASP.NET Core Module itself comes from the Hosting Bundle (Inno prerequisite).
    /// Requires elevation — the wizard runs as admin.
    /// </summary>
    public static (bool Success, string? Error) EnsureIisInstalled(Action<string> log)
    {
        if (IsIisInstalled())
        {
            log("IIS already installed.");
            return (true, null);
        }

        log("Enabling IIS Windows features (this may take a minute)…");
        string[] features =
        {
            "IIS-WebServerRole", "IIS-WebServer", "IIS-CommonHttpFeatures",
            "IIS-StaticContent", "IIS-DefaultDocument", "IIS-HttpErrors",
            "IIS-HealthAndDiagnostics", "IIS-HttpLogging",
            "IIS-Security", "IIS-RequestFiltering",
            "IIS-Performance", "IIS-HttpCompressionStatic",
            "IIS-WebServerManagementTools", "IIS-ManagementConsole",
            "IIS-ISAPIExtensions", "IIS-ISAPIFilter", "IIS-ApplicationInit",
        };

        var dism = Environment.ExpandEnvironmentVariables(@"%windir%\system32\dism.exe");
        var args = "/online /enable-feature /norestart /all " +
                   string.Join(" ", Array.ConvertAll(features, f => "/featurename:" + f));

        try
        {
            var psi = new ProcessStartInfo(dism, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var proc = Process.Start(psi)!;
            proc.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) log(e.Data!.Trim()); };
            proc.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) log(e.Data!.Trim()); };
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            proc.WaitForExit();

            // 0 = ok, 3010 = ok + reboot required
            if (proc.ExitCode is 0 or 3010)
            {
                log(proc.ExitCode == 3010 ? "IIS enabled (reboot recommended)." : "IIS enabled.");
                return (true, null);
            }
            return (false, $"DISM exited with code {proc.ExitCode}.");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>True if no other site/process is bound to the port.</summary>
    public static bool IsPortFree(int port)
    {
        try
        {
            using var mgr = new ServerManager();
            foreach (var site in mgr.Sites)
                foreach (var b in site.Bindings)
                    if (b.EndPoint?.Port == port)
                        return false;
            return true;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// Creates the app pool (No Managed Code, for ASP.NET Core out-of-process/in-process)
    /// and the website pointing at the deployed web app folder.
    /// </summary>
    public static (bool Success, string? Error) CreateSite(InstallContext ctx, Action<string> log)
    {
        try
        {
            using var mgr = new ServerManager();

            if (mgr.ApplicationPools[ctx.AppPoolName] == null)
            {
                var pool = mgr.ApplicationPools.Add(ctx.AppPoolName);
                pool.ManagedRuntimeVersion = ""; // "No Managed Code" — required for ASP.NET Core
                pool.ManagedPipelineMode = ManagedPipelineMode.Integrated;
                log($"Created app pool '{ctx.AppPoolName}'.");
            }

            if (mgr.Sites[ctx.SiteName] == null)
            {
                var site = mgr.Sites.Add(ctx.SiteName, "http", $"*:{ctx.Port}:", ctx.WebAppDir);
                site.Applications[0].ApplicationPoolName = ctx.AppPoolName;
                log($"Created site '{ctx.SiteName}' on port {ctx.Port}.");
            }

            mgr.CommitChanges();
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }
}
