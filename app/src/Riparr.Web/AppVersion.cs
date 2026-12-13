using System.Reflection;

namespace Riparr.Web;

/// <summary>Riparr's version: <c>&lt;Version&gt;</c> in Riparr.Web.csproj, which a release build sets from its tag,
/// without the +commit suffix the SDK adds.</summary>
public static class AppVersion
{
    public static readonly string Current = typeof(AppVersion).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        .Split('+')[0] ?? "0.0.0";
}
