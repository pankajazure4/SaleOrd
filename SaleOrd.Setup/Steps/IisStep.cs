using SaleOrd.Setup.Services;

namespace SaleOrd.Setup.Steps;

public sealed class IisStep : StepControl
{
    public override string Title => "Web App (IIS)";

    private readonly TextBox _site;
    private readonly TextBox _port;
    private readonly Button _create;
    private readonly Button _enableIis;
    private readonly Label _status;
    private readonly TextBox _log;

    public IisStep()
    {
        Controls.Add(Lbl("Site name", 20, 24));
        _site = Txt("", 170, 22); Controls.Add(_site);

        Controls.Add(Lbl("Port", 20, 64));
        _port = Txt("", 170, 62, 100); Controls.Add(_port);

        _create = Btn("Create Website", 170, 100);
        _create.Click += OnCreateClick;
        Controls.Add(_create);

        _enableIis = Btn("Enable IIS…", 340, 100, 140);
        _enableIis.Click += OnEnableIisClick;
        Controls.Add(_enableIis);

        _status = new Label { Left = 20, Top = 140, AutoSize = true, MaximumSize = new Size(660, 0), Font = new Font("Segoe UI", 10) };
        Controls.Add(_status);

        _log = new TextBox { Left = 20, Top = 200, Width = 660, Height = 190, Multiline = true, ScrollBars = ScrollBars.Vertical, ReadOnly = true, Font = new Font("Consolas", 9) };
        Controls.Add(_log);
    }

    protected override void Refreshed()
    {
        _site.Text = Ctx.SiteName;
        _port.Text = Ctx.Port.ToString();

        Ctx.IisAvailable = IisConfigurator.IsIisInstalled();
        _status.Text = Ctx.IisAvailable
            ? "✓ IIS is installed."
            : "✗ IIS not detected. Click 'Enable IIS' to turn on the Windows feature.";
        _create.Enabled = Ctx.IisAvailable;
        _enableIis.Visible = !Ctx.IisAvailable;
    }

    private async void OnEnableIisClick(object? sender, EventArgs e)
    {
        _enableIis.Enabled = false;
        var (ok, err) = await Task.Run(() => IisConfigurator.EnsureIisInstalled(Log));
        if (ok)
            Refreshed(); // re-detects; hides the button, enables Create
        else
        {
            Log("✗ " + err);
            _enableIis.Enabled = true;
        }
    }

    private async void OnCreateClick(object? sender, EventArgs e)
    {
        Ctx.SiteName = _site.Text.Trim();
        if (!int.TryParse(_port.Text.Trim(), out var port))
        {
            MessageBox.Show("Enter a valid port.", "Port", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        Ctx.Port = port;

        if (!IisConfigurator.IsPortFree(port))
        {
            Log($"WARN: Port {port} already bound by another site.");
            return;
        }

        _create.Enabled = false;
        var (ok, err) = await Task.Run(() => IisConfigurator.CreateSite(Ctx, Log));
        if (ok)
        {
            Ctx.IisSiteCreated = true;
            Log($"✓ Web app available at http://localhost:{port}");
        }
        else
        {
            Log("✗ " + err);
            _create.Enabled = true;
        }
    }

    private void Log(string line) =>
        BeginInvoke(() => _log.AppendText(line + Environment.NewLine));

    public override bool CanAdvance(SaleOrd.Setup.Models.InstallContext ctx)
    {
        // IIS site creation is desirable but allow skipping if IIS truly absent;
        // gate only when IIS is present but the site wasn't created yet.
        if (ctx.IisAvailable && !ctx.IisSiteCreated)
        {
            var r = MessageBox.Show("Website not created yet. Continue anyway?",
                "IIS", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            return r == DialogResult.Yes;
        }
        return true;
    }
}
