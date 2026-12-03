using SaleOrd.Setup.Models;

namespace SaleOrd.Setup.Wizard;

/// <summary>
/// Host window: shows one IWizardStep at a time with Back / Next / Cancel.
/// Steps are supplied in order; the final step's Next becomes "Finish".
/// Ported from SyncMast.Setup's WizardForm — same shape, same button/header
/// layout, just the SaleOrd accent color and title.
/// </summary>
public sealed class WizardForm : Form
{
    private readonly IReadOnlyList<IWizardStep> _steps;
    private readonly InstallContext _ctx;
    private int _index;

    private readonly Label _header = new();
    private readonly Panel _content = new();
    private readonly Button _back = new();
    private readonly Button _next = new();
    private readonly Button _cancel = new();
    private readonly Panel _footer;
    private static readonly Color Accent = Color.FromArgb(79, 70, 229); // Indigo, matches the web app's new palette

    public WizardForm(IReadOnlyList<IWizardStep> steps, InstallContext ctx)
    {
        _steps = steps;
        _ctx = ctx;

        Text = "SaleOrd Setup";
        ClientSize = new Size(780, 580);
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        BackColor = Color.White;
        Font = new Font("Segoe UI", 9.5F);

        _header.Dock = DockStyle.Top;
        _header.Height = 60;
        _header.Font = new Font("Segoe UI Semibold", 14, FontStyle.Bold);
        _header.TextAlign = ContentAlignment.MiddleLeft;
        _header.Padding = new Padding(24, 0, 0, 0);
        _header.BackColor = Accent;
        _header.ForeColor = Color.White;

        _content.Dock = DockStyle.Fill;
        _content.Padding = new Padding(24, 16, 24, 8);
        _content.BackColor = Color.White;

        _footer = new Panel { Dock = DockStyle.Bottom, Height = 62, BackColor = Color.FromArgb(245, 247, 250) };
        var rule = new Panel { Dock = DockStyle.Top, Height = 1, BackColor = Color.FromArgb(225, 228, 232) };
        _footer.Controls.Add(rule);

        ConfigureButton(_cancel, "Cancel", primary: false);
        ConfigureButton(_next, "Next ›", primary: true);
        ConfigureButton(_back, "‹ Back", primary: false);
        _cancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        _next.Click += (_, _) => GoNext();
        _back.Click += (_, _) => GoBack();
        _footer.Controls.AddRange(new Control[] { _back, _next, _cancel });
        _footer.SizeChanged += (_, _) => LayoutFooterButtons();

        Controls.Add(_content);
        Controls.Add(_footer);
        Controls.Add(_header);

        LayoutFooterButtons();
        ShowStep(0);
    }

    // Positions the three buttons from the right edge of the (now-docked) footer.
    private void LayoutFooterButtons()
    {
        const int w = 92, h = 34, y = 16, gap = 8, margin = 16;
        int right = _footer.ClientSize.Width - margin;
        _cancel.SetBounds(right - w, y, w, h);
        _next.SetBounds(right - 2 * w - gap, y, w, h);
        _back.SetBounds(right - 3 * w - 2 * gap, y, w, h);
    }

    private static void ConfigureButton(Button b, string text, bool primary)
    {
        b.Text = text;
        b.Width = 92;
        b.Height = 34;
        b.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
        b.FlatStyle = FlatStyle.Flat;
        b.FlatAppearance.BorderSize = primary ? 0 : 1;
        b.FlatAppearance.BorderColor = Color.FromArgb(205, 210, 216);
        b.Cursor = Cursors.Hand;
        if (primary)
        {
            b.BackColor = Accent;
            b.ForeColor = Color.White;
        }
        else
        {
            b.BackColor = Color.White;
            b.ForeColor = Color.FromArgb(50, 56, 66);
        }
    }

    private void ShowStep(int index)
    {
        _index = index;
        var step = _steps[index];
        step.OnEnter(_ctx);

        _header.Text = $"   {index + 1}/{_steps.Count}   {step.Title}";
        _content.Controls.Clear();
        step.View.Dock = DockStyle.Fill;
        _content.Controls.Add(step.View);

        _back.Enabled = index > 0;
        _next.Text = index == _steps.Count - 1 ? "Finish" : "Next ›";
    }

    private void GoNext()
    {
        if (!_steps[_index].CanAdvance(_ctx))
            return;

        if (_index == _steps.Count - 1)
        {
            DialogResult = DialogResult.OK;
            Close();
            return;
        }
        ShowStep(_index + 1);
    }

    private void GoBack()
    {
        if (_index > 0)
            ShowStep(_index - 1);
    }
}
