using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Hosting.WindowsServices;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Infrastructure;
using Riparr.Infrastructure.Agents;
using Riparr.Infrastructure.Configuration;
using Riparr.Web.Agents;
using Riparr.Web.Auth;
using Riparr.Web.Components;
using Riparr.Web.Configuration;
using Riparr.Web.Endpoints;
using Riparr.Web.Services;

// Where relative paths (DataPath "data", the default Output folders) and the web files resolve from:
//  - Windows service (the MSI install): the app folder for web files; %ProgramData%\Riparr for data, so it
//    survives upgrades and isn't under Program Files. A service otherwise starts in System32.
//  - A published build (the release zip/tar.gz, Docker): its own folder, wherever it's started from.
//  - dotnet run: unchanged - the project folder, with web files from the static web assets manifest.
var contentRoot = (string?)null;
var appDir = AppContext.BaseDirectory;
if (WindowsServiceHelpers.IsWindowsService())
{
    contentRoot = appDir;
    var serviceHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Riparr");
    Directory.CreateDirectory(serviceHome);
    Directory.SetCurrentDirectory(serviceHome);
}
else if (Directory.Exists(Path.Combine(appDir, "wwwroot")))
{
    contentRoot = appDir;
    Directory.SetCurrentDirectory(appDir);
}

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = contentRoot });
builder.Services.AddWindowsService(o => o.ServiceName = "Riparr");
// A blank Riparr__* variable counts as unset (Unraid passes every template variable, filled in or not), and
// the short names (PLEX_TOKEN for Riparr__Plex__Token) work too. See SettingKeys.ShortNames.
ConfigurationLayering.IgnoreBlankRiparrVariables(builder.Configuration.Sources);

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

// Who may call what: sign-in for the pages (off until set up), and the status API's, the extension's and the
// agents' own keys. Every endpoint is covered unless it says otherwise - see RiparrAuth.
builder.Services.AddRiparrAuth();

// User settings live in SQLite (edited on the /settings page, auto-saved per field). The store is built
// here - before DI - because it also backs a configuration source. Its database sits under DataPath, which
// is itself bootstrap config read from appsettings/env (it can't live in the DB it locates).
var dataPath = builder.Configuration[$"{RiparrOptions.SectionName}:{nameof(RiparrOptions.DataPath)}"]
    ?? new RiparrOptions().DataPath;
// A new install (no settings database yet) starts at the setup page, which offers sign-in; an upgraded one
// keeps working as it did, with sign-in off until someone sets it up.
var freshInstall = !File.Exists(Path.Combine(Path.GetFullPath(dataPath), "riparr-settings.db"));
var settingsStore = SqliteSettingsStore.ForDataPath(dataPath);
if (freshInstall) settingsStore.Set("Auth:SetupPending", "true");

// The keys that protect the sign-in cookie and form tokens live with the data, so a restart (or a new Docker
// container) doesn't sign everyone out.
builder.Services.AddDataProtection()
    .SetApplicationName("Riparr")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(Path.GetFullPath(dataPath), "keys")));

// Project the settings table into the Riparr config section, inserted just below the *application*
// environment-variable source (the last one - the host also adds an early, DOTNET_-prefixed env source
// before appsettings). This puts the DB above appsettings but below env vars: the DB wins over appsettings
// defaults, but a Riparr__* env var still wins over - and locks - a field in the UI. Reloading (on save)
// re-reads the table so IOptionsMonitor consumers update without a restart. Just below the DB sits an
// optional {DataPath}/appsettings.json that upgrades never replace (see ConfigurationLayering).
var settingsSource = new SqliteSettingsConfigurationSource(settingsStore);
ConfigurationLayering.AddRiparrSources(builder.Configuration.Sources, dataPath, settingsSource);

// Bind app options (appsettings + settings DB + env overrides) and register Riparr services. Mock mode
// (dev-only flag) swaps in fixture-driven drive/MakeMKV/DiscDB services - read here at startup because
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

var app = builder.Build();

// Behind a reverse proxy Riparr lists in Auth:TrustedProxies: the client's real address and scheme, before anything
// (HTTPS redirection, sign-in, the lockout) looks at them.
app.UseRiparrForwardedHeaders();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseHttpsRedirection();

app.UseAuthentication();
app.UseRiparrLocalNetwork();
app.UseAuthorization();
app.UseRiparrClientAddress();
app.UseRiparrSetupRedirect();
app.UseAntiforgery();

if (agentsEnabled)
{
    app.MapAgentEndpoints();
    // Paired agents' drives are listed (offline) from startup, so they keep their places on the board.
    app.Services.GetRequiredService<AgentRegistry>();
}
else app.MapAgentsOff();

// The app's own files (scripts, styles, icons, the PWA manifest, service worker and offline page) are
// needed before anyone has signed in.
app.MapStaticAssets().AllowAnonymous();
app.MapMediaEndpoints();
app.MapContributionEndpoints();
app.MapExtensionEndpoints();
app.MapStatusEndpoints();
app.MapRiparrAuthEndpoints();
app.MapLibraryEndpoints();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
