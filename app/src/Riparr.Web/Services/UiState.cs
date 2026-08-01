namespace Riparr.Web.Services;

/// <summary>
/// Circuit-scoped state for app-shell overlays that any page can raise.
///
/// Settings lives in a modal rather than on its own route so a contextual "change this setting"
/// link opens over the work in progress instead of navigating away from it — the contribution
/// editor in particular loses unsaved edits the moment the page changes. Scoped like
/// <see cref="SessionState"/>, so the shell that renders the overlay and the page that raises it
/// share one instance per circuit.
/// </summary>
public sealed class UiState
{
    public bool SettingsOpen { get; private set; }

    /// <summary>
    /// Tab the settings modal opens on, or null to keep whichever tab was last shown. Lets a
    /// contextual link land on the relevant section rather than dropping the user on Library.
    /// </summary>
    public string? SettingsTab { get; private set; }

    public event Action? Changed;

    public void OpenSettings(string? tab = null)
    {
        SettingsTab = tab;
        SettingsOpen = true;
        Changed?.Invoke();
    }

    public void CloseSettings()
    {
        SettingsOpen = false;
        // Deliberately leaves SettingsTab alone: reopening from the top bar returns you to the
        // section you were last in, which is what a settings dialog is expected to do.
        Changed?.Invoke();
    }
}
