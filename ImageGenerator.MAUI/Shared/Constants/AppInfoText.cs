using System.Reflection;
using System.Runtime.InteropServices;

namespace ImageGenerator.MAUI.Shared.Constants;

/// <summary>The app's version and web addresses, as the About page and the menu show them.</summary>
public static class AppInfoText
{
    public const string RepositoryUrl = "https://github.com/MR-444/ImageGenerator.MAUI";
    // The list, not the page of this version: a build that is not released yet has no page.
    public const string ReleaseNotesUrl = RepositoryUrl + "/releases";
    public const string ThirdPartyNoticesUrl = RepositoryUrl + "/blob/master/THIRD_PARTY_NOTICES.md";

    /// <summary>The csproj's <c>Version</c>, without the commit hash the SDK appends.</summary>
    public static string Version { get; } =
        typeof(AppInfoText).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    /// <summary>What a bug report needs. Nothing about the user or their settings.</summary>
    public static string ForBugReport { get; } =
        $"Emberforge {Version}{Environment.NewLine}"
        + $"{RuntimeInformation.FrameworkDescription}{Environment.NewLine}"
        + $"Windows {Environment.OSVersion.Version} ({RuntimeInformation.OSArchitecture})";
}
