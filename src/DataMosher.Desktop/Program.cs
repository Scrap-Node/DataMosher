using DataMosher.Ui;
using Photino.NET;

// ------------------------------------------------------------------
// Fenêtre native pour DataMosher — sans navigateur, macOS et Windows.
//
// Photino.Blazor (le pont Blazor "Hybrid") a un bug de course au démarrage
// non résolu en amont : "There is no browser renderer with ID 3", reproduit
// sur .NET 8 et 9 (cf. DataBender.Desktop, où ce contournement a été validé
// en premier). Il bloque le premier rendu.
//
// On contourne entièrement ce pont cassé : Kestrel + Blazor Server tournent
// normalement dans CE process (exactement le même moteur que l'app web,
// déjà testée), et Photino.NET "brut" (sans .Blazor) ouvre juste une
// fenêtre native chargeant l'URL locale — comme un navigateur le ferait,
// mais sans barre d'adresse, sans onglets, et sans jamais lancer Safari.
// ------------------------------------------------------------------

internal static class Program
{
    // Contraintes de threading, sous peine de fenêtre blanche sous Windows.
    // Photino capture le thread courant à la construction de PhotinoWindow et
    // y démarre la boucle de messages ; WebView2 (le moteur de rendu Windows)
    // exige que ce soit un thread STA doté d'une pompe de messages.
    //
    // D'où deux règles, toutes deux respectées par l'exemple officiel
    // Photino.HelloPhotino.StaticFileServer :
    //   1. [STAThread] sur un Main explicite — impossible avec des
    //      instructions de haut niveau, dont le Main généré est MTA ;
    //   2. aucun "await" avant la création de la fenêtre — la suite d'un
    //      await reprend sur un thread du pool, MTA et sans pompe de
    //      messages, où WebView2 échoue silencieusement à s'initialiser
    //      (la fenêtre s'ouvre, mais reste vide).
    // macOS ignore [STAThread] et tolérait le thread du pool : le bug ne se
    // voyait donc que sous Windows.
    [STAThread]
    private static void Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory,
        });

        // 127.0.0.1:0 : on laisse l'OS choisir un port libre, jamais de conflit
        // avec une autre instance ou un autre service local.
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        builder.Services.AddRazorComponents()
            .AddInteractiveServerComponents();

        // InputFile passe par le circuit SignalR de Blazor Server : sans
        // relever cette limite (32 Ko par défaut), l'upload d'une vidéo
        // échouerait bien avant d'atteindre FfmpegImport.
        builder.Services.Configure<Microsoft.AspNetCore.SignalR.HubOptions>(o =>
            o.MaximumReceiveMessageSize = 300 * 1024 * 1024);

        var app = builder.Build();

        app.UseAntiforgery();
        app.MapStaticAssets();
        // JPEG de lecture (voir le plan §7) : même endpoint HTTP local que
        // DataMosher.App, servi par le même Kestrel in-process.
        app.MapMoshPlayback();
        app.MapRazorComponents<DataMosher.Desktop.App>()
            .AddInteractiveServerRenderMode();

        // Démarrage synchrone volontaire (cf. règle 2 ci-dessus).
        app.Start();

        var url = app.Urls.First();

        var window = new PhotinoWindow()
            .SetTitle("DataMosher")
            .SetUseOsDefaultLocation(false)
            .SetLeft(80)
            .SetTop(60)
            .SetSize(1440, 900)
            .SetMinSize(1000, 620)
            .SetResizable(true)
            .Load(url);

        // Bloque jusqu'à la fermeture de la fenêtre par l'utilisateur, puis on
        // arrête proprement Kestrel avant de quitter le process.
        window.WaitForClose();

        app.StopAsync().GetAwaiter().GetResult();
    }
}
