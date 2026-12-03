namespace SaleOrd.Setup.Models;

// Single mutable state object passed through every wizard step — same
// shape/role as SyncMast.Setup's own InstallContext. InstallDir comes from
// Inno's "/DIR=" parameter (see Program.cs); everything else is filled in
// by the admin as they step through the wizard.
public class InstallContext
{
    public string InstallDir { get; set; } = "";

    // Where the published web app was copied to by the Inno installer's
    // [Files] section (payload\WebApp -> {app}\WebApp) — derived, not
    // entered by the admin.
    public string WebAppDir => Path.Combine(InstallDir, "WebApp");

    // --- SQL Server detection (SqlCheckStep) ---
    public bool SqlServerFound { get; set; }
    public string? DetectedInstance { get; set; }

    // --- Connection (ConnectionTestStep) ---
    public string SqlServer { get; set; } = @"localhost\SQLEXPRESS";
    public string SqlDatabase { get; set; } = "SaleOrd";
    public string SqlUser { get; set; } = "sa";
    public string SqlPassword { get; set; } = "";
    public bool SqlUseWindowsAuth { get; set; }
    public bool ConnectionVerified { get; set; }

    // --- Migration (MigrationStep) ---
    public bool MigrationSucceeded { get; set; }

    // --- IIS (IisStep) ---
    public string SiteName { get; set; } = "SaleOrd";
    public string AppPoolName { get; set; } = "SaleOrd";
    public int Port { get; set; } = 8090;
    public bool IisAvailable { get; set; }
    public bool IisSiteCreated { get; set; }

    // Surfaced read-only on the Summary step so the person running the
    // install knows what to log in with — these are exactly the values
    // Program.cs's own SeedAsync creates on first run, not re-derived or
    // written by this wizard.
    public string SeededAdminEmail { get; } = "admin@saleord.local";
    public string SeededAdminPassword { get; } = "Admin@123";

    // db parameter lets ConnectionTestStep probe "master" (the target
    // database may not exist yet, so connecting straight to SqlDatabase
    // would fail even with perfectly good credentials) while
    // DatabaseMigrator/AppSettingsWriter use the real target database.
    public string BuildConnectionString(string? db = null)
    {
        var database = db ?? SqlDatabase;
        var auth = SqlUseWindowsAuth
            ? "Trusted_Connection=True;"
            : $"User Id={SqlUser};Password={SqlPassword};";
        return $"Server={SqlServer};Database={database};{auth}TrustServerCertificate=True;";
    }
}
