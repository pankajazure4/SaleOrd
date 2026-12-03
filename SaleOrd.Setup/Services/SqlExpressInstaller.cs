using System.Diagnostics;

namespace SaleOrd.Setup.Services;

/// <summary>
/// Obtains and silently installs SQL Server Express when no instance is detected.
/// Ported verbatim from SyncMast.Setup — nothing app-specific here, this is
/// generic SQL Express bootstrap/download/extract/install plumbing.
///
/// Full chain (each step skipped if already done):
///   1. Resolve the SSEI bootstrapper — bundled under &lt;app&gt;\prereq, else download it.
///   2. Use the bootstrapper to download the Core media (SQLEXPR_x64_ENU.exe).
///   3. Extract the self-extracting media to a temp folder.
///   4. Run setup.exe unattended → instance SQLEXPRESS, mixed auth, sa password, TCP on.
///
/// Everything is logged; on failure we point at SQL's own Summary.txt.
/// </summary>
public static class SqlExpressInstaller
{
    // SSEI (Web bootstrapper) for SQL Server 2022 Express — small, then pulls the media.
    public const string SseiBootstrapperUrl = "https://go.microsoft.com/fwlink/?linkid=2216019";
    private const string BootstrapperFileName = "SQL2022-SSEI-Expr.exe";
    public const string InstanceName = "SQLEXPRESS";

    /// <summary>
    /// Ensures SQL Express is installed. <paramref name="workDir"/> is a writable
    /// scratch folder (e.g. %TEMP%\SaleOrdSql). Returns success + error text.
    /// </summary>
    public static async Task<(bool Success, string? Error)> EnsureInstalledAsync(
        string workDir, string saPassword, Action<string> log, IProgress<int>? percent = null)
    {
        try
        {
            Directory.CreateDirectory(workDir);

            var bootstrapper = await ResolveBootstrapperAsync(workDir, log, percent);
            if (bootstrapper == null)
                return (false, "Could not obtain the SQL Express bootstrapper.");

            var mediaExe = await DownloadMediaAsync(bootstrapper, workDir, log);
            if (mediaExe == null)
                return (false, "SQL Express media download failed. See log.");

            var setupExe = ExtractMedia(mediaExe, Path.Combine(workDir, "extract"), log);
            if (setupExe == null)
                return (false, "Could not extract SQL Express media.");

            return RunSetup(setupExe, saPassword, log);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    // --- 1. bootstrapper: prefer bundled, else download ---
    private static async Task<string?> ResolveBootstrapperAsync(
        string workDir, Action<string> log, IProgress<int>? percent)
    {
        var bundled = Path.Combine(AppContext.BaseDirectory, "prereq", BootstrapperFileName);
        if (File.Exists(bundled))
        {
            log($"Using bundled bootstrapper: {bundled}");
            return bundled;
        }

        var dest = Path.Combine(workDir, BootstrapperFileName);
        if (File.Exists(dest) && new FileInfo(dest).Length > 0)
        {
            log("Bootstrapper already downloaded.");
            return dest;
        }

        log("Downloading SQL Express bootstrapper…");
        return await DownloadFileAsync(SseiBootstrapperUrl, dest, log, percent) ? dest : null;
    }

    // --- 2. download the Core media via the bootstrapper ---
    private static async Task<string?> DownloadMediaAsync(
        string bootstrapper, string workDir, Action<string> log)
    {
        var mediaDir = Path.Combine(workDir, "media");
        Directory.CreateDirectory(mediaDir);

        var existing = Directory.GetFiles(mediaDir, "SQLEXPR*x64*.exe");
        if (existing.Length > 0)
        {
            log("Media already present, skipping download.");
            return existing[0];
        }

        log("Downloading SQL Express media (this can take several minutes)…");
        var args = $"/ACTION=Download /MEDIATYPE=Core /MEDIAPATH=\"{mediaDir}\" /QUIET";
        var (ok, code) = await Task.Run(() => RunProcess(bootstrapper, args, log));
        if (!ok)
        {
            log($"Bootstrapper download exited with code {code}.");
            return null;
        }

        var files = Directory.GetFiles(mediaDir, "SQLEXPR*x64*.exe");
        return files.Length > 0 ? files[0] : null;
    }

    // --- 3. extract the self-extracting media ---
    private static string? ExtractMedia(string mediaExe, string targetDir, Action<string> log)
    {
        var setupExe = Path.Combine(targetDir, "setup.exe");
        if (File.Exists(setupExe))
        {
            log("Media already extracted.");
            return setupExe;
        }

        Directory.CreateDirectory(targetDir);
        log("Extracting SQL Express media…");
        // SQLEXPR self-extractor: /q quiet, /x:<dir> extract only (no install)
        var (ok, code) = RunProcess(mediaExe, $"/q /x:\"{targetDir}\"", log);
        if (!ok)
        {
            log($"Extraction exited with code {code}.");
            return null;
        }
        return File.Exists(setupExe) ? setupExe : null;
    }

    // --- 4. unattended install ---
    private static (bool, string?) RunSetup(string setupExe, string saPassword, Action<string> log)
    {
        var args =
            "/QS /ACTION=Install /FEATURES=SQLEngine " +
            $"/INSTANCENAME={InstanceName} " +
            "/SECURITYMODE=SQL " +
            $"/SAPWD=\"{saPassword}\" " +
            "/SQLSYSADMINACCOUNTS=\"BUILTIN\\Administrators\" " +
            "/TCPENABLED=1 /IACCEPTSQLSERVERLICENSETERMS /HIDECONSOLE";

        log("Installing SQL Server Express (instance: " + InstanceName + ")…");
        var (ok, code) = RunProcess(setupExe, args, log);
        if (ok)
        {
            log("SQL Server Express installed.");
            return (true, null);
        }
        // 3010 = success, reboot required.
        if (code == 3010)
        {
            log("SQL Server Express installed (reboot recommended).");
            return (true, null);
        }
        return (false,
            $"SQL setup exited with code {code}. " +
            @"See %ProgramFiles%\Microsoft SQL Server\160\Setup Bootstrap\Log\Summary.txt");
    }

    // --- helpers ---
    private static (bool Success, int ExitCode) RunProcess(string exe, string args, Action<string> log)
    {
        var psi = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var proc = Process.Start(psi)!;
        proc.OutputDataReceived += (_, e) => { if (e.Data != null) log(e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (e.Data != null) log(e.Data); };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        proc.WaitForExit();
        return (proc.ExitCode == 0, proc.ExitCode);
    }

    private static async Task<bool> DownloadFileAsync(
        string url, string dest, Action<string> log, IProgress<int>? percent)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
            using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            resp.EnsureSuccessStatusCode();

            var total = resp.Content.Headers.ContentLength ?? -1L;
            await using var src = await resp.Content.ReadAsStreamAsync();
            await using var dst = File.Create(dest);

            var buffer = new byte[81920];
            long read = 0;
            int n;
            while ((n = await src.ReadAsync(buffer)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, n));
                read += n;
                if (total > 0)
                    percent?.Report((int)(read * 100 / total));
            }
            log($"Downloaded {read / 1024 / 1024} MB → {Path.GetFileName(dest)}");
            return true;
        }
        catch (Exception ex)
        {
            log("Download failed: " + ex.Message);
            return false;
        }
    }
}
