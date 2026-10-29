using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace DataMosher.Server;

/// <summary>
/// Ce que les deux hôtes partagent, l'application web (DataMosher.WebHost)
/// comme la fenêtre native (DataMosher.Desktop) : l'API sous <c>/api</c> et le
/// front Angular à la racine.
/// </summary>
public static class DataMosherServer
{
    /// <summary>Services de l'API, et accès aux fichiers du front.</summary>
    public static WebApplicationBuilder AddDataMosher(this WebApplicationBuilder builder)
    {
        // Le front vit dans le wwwroot de cette bibliothèque. Depuis bin/, en
        // développement comme dans la fenêtre native, ses fichiers ne sont
        // visibles qu'à travers le manifeste des ressources statiques, que
        // l'hôte ne charge de lui-même qu'en environnement Development. Une
        // fois publiés, ils sont copiés dans le wwwroot de l'hôte et l'appel ne
        // fait plus rien.
        builder.WebHost.UseStaticWebAssets();

        // Erreurs imprévues en ProblemDetails : le front lit leur « detail » comme celui des refus
        builder.Services.AddProblemDetails();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<Ffmpeg>();
        builder.Services.AddSingleton<MoshSessionStore>();
        builder.Services.AddHostedService<MoshSessionSweeper>();
        builder.Services.ConfigureHttpJsonOptions(o =>
            o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        return builder;
    }

    /// <summary>Front à la racine, API sous <c>/api</c>.</summary>
    public static WebApplication MapDataMosher(this WebApplication app)
    {
        app.MapStaticAssets();
        app.MapDataMosherApi();

        // Une adresse d'API inconnue répond 404, plutôt que la page du front
        app.MapFallback("/api/{**rest}", () => Results.NotFound());
        // L'application tient en une page : toute autre adresse y retombe
        app.MapFallbackToFile("index.html");
        return app;
    }
}
