using BlazorBlueprint.Components;
using Restaurant.ServiceDefaults;
using Restaurant.Web;
using Restaurant.Web.Components;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddBlazorBlueprintComponents();

// No retries: a request that timed out may still have reserved a table, and repeating it would reserve another.
builder.Services.AddHttpClient(
    RestaurantClient.Name, client => client.BaseAddress = new Uri(builder.Configuration["Restaurant:Api"] ?? "http://localhost:5180"));
builder.Services.AddScoped<Session>();
builder.Services.AddScoped<RestaurantClient>();

var app = builder.Build();
app.UseAntiforgery();
app.MapStaticAssets();
app.MapServiceDefaults();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
app.Run();
