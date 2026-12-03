using System.Diagnostics;
using SaleOrd.Setup.Services;

namespace SaleOrd.Setup.Steps;

public sealed class SummaryStep : StepControl
{
    public override string Title => "Finish";

    private readonly Button _apply = new() { Text = "Apply Configuration", Left = 20, Top = 16, Width = 200, Height = 32 };
    private readonly Button _openSite = new() { Text = "Open Site in Browser", Left = 240, Top = 16, Width = 200, Height = 32, Visible = false };
    private readonly TextBox _log = new() { Left = 20, Top = 60, Width = 660, Height = 330, Multiline = true, ScrollBars = ScrollBars.Vertical, ReadOnly = true, Font = new Font("Consolas", 9) };
    private bool _applied;

    public SummaryStep()
    {
        Controls.AddRange(new Control[] { _apply, _openSite, _log });
        Style(_apply);
        Style(_openSite);
        _apply.Click += OnApplyClick;
        _openSite.Click += (_, _) => Process.Start(new ProcessStartInfo($"http://localhost:{Ctx.Port}") { UseShellExecute = true });
    }

    protected override void Refreshed()
    {
        _log.Text =
            "About to apply final configuration:\r\n" +
            $"  Install dir : {Ctx.InstallDir}\r\n" +
            $"  SQL Server  : {Ctx.SqlServer}\r\n" +
            $"  Database    : {Ctx.SqlDatabase}\r\n" +
            $"  Web app     : http://localhost:{Ctx.Port} ({Ctx.SiteName})\r\n\r\n" +
            "Click 'Apply Configuration' to write appsettings.json and finish setup.\r\n";
    }

    private void OnApplyClick(object? sender, EventArgs e)
    {
        try
        {
            AppSettingsWriter.WriteWebAppSettings(Ctx);
            Log("✓ Web app appsettings.json updated.");

            WriteInstallRegistry();
            Log("✓ Install info recorded (for clean uninstall).");

            _applied = true;
            _openSite.Visible = true;
            Log("");
            Log("Setup complete. Log in at the URL above with:");
            Log($"  Email    : {Ctx.SeededAdminEmail}");
            Log($"  Password : {Ctx.SeededAdminPassword}");
            Log("");
            Log("(Change this password after first login — Settings > My Account.)");
            Log("");
            Log("Click Finish.");
        }
        catch (Exception ex)
        {
            Log("✗ " + ex.Message);
        }
    }

    /// <summary>
    /// Records the chosen IIS site/pool + install dir so the uninstaller can
    /// remove exactly what was created (site name may differ from the
    /// default) — read back by SaleOrd.iss's CurUninstallStepChanged.
    /// </summary>
    private void WriteInstallRegistry()
    {
        using var key = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(@"SOFTWARE\SaleOrd");
        key.SetValue("InstallDir", Ctx.InstallDir);
        key.SetValue("IisSiteName", Ctx.SiteName);
        key.SetValue("IisAppPool", Ctx.AppPoolName);
        key.SetValue("Database", Ctx.SqlDatabase);
    }

    private void Log(string line) => _log.AppendText(line + Environment.NewLine);

    public override bool CanAdvance(SaleOrd.Setup.Models.InstallContext ctx)
    {
        if (!_applied)
        {
            MessageBox.Show("Click 'Apply Configuration' to finish setup.",
                "Finish", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return false;
        }
        return true;
    }
}
