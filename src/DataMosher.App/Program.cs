using DataMosher.App.Components;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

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
