using DataMosher.Desktop;
using DataMosher.Server;
using Photino.NET;

// ------------------------------------------------------------------
// Fenêtre native pour DataMosher — sans navigateur, macOS et Windows.
//
// Photino.Blazor (le pont Blazor "Hybrid") a un bug de course au démarrage
// non résolu en amont : "There is no browser renderer with ID 3", reproduit
// sur .NET 8 et 9 (cf. DataBender.Desktop, où ce contournement a été validé
// en premier). Il bloque le premier rendu.
//
// Kestrel tourne donc dans CE process et sert exactement ce que sert l'app
// web : l'API et le front Angular de DataMosher.Server. Photino.NET "brut"
// (sans .Blazor) ouvre juste une fenêtre native chargeant l'URL locale —
// comme un navigateur le ferait, mais sans barre d'adresse, sans onglets,
// et sans jamais lancer Safari.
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

        builder.AddDataMosher();

        // Exporter : la WebView ne télécharge pas comme un navigateur. Le
        // serveur ouvre ce dialogue « Enregistrer sous », puis écrit lui-même
        // le fichier à l'endroit choisi.
        var saveDialog = new PhotinoSaveFileDialog();
        builder.Services.AddSingleton<ISaveFileDialog>(saveDialog);

        var app = builder.Build();
        app.MapDataMosher();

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
        saveDialog.Attach(window);

        // Windows : l'icône de la fenêtre, reprise par la barre de titre et la
        // barre des tâches. Sur macOS, le Dock prend celle du bundle
        // (AppIcon.icns). Photino lève une exception si le fichier manque :
        // une icône absente ne doit pas empêcher l'app de s'ouvrir.
        var icon = Path.Combine(AppContext.BaseDirectory, "AppIcon.ico");
        if (OperatingSystem.IsWindows() && File.Exists(icon))
            window.SetIconFile(icon);

        // Bloque jusqu'à la fermeture de la fenêtre par l'utilisateur, puis on
        // arrête proprement Kestrel avant de quitter le process. Puis on
        // dispose l'hôte : c'est ce qui dispose ses services, dont le store
        // des vidéos, qui lâche les buffers et supprime le dossier de travail
        // (sources, mosh.avi, clips). Arrêté sans être disposé, l'hôte le
        // laissait derrière lui à chaque lancement.
        window.WaitForClose();

        app.StopAsync().GetAwaiter().GetResult();
        app.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
