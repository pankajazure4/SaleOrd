using SaleOrd.Setup.Models;
using SaleOrd.Setup.Steps;
using SaleOrd.Setup.Wizard;

namespace SaleOrd.Setup;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        var ctx = new InstallContext();

        // Inno Setup passes the chosen install dir: SaleOrd.Setup.exe /DIR="C:\Path"
        foreach (var arg in args)
        {
            if (arg.StartsWith("/DIR=", StringComparison.OrdinalIgnoreCase))
                ctx.InstallDir = arg["/DIR=".Length..].Trim('"');
        }

        var steps = new IWizardStep[]
        {
            new WelcomeStep(),
            new SqlCheckStep(),
            new ConnectionTestStep(),
            new MigrationStep(),
            new IisStep(),
            new SummaryStep(),
        };

        using var form = new WizardForm(steps, ctx);
        Application.Run(form);

        // 0 = completed, 1 = cancelled — Inno can branch on this exit code.
        return form.DialogResult == DialogResult.OK ? 0 : 1;
    }
}
