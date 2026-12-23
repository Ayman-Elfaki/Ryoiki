using BlazorBlueprint.Components;
using Shop.ServiceDefaults;
using Shop.Web;
using Shop.Web.Components;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddBlazorBlueprintComponents();

// No retries: a request that timed out may still have opened an order, and repeating it would open another.
builder.Services.AddHttpClient(ShopClient.Name, client => client.BaseAddress = new Uri(builder.Configuration["Shop:Api"] ?? "http://localhost:5080"));
builder.Services.AddScoped<Session>();
builder.Services.AddScoped<ShopClient>();

var app = builder.Build();
app.UseAntiforgery();
app.MapStaticAssets();
app.MapServiceDefaults();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
app.Run();
