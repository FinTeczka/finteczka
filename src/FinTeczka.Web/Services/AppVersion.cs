using System.Reflection;

namespace FinTeczka.Web.Services;

/// <summary>Wersja aplikacji do wyświetlenia: w wydaniu chwila kompilacji („2026.10.28 15:30:45”) i skrót commitu, w Debug - wersja deweloperska.</summary>
public static class AppVersion
{
    public static string Display { get; } = Read(typeof(AppVersion).Assembly);

    internal static string Read(Assembly assembly)
    {
        var info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(info))
        {
            return assembly.GetName().Version?.ToString() ?? "?";
        }

        // SDK dopisuje „+<pełny hash commitu>” - wystarczy skrót.
        var plus = info.IndexOf('+', StringComparison.Ordinal);
        if (plus < 0)
        {
            return info;
        }

        var commit = info[(plus + 1)..];
        return $"{info[..plus]} ({commit[..Math.Min(7, commit.Length)]})";
    }
}
