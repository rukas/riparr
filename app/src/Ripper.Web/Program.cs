using Ripper.Core.Configuration;
using Ripper.Infrastructure;
using Ripper.Web.Components;
using Ripper.Web.Services;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

// Bind app options (appsettings + env overrides) and register Ripper services.
builder.Services.Configure<RipperOptions>(builder.Configuration.GetSection(RipperOptions.SectionName));
builder.Services.AddRipperInfrastructure();

// Per-circuit scan/rip flow state so navigation between pages doesn't lose an in-progress scan/rip.
builder.Services.AddScoped<SessionState>();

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
