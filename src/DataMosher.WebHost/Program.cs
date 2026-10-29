using DataMosher.Server;

// DataMosher dans le navigateur : l'API sous /api et le front Angular à la
// racine, tels que DataMosher.Server les décrit. La fenêtre native
// (DataMosher.Desktop) sert exactement la même chose.
var builder = WebApplication.CreateBuilder(args);
builder.AddDataMosher();

var app = builder.Build();
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler();
    app.UseHsts();
}
app.MapDataMosher();
app.Run();
