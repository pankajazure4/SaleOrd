using Microsoft.Data.SqlClient;

namespace SaleOrd.Setup.Steps;

public sealed class ConnectionTestStep : StepControl
{
    public override string Title => "Database Connection";

    private readonly TextBox _server;
    private readonly TextBox _db;
    private readonly TextBox _user;
    private readonly TextBox _pass;
    private readonly CheckBox _winAuth;
    private readonly Button _test;
    private readonly Label _result;

    public ConnectionTestStep()
    {
        Controls.Add(Lbl("SQL Server", 20, 24));
        _server = Txt("", 170, 22); Controls.Add(_server);

        Controls.Add(Lbl("Database", 20, 64));
        _db = Txt("", 170, 62); Controls.Add(_db);

        _winAuth = new CheckBox { Text = "Use Windows Authentication", Left = 170, Top = 100, Width = 260 };
        _winAuth.CheckedChanged += (_, _) => ToggleAuth();
        Controls.Add(_winAuth);

        Controls.Add(Lbl("User Id", 20, 140));
        _user = Txt("", 170, 138); Controls.Add(_user);

        Controls.Add(Lbl("Password", 20, 180));
        _pass = Txt("", 170, 178); _pass.UseSystemPasswordChar = true; Controls.Add(_pass);

        _test = Btn("Test Connection", 170, 220);
        _test.Click += OnTestClick;
        Controls.Add(_test);

        _result = new Label { Left = 20, Top = 258, AutoSize = true, MaximumSize = new Size(660, 0), Font = new Font("Segoe UI", 10) };
        Controls.Add(_result);
    }

    protected override void Refreshed()
    {
        _server.Text = Ctx.SqlServer;
        _db.Text = Ctx.SqlDatabase;
        _user.Text = Ctx.SqlUser;
        _pass.Text = Ctx.SqlPassword;
        _winAuth.Checked = Ctx.SqlUseWindowsAuth;
        ToggleAuth();
    }

    private void ToggleAuth()
    {
        _user.Enabled = _pass.Enabled = !_winAuth.Checked;
    }

    private void Persist()
    {
        Ctx.SqlServer = _server.Text.Trim();
        Ctx.SqlDatabase = _db.Text.Trim();
        Ctx.SqlUseWindowsAuth = _winAuth.Checked;
        Ctx.SqlUser = _user.Text.Trim();
        Ctx.SqlPassword = _pass.Text;
    }

    private async void OnTestClick(object? sender, EventArgs e)
    {
        Persist();
        _test.Enabled = false;
        _result.Text = "Testing…";
        Ctx.ConnectionVerified = false;

        // Probe "master" — the target database (SqlDatabase) may not exist
        // yet, so connecting straight to it would fail even with perfectly
        // good server credentials.
        var (ok, err) = await Task.Run(() => TryConnect(Ctx.BuildConnectionString("master")));
        if (ok)
        {
            Ctx.ConnectionVerified = true;
            _result.ForeColor = Color.Green;
            _result.Text = "✓ Connection successful. Click Next to apply database migrations.";
        }
        else
        {
            _result.ForeColor = Color.Firebrick;
            _result.Text = "✗ Connection failed:\r\n" + err;
        }
        _test.Enabled = true;
    }

    private static (bool, string?) TryConnect(string cs)
    {
        try
        {
            using var conn = new SqlConnection(cs);
            conn.Open();
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public override bool CanAdvance(SaleOrd.Setup.Models.InstallContext ctx)
    {
        Persist();
        if (!ctx.ConnectionVerified)
        {
            MessageBox.Show("Please test the connection successfully before continuing.",
                "Connection", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
        return true;
    }
}
