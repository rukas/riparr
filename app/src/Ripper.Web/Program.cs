using Ripper.Core.Configuration;
using Ripper.Infrastructure;
using Ripper.Web.Components;
using Ripper.Web.Services;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

// Runtime settings overrides edited on the /settings page. Registered last so it wins over
// appsettings + env defaults, and reloadOnChange so saves apply live via IOptionsMonitor.
builder.Configuration.AddJsonFile(
    SettingsService.ResolvePath(builder.Environment.ContentRootPath),
    optional: true, reloadOnChange: true);

// Bind app options (appsettings + env overrides + settings file) and register Ripper services.
builder.Services.Configure<RipperOptions>(builder.Configuration.GetSection(RipperOptions.SectionName));
builder.Services.AddRipperInfrastructure();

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
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
