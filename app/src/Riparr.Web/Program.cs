using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Infrastructure;
using Riparr.Infrastructure.Agents;
using Riparr.Infrastructure.Configuration;
using Riparr.Web.Agents;
using Riparr.Web.Components;
using Riparr.Web.Configuration;
using Riparr.Web.Endpoints;
using Riparr.Web.Services;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

// User settings live in SQLite (edited on the /settings page, auto-saved per field). The store is built
// here — before DI — because it also backs a configuration source. Its database sits under DataPath, which
// is itself bootstrap config read from appsettings/env (it can't live in the DB it locates).
var dataPath = builder.Configuration[$"{RiparrOptions.SectionName}:{nameof(RiparrOptions.DataPath)}"]
    ?? new RiparrOptions().DataPath;
var settingsStore = SqliteSettingsStore.ForDataPath(dataPath);

// Project the settings table into the Riparr config section, inserted just below the *application*
// environment-variable source (the last one — the host also adds an early, DOTNET_-prefixed env source
// before appsettings). This puts the DB above appsettings but below env vars: the DB wins over appsettings
// defaults, but a Riparr__* env var still wins over — and locks — a field in the UI. Reloading (on save)
// re-reads the table so IOptionsMonitor consumers update without a restart.
var settingsSource = new SqliteSettingsConfigurationSource(settingsStore);
var envSourceIndex = LastEnvironmentVariablesSourceIndex(builder.Configuration.Sources);
if (envSourceIndex >= 0) builder.Configuration.Sources.Insert(envSourceIndex, settingsSource);
else builder.Configuration.Sources.Add(settingsSource);

// Bind app options (appsettings + settings DB + env overrides) and register Riparr services. Mock mode
// (dev-only flag) swaps in fixture-driven drive/MakeMKV/DiscDB services — read here at startup because
// those services are singletons.
builder.Services.Configure<RiparrOptions>(builder.Configuration.GetSection(RiparrOptions.SectionName));
builder.Services.AddRiparrInfrastructure(
    builder.Configuration.GetValue<bool>($"{RiparrOptions.SectionName}:Mock:Enabled"),
    builder.Configuration.GetValue($"{RiparrOptions.SectionName}:Drives:Local", true));

// Riparr Agents: other PCs' drives. Bootstrap-only, like Mock: the hub and upload endpoint exist only when on.
var agentsEnabled = builder.Configuration.GetValue<bool>($"{RiparrOptions.SectionName}:Agents:Enabled");
if (agentsEnabled)
{
    builder.Services.AddRiparrAgentHub();
    // What the server knows about each agent's drives, for the agent's own window.
    builder.Services.AddHostedService<AgentSummaryWorker>();
}

// The same store instance backs both the config source above and the write path used by the UI/endpoints.
builder.Services.AddSingleton<ISettingsStore>(settingsStore);

// Per-circuit scan/rip flow state so navigation between pages doesn't lose an in-progress scan/rip.
builder.Services.AddScoped<SessionState>();
// Rips started from Home Assistant: a SessionState of their own, so the Review screen's defaults and rules apply.
builder.Services.AddSingleton<RemoteRipService>();
builder.Services.AddScoped<SettingsWriter>();
// Shell overlay state (the settings modal), shared between the top bar and any page that raises it.
builder.Services.AddScoped<UiState>();

static int LastEnvironmentVariablesSourceIndex(IList<IConfigurationSource> sources)
{
    for (var i = sources.Count - 1; i >= 0; i--)
        if (sources[i] is EnvironmentVariablesConfigurationSource) return i;
    return -1;
}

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

if (agentsEnabled)
{
    app.MapAgentEndpoints();
    // Paired agents' drives are listed (offline) from startup, so they keep their places on the board.
    app.Services.GetRequiredService<AgentRegistry>();
}

app.MapStaticAssets();
app.MapMediaEndpoints();
app.MapContributionEndpoints();
app.MapStatusEndpoints();
app.MapLibraryEndpoints();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
