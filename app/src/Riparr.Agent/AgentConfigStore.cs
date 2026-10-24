using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Riparr.Agent.Core;

namespace Riparr.Agent;

/// <summary>
/// Loads and saves the agent's settings in <c>%LOCALAPPDATA%\Riparr\Agent\agent.json</c>. The pairing token is
/// stored encrypted for the signed-in Windows user (DPAPI), so copying the file to another account or PC
/// doesn't carry a working token with it.
/// </summary>
public static class AgentConfigStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static string FilePath => Path.Combine(AgentSettings.DataDirectory, "agent.json");

    // On disk the token is replaced by its protected form.
    private sealed class Stored
    {
        public string ServerUrl { get; set; } = "";
        public string? ProtectedToken { get; set; }
        public string Name { get; set; } = Environment.MachineName;
        public string StagingPath { get; set; } = AgentSettings.DefaultStagingPath;
        public double MinFreeSpaceGb { get; set; } = 20;
        public string? MakeMkvPath { get; set; }
        public bool OverlapUploads { get; set; } = true;
    }

    public static AgentSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new AgentSettings();
            var stored = JsonSerializer.Deserialize<Stored>(File.ReadAllText(FilePath), Json) ?? new Stored();
            return new AgentSettings
            {
                ServerUrl = stored.ServerUrl,
                Token = Unprotect(stored.ProtectedToken),
                Name = string.IsNullOrWhiteSpace(stored.Name) ? Environment.MachineName : stored.Name,
                StagingPath = string.IsNullOrWhiteSpace(stored.StagingPath) ? AgentSettings.DefaultStagingPath : stored.StagingPath,
                MinFreeSpaceGb = stored.MinFreeSpaceGb,
                MakeMkvPath = stored.MakeMkvPath,
                OverlapUploads = stored.OverlapUploads,
            };
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new AgentSettings();
        }
    }

    public static void Save(AgentSettings settings)
    {
        Directory.CreateDirectory(AgentSettings.DataDirectory);
        var stored = new Stored
        {
            ServerUrl = settings.ServerUrl.Trim(),
            ProtectedToken = Protect(settings.Token.Trim()),
            Name = settings.Name.Trim(),
            StagingPath = settings.StagingPath.Trim(),
            MinFreeSpaceGb = settings.MinFreeSpaceGb,
            MakeMkvPath = string.IsNullOrWhiteSpace(settings.MakeMkvPath) ? null : settings.MakeMkvPath.Trim(),
            OverlapUploads = settings.OverlapUploads,
        };
        File.WriteAllText(FilePath, JsonSerializer.Serialize(stored, Json));
    }

    private static string? Protect(string token) =>
        string.IsNullOrEmpty(token)
            ? null
            : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(token), null, DataProtectionScope.CurrentUser));

    private static string Unprotect(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return "";
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored), null, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            // Another user's or another PC's token: it has to be pasted again.
            return "";
        }
    }
}
