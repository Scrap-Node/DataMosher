using DataMosher.App.Components;
using DataMosher.Ui;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

// InputFile passe par le circuit SignalR de Blazor Server : sans relever
// cette limite (32 Ko par défaut), l'upload d'une vidéo échouerait bien
// avant d'atteindre FfmpegImport.
builder.Services.Configure<Microsoft.AspNetCore.SignalR.HubOptions>(o =>
    o.MaximumReceiveMessageSize = 300 * 1024 * 1024);

var app = builder.Build();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}

app.UseAntiforgery();

app.MapStaticAssets();
// JPEG de lecture (voir le plan §7) : HTTP local, pas le circuit SignalR —
// une ligne, le reste vit dans DataMosher.Ui/PlaybackEndpoints.cs (partagé
// avec DataMosher.Desktop).
app.MapMoshPlayback();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode()
    // Home.razor (avec son @page "/") vit dans DataMosher.Ui, pas dans cet
    // assembly : le <Router AdditionalAssemblies="..."> de Routes.razor
    // suffit pour la navigation côté client une fois le circuit ouvert,
    // mais PAS pour la toute première requête HTTP — MapRazorComponents a
    // son propre mécanisme de découverte de pages, indépendant du Router,
    // et ne regarde par défaut que l'assembly de App. Sans cette ligne,
    // "/" 404 avant même d'atteindre Blazor ("/Error", resté dans cet
    // assembly, fonctionnait déjà — c'est ce qui a permis d'isoler le bug,
    // voir DataBender.App).
    .AddAdditionalAssemblies(typeof(DataMosher.Ui.Pages.Home).Assembly);

app.Run();
