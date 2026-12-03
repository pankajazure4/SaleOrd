using SaleOrd.Setup.Models;
using SaleOrd.Setup.Wizard;

namespace SaleOrd.Setup.Steps;

/// <summary>Common base for wizard steps to cut UserControl boilerplate.</summary>
public abstract class StepControl : UserControl, IWizardStep
{
    public abstract string Title { get; }
    public Control View => this;

    protected InstallContext Ctx { get; private set; } = null!;

    public virtual void OnEnter(InstallContext ctx)
    {
        Ctx = ctx;
        Refreshed();
    }

    /// <summary>Override to sync the UI from Ctx each time the step is shown.</summary>
    protected virtual void Refreshed() { }

    public virtual bool CanAdvance(InstallContext ctx) => true;

    protected static readonly Color Accent = Color.FromArgb(79, 70, 229); // Indigo

    protected StepControl()
    {
        BackColor = Color.White;
        Font = new Font("Segoe UI", 9.5F);
        AutoScroll = true; // if content ever exceeds the area (e.g. high DPI), scroll instead of clip
    }

    // --- tiny layout helpers (flat-modern style to match the app) ---
    protected static Label Lbl(string text, int x, int y, int w = 140) =>
        new() { Text = text, Left = x, Top = y, Width = w, AutoSize = false,
                ForeColor = Color.FromArgb(60, 66, 76) };

    protected static TextBox Txt(string value, int x, int y, int w = 280) =>
        new() { Text = value, Left = x, Top = y, Width = w, BorderStyle = BorderStyle.FixedSingle };

    protected static Button Btn(string text, int x, int y, int w = 160)
    {
        var b = new Button
        {
            Text = text, Left = x, Top = y, Width = w, Height = 32,
            FlatStyle = FlatStyle.Flat, BackColor = Accent, ForeColor = Color.White,
            Cursor = Cursors.Hand,
        };
        b.FlatAppearance.BorderSize = 0;
        return b;
    }

    /// <summary>Applies the flat-accent look to a button created inline.</summary>
    protected static void Style(Button b)
    {
        b.FlatStyle = FlatStyle.Flat;
        b.BackColor = Accent;
        b.ForeColor = Color.White;
        b.Cursor = Cursors.Hand;
        b.FlatAppearance.BorderSize = 0;
    }
}
