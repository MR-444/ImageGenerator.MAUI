using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageGenerator.MAUI.Infrastructure.Interfaces;
using ImageGenerator.MAUI.Shared.Constants;
using Microsoft.Extensions.Logging;

namespace ImageGenerator.MAUI.Presentation.ViewModels;

/// <summary>The About page's links. They are web addresses, so they work wherever the exe lies.</summary>
public partial class AboutViewModel(
    IFileLauncher launcher, IClipboardService clipboard, ILogger<AboutViewModel> logger) : ObservableObject
{
    public string VersionText => $"Version {AppInfoText.Version}";

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [RelayCommand]
    private void OpenRepository() => Open(AppInfoText.RepositoryUrl);

    [RelayCommand]
    private void OpenReleaseNotes() => Open(AppInfoText.ReleaseNotesUrl);

    [RelayCommand]
    private void OpenThirdPartyNotices() => Open(AppInfoText.ThirdPartyNoticesUrl);

    [RelayCommand]
    private async Task CopyVersionInfoAsync()
    {
        try
        {
            await clipboard.SetTextAsync(AppInfoText.ForBugReport);
            StatusMessage = "Version info copied.";
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "AboutVM.{Op} failed", "CopyVersionInfo");
            StatusMessage = "Couldn't copy to the clipboard.";
        }
    }

    private void Open(string url)
    {
        try
        {
            launcher.Launch(url);
            StatusMessage = string.Empty;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "AboutVM.{Op} failed Url={Url}", "Open", url);
            StatusMessage = $"Couldn't open the browser. The address is {url}";
        }
    }
}
