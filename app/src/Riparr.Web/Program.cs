using Riparr.Core.Configuration;
using Riparr.Infrastructure;
using Riparr.Web.Components;
using Riparr.Web.Endpoints;
using Riparr.Web.Services;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

// Runtime settings overrides edited on the /settings page. Registered last so it wins over
// appsettings + env defaults, and reloadOnChange so saves apply live via IOptionsMonitor.
builder.Configuration.AddJsonFile(
    SettingsService.ResolvePath(builder.Environment.ContentRootPath),
    optional: true, reloadOnChange: true);

// Bind app options (appsettings + env overrides + settings file) and register Riparr services.
// Mock mode (dev-only flag) swaps in fixture-driven drive/MakeMKV/DiscDB services — read here at
// startup because those services are singletons.
builder.Services.Configure<RiparrOptions>(builder.Configuration.GetSection(RiparrOptions.SectionName));
builder.Services.AddRiparrInfrastructure(
    builder.Configuration.GetValue<bool>($"{RiparrOptions.SectionName}:Mock:Enabled"));

// Per-circuit scan/rip flow state so navigation between pages doesn't lose an in-progress scan/rip.
builder.Services.AddScoped<SessionState>();
builder.Services.AddScoped<SettingsService>();

var app = builder.Build();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseHttpsRedirection();

app.UseAntiforgery();

app.MapStaticAssets();
app.MapMediaEndpoints();
app.MapContributionEndpoints();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
