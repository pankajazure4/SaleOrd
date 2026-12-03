using SaleOrd.Setup.Services;

namespace SaleOrd.Setup.Steps;

public sealed class MigrationStep : StepControl
{
    public override string Title => "Database Setup";

    private readonly Button _run = new() { Text = "Create / Update Database", Left = 20, Top = 16, Width = 220, Height = 32 };
    private readonly TextBox _log = new() { Left = 20, Top = 60, Width = 660, Height = 330, Multiline = true, ScrollBars = ScrollBars.Vertical, ReadOnly = true, Font = new Font("Consolas", 9) };
    private bool _done;

    public MigrationStep()
    {
        Controls.AddRange(new Control[] { _run, _log });
        Style(_run);
        _run.Click += OnRunClick;
    }

    protected override void Refreshed()
    {
        if (!_done)
            _log.Text = "Ready. This creates the database if missing and applies any pending EF Core migrations.\r\n";
    }

    private async void OnRunClick(object? sender, EventArgs e)
    {
        _run.Enabled = false;
        _done = false;

        var (ok, err) = await Task.Run(() =>
            DatabaseMigrator.Run(Ctx.BuildConnectionString(), Log));

        if (ok)
        {
            _done = true;
            Ctx.MigrationSucceeded = true;
            Log("✓ Database is ready.");
        }
        else
        {
            Log("✗ Migration failed: " + err);
            _run.Enabled = true;
        }
    }

    private void Log(string line) =>
        BeginInvoke(() => _log.AppendText(line + Environment.NewLine));

    public override bool CanAdvance(SaleOrd.Setup.Models.InstallContext ctx)
    {
        if (!_done)
        {
            MessageBox.Show("Run the database setup before continuing.",
                "Database", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
        return true;
    }
}
