using LANCommander.Server.Endpoints;

namespace LANCommander.Server.Startup;

public static class Endpoints
{
    public static void AddControllers(this WebApplicationBuilder builder)
    {
        builder.Services.AddControllers().AddJsonOptions(static x =>
        {
            x.JsonSerializerOptions.ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles;
        });
    }

    public static WebApplication MapEndpoints(this WebApplication app)
    {
        app.UseEndpoints(endpoints =>
        {
            endpoints.MapAuthenticationEndpoints();
            endpoints.MapAuthApiEndpoints();
            endpoints.MapChatEndpoints();
            endpoints.MapDownloadEndpoints();
            endpoints.MapExportEndpoints();
            endpoints.MapGameEndpoints();
            endpoints.MapDepotEndpoints();
            endpoints.MapArchivesEndpoints();
            endpoints.MapPeerToPeerEndpoints();
            endpoints.MapUploadEndpoints();
            endpoints.MapProfileEndpoints();
            endpoints.MapPlaySessionsEndpoints();
            endpoints.MapMatchEndpoints();
            endpoints.MapMediaEndpoints();
            endpoints.MapKeysEndpoints();
            endpoints.MapLauncherEndpoints();
            endpoints.MapLibraryEndpoints();
            endpoints.MapRedistributablesEndpoints();
            endpoints.MapModulesEndpoints();
            endpoints.MapToolsEndpoints();
            endpoints.MapIssueEndpoints();
            endpoints.MapSaveEndpoints();
            endpoints.MapServerEndpoints();
            endpoints.MapServerFileEndpoints();
            endpoints.MapSettingsEndpoints();
            endpoints.MapWebhookEndpoints();
            endpoints.MapEventEndpoints();
            endpoints.MapLogEndpoints();
            endpoints.MapHqEndpoints();
            endpoints.MapMetadataEndpoints();
            endpoints.MapTagEndpoints();
        endpoints.MapScriptEndpoints();
            endpoints.MapPluginEndpoints();
            endpoints.MapPluginPackageEndpoints();
            endpoints.MapLauncherPluginEndpoints();
            endpoints.MapControllers();
            endpoints.MapFallbackToPage("/_Host");
        });

        return app;
    }
}