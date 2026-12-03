using SaleOrd.Setup.Services;

namespace SaleOrd.Setup.Steps;

public sealed class SqlCheckStep : StepControl
{
    public override string Title => "SQL Server";

    private readonly Label _status = new() { Left = 20, Top = 20, AutoSize = true, MaximumSize = new Size(660, 0), Font = new Font("Segoe UI", 10) };
    private readonly Button _install = new() { Text = "Install SQL Server Express…", Left = 20, Top = 120, Width = 240, Height = 32, Visible = false };
    private readonly TextBox _log = new() { Left = 20, Top = 170, Width = 660, Height = 220, Multiline = true, ScrollBars = ScrollBars.Vertical, ReadOnly = true };

    public SqlCheckStep()
    {
        Controls.AddRange(new Control[] { _status, _install, _log });
        Style(_install);
        _install.Click += OnInstallClick;
    }

    protected override void Refreshed()
    {
        var instances = SqlServerDetector.GetInstances();
        if (instances.Count > 0)
        {
            Ctx.SqlServerFound = true;
            Ctx.DetectedInstance = instances[0];
            Ctx.SqlServer = SqlServerDetector.ToServerString(instances[0]);
            _status.Text = $"✓ SQL Server found: {string.Join(", ", instances)}\r\n" +
                           $"Will use server: {Ctx.SqlServer}\r\n\r\nClick Next to test the connection.";
            _install.Visible = false;
        }
        else
        {
            Ctx.SqlServerFound = false;
            _status.Text = "✗ No SQL Server instance detected on this machine.\r\n" +
                           "Click below to install SQL Server Express (instance: SQLEXPRESS).";
            _install.Visible = true;
        }
    }

    private async void OnInstallClick(object? sender, EventArgs e)
    {
        _install.Enabled = false;

        // Default the sa password used for the new instance; reused later for the
        // connection string if the user doesn't override it.
        if (Ctx.SqlPassword.Length == 0)
            Ctx.SqlPassword = "SaleOrd@123!";

        var workDir = Path.Combine(Path.GetTempPath(), "SaleOrdSql");
        var progress = new Progress<int>(p =>
            BeginInvoke(() => _status.Text = $"Installing SQL Express… {p}%"));

        var (ok, err) = await SqlExpressInstaller.EnsureInstalledAsync(
            workDir, Ctx.SqlPassword, Log, progress);

        if (ok)
        {
            Refreshed(); // re-detects the new SQLEXPRESS instance and updates Ctx
        }
        else
        {
            Log("ERROR: " + err);
            _install.Enabled = true;
        }
    }

    private void Log(string line) =>
        BeginInvoke(() => _log.AppendText(line + Environment.NewLine));

    public override bool CanAdvance(SaleOrd.Setup.Models.InstallContext ctx)
    {
        if (!ctx.SqlServerFound)
        {
            MessageBox.Show("SQL Server is required. Install Express or point setup at an existing instance.",
                "SQL Server", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
        return true;
    }
}
