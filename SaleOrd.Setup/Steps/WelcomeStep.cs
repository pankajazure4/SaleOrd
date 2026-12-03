namespace SaleOrd.Setup.Steps;

public sealed class WelcomeStep : StepControl
{
    public override string Title => "Welcome";

    public WelcomeStep()
    {
        Controls.Add(new Label
        {
            Left = 4,
            Top = 8,
            AutoSize = true,
            Font = new Font("Segoe UI", 11),
            Text =
                "Welcome to SaleOrd Setup.\r\n\r\n" +
                "This wizard will:\r\n" +
                "   • Detect or install SQL Server Express\r\n" +
                "   • Create / upgrade the SaleOrd database\r\n" +
                "   • Configure the SaleOrd web app in IIS\r\n" +
                "   • Write the connection string into the deployed appsettings.json\r\n\r\n" +
                "Click Next to begin.",
        });
    }
}
