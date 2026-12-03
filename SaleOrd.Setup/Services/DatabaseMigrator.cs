using Microsoft.EntityFrameworkCore;
using SaleOrd.Data;

namespace SaleOrd.Setup.Services;

/// <summary>
/// Creates the database (if missing) and applies every pending EF Core
/// migration — via a project reference to SaleOrd.csproj, reusing the
/// exact same AppDbContext/Migrations the web app itself runs on every
/// startup (see Program.cs's own unconditional db.Database.Migrate() call).
///
/// Deliberately NOT a port of SyncMast.Setup's DatabaseMigrator, which runs
/// DbUp against embedded raw .sql files — SaleOrd already has a single
/// source of truth for its schema (EF migrations), so duplicating that as
/// a second SQL script trail here would just be two things to keep in
/// sync instead of one. Seeding (roles/demo company/admin user) is also
/// left to Program.cs's SeedAsync on the web app's own first start, not
/// re-run here, for the same reason.
/// </summary>
public static class DatabaseMigrator
{
    public static (bool Success, string? Error) Run(string connectionString, Action<string> log)
    {
        try
        {
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlServer(connectionString)
                .Options;

            using var db = new AppDbContext(options);

            log("Creating database (if missing) and applying migrations…");
            var pending = db.Database.GetPendingMigrations().ToList();
            if (pending.Count == 0 && db.Database.CanConnect())
                log("No pending migrations — database is already up to date.");
            else
                foreach (var m in pending)
                    log($"  Applying: {m}");

            db.Database.Migrate();
            log("Database schema is ready.");
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }
}
