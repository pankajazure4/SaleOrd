using SaleOrd.Setup.Models;

namespace SaleOrd.Setup.Wizard;

/// <summary>
/// A single page in the setup wizard. Implemented by UserControls in /Steps.
/// </summary>
public interface IWizardStep
{
    /// <summary>Heading shown in the wizard header.</summary>
    string Title { get; }

    /// <summary>The control rendered in the content area (usually `this`).</summary>
    Control View { get; }

    /// <summary>Called every time the step becomes visible. Refresh UI from ctx here.</summary>
    void OnEnter(InstallContext ctx);

    /// <summary>
    /// Gate for the Next button. Return false (and show your own message) to block
    /// navigation — e.g. connection not yet verified, migration not yet run.
    /// </summary>
    bool CanAdvance(InstallContext ctx);
}
