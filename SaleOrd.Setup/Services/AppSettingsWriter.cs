using System.Text.Json;
using System.Text.Json.Nodes;
using SaleOrd.Setup.Models;

namespace SaleOrd.Setup.Services;

/// <summary>
/// Patches the deployed web app's appsettings.json with the connection
/// string the admin entered/tested earlier in the wizard — preserves every
/// other key (TallySync, TallySettings, Logging, AllowedHosts) rather than
/// overwriting the whole file, same approach as SyncMast.Setup's
/// AppSettingsWriter. Simpler than that one: SaleOrd's installer only ever
/// needs to touch ConnectionStrings:DefaultConnection — there's no
/// install-time Tally URL or secondary exe settings file to patch here
/// (Tally sync is configured separately, inside SaleOrd.SyncAgent's own
/// Config tab, or in-app under Settings for a WebApp-mode install).
/// </summary>
public static class AppSettingsWriter
{
    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

    public static void WriteWebAppSettings(InstallContext ctx)
    {
        var path = Path.Combine(ctx.WebAppDir, "appsettings.json");
        var root = Load(path);

        root["ConnectionStrings"] ??= new JsonObject();
        root["ConnectionStrings"]!["DefaultConnection"] = ctx.BuildConnectionString();

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, root.ToJsonString(Pretty));
    }

    private static JsonObject Load(string path) =>
        File.Exists(path)
            ? JsonNode.Parse(File.ReadAllText(path))?.AsObject() ?? new JsonObject()
            : new JsonObject();
}
