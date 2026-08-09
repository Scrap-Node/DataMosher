using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace DataMosher.Ui;

/// <summary>
/// Sert les JPEG de lecture en HTTP local plutôt que via le circuit SignalR
/// (voir le plan §7, "Transport") : pousser plusieurs Mo de JPEG par
/// <c>DotNetStreamReference</c>, comme le font <c>setImage</c>/<c>download</c>
/// pour une seule image, bloquerait l'UI le temps du transfert. Les deux
/// hôtes font déjà tourner Kestrel (<c>DataMosher.App</c>, et
/// <c>DataMosher.Desktop</c> qui héberge Blazor Server in-process derrière
/// Photino) — brancher <see cref="MapMoshPlayback"/> y est une ligne.
/// </summary>
public static class PlaybackEndpoints
{
    // sessionId (le GUID "N" que Home.razor.cs utilise déjà comme nom de
    // dossier de session, _sessionDir) -> dossier de session sur disque.
    // Statique : partagé par toutes les requêtes HTTP de tous les circuits
    // Blazor Server actifs dans ce process — un circuit par onglet/fenêtre,
    // chacun avec sa propre session, donc son propre sessionId.
    private static readonly ConcurrentDictionary<string, string> Sessions = new();

    /// <summary>À appeler dès qu'une session connaît son dossier (import
    /// réussi). Avant ça, ou après <see cref="Unregister"/>, une requête sur
    /// ce sessionId échoue en 404 plutôt que de risquer de servir un dossier
    /// devenu invalide.</summary>
    public static void Register(string sessionId, string sessionDirectory) =>
        Sessions[sessionId] = sessionDirectory;

    /// <summary>À appeler quand le composant se dispose — <c>Home.razor.cs</c>
    /// supprime lui-même <c>_sessionDir</c> à ce moment-là (voir
    /// <c>Dispose</c>), donc le registre doit être nettoyé au même instant :
    /// sinon il grossirait sans fin sur la durée de vie du process, et une
    /// requête tardive pourrait tenter de lire un dossier déjà effacé.</summary>
    public static void Unregister(string sessionId) => Sessions.TryRemove(sessionId, out _);

    /// <summary>Dossier racine des JPEG d'un "clip" logique pour une
    /// session : <c>clipId</c> vaut le littéral "orig" pour les frames
    /// sources (fixes pour toute la durée de la session — <c>source.avi</c>
    /// ne change jamais), ou le hash combiné (montage + destruction, voir
    /// <c>Home.razor.cs</c>) pour un rendu moshé. Utilisé aussi bien pour
    /// écrire (l'extraction, côté composant) que pour lire (cette classe).</summary>
    public static string PlaybackDirectory(string sessionDirectory, string clipId, string kind) =>
        Path.Combine(sessionDirectory, "playback", clipId, kind);

    public static void MapMoshPlayback(this IEndpointRouteBuilder app)
    {
        app.MapGet("/moshplay/{sessionId}/{clipId}/{kind}/{index:int}.jpg",
            (string sessionId, string clipId, string kind, int index, HttpContext ctx) =>
            {
                if (index < 0 || (kind != "orig" && kind != "mosh"))
                    return Results.NotFound();

                // Rien n'est concaténé avant d'avoir été validé : un
                // sessionId qui n'est pas EXACTEMENT une clé enregistrée
                // échoue déjà au TryGetValue, et IsSafeSegment ferme la
                // porte à tout séparateur de chemin dans clipId même si le
                // registre était un jour mal alimenté — défense en
                // profondeur, pas la seule barrière.
                if (!IsSafeSegment(sessionId) || !Sessions.TryGetValue(sessionId, out var sessionDir))
                    return Results.NotFound();
                if (!IsSafeSegment(clipId))
                    return Results.NotFound();

                string path = Path.Combine(PlaybackDirectory(sessionDir, clipId, kind), $"{index}.jpg");
                if (!File.Exists(path))
                    return Results.NotFound();

                // clipId encode un hash combiné (ou le littéral "orig",
                // tout aussi stable pour la durée de la session) : le
                // contenu à cette URL ne change jamais tant que le
                // sessionId reste valide, "immutable" est donc honnête,
                // pas optimiste.
                ctx.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
                return Results.File(path, "image/jpeg");
            });
    }

    /// <summary>Alphanumérique + tiret/underscore uniquement, non vide,
    /// borné en longueur. Le sessionId réel (GUID "N") et le clipId réel
    /// (hash hex, ou "orig") respectent tous les deux ce format sans effort —
    /// ce n'est donc jamais la contrainte gênante, juste la garantie qu'un
    /// "../" ou un encodage d'URL fantaisiste n'atteint jamais
    /// Path.Combine.</summary>
    private static bool IsSafeSegment(string s)
    {
        if (string.IsNullOrEmpty(s) || s.Length > 128) return false;
        foreach (char c in s)
        {
            bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c is '-' or '_';
            if (!ok) return false;
        }
        return true;
    }
}
