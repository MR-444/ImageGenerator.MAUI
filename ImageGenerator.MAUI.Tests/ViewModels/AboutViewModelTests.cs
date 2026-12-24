using FluentAssertions;
using ImageGenerator.MAUI.Infrastructure.Interfaces;
using ImageGenerator.MAUI.Presentation.ViewModels;
using ImageGenerator.MAUI.Shared.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ImageGenerator.MAUI.Tests.ViewModels;

public class AboutViewModelTests
{
    private readonly Mock<IFileLauncher> _launcher = new();
    private readonly Mock<IClipboardService> _clipboard = new();
    private AboutViewModel Sut => new(_launcher.Object, _clipboard.Object, NullLogger<AboutViewModel>.Instance);

    [Fact]
    public void Links_AreWebAddresses_SoTheyDoNotDependOnFilesBesideTheExe()
    {
        var opened = new List<string>();
        _launcher.Setup(l => l.Launch(It.IsAny<string>())).Callback<string>(opened.Add);
        var sut = Sut;

        sut.OpenRepositoryCommand.Execute(null);
        sut.OpenReleaseNotesCommand.Execute(null);
        sut.OpenThirdPartyNoticesCommand.Execute(null);

        opened.Should().HaveCount(3).And.OnlyHaveUniqueItems()
            .And.OnlyContain(u => u.StartsWith("https://github.com/MR-444/ImageGenerator.MAUI"));
    }

    [Fact]
    public void BrowserThatCannotOpen_ShowsTheAddress()
    {
        _launcher.Setup(l => l.Launch(It.IsAny<string>())).Throws(new InvalidOperationException("no browser"));
        var sut = Sut;
        sut.OpenReleaseNotesCommand.Execute(null);
        sut.StatusMessage.Should().Contain(AppInfoText.ReleaseNotesUrl);
    }

    [Fact]
    public async Task VersionInfo_NamesTheVersion_AndNothingAboutTheUser()
    {
        string? copied = null;
        _clipboard.Setup(c => c.SetTextAsync(It.IsAny<string>())).Callback<string>(t => copied = t).Returns(Task.CompletedTask);
        await Sut.CopyVersionInfoCommand.ExecuteAsync(null);

        copied.Should().Contain(AppInfoText.Version).And.Contain(".NET");
        copied.Should().NotContain(Environment.UserName).And.NotContain(Environment.MachineName);
        AppInfoText.Version.Should().MatchRegex(@"^\d+\.\d+\.\d+$");
    }
}
