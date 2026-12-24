using FluentAssertions;
using ImageGenerator.MAUI.Infrastructure.Interfaces;
using ImageGenerator.MAUI.Presentation.ViewModels;
using ImageGenerator.MAUI.Shared.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ImageGenerator.MAUI.Tests.Presentation;

/// <summary>The message under the two server URL fields on the Settings page.</summary>
public class AppSettingsCoordinatorServerUrlTests
{
    private readonly Mock<IUiStateStore> _store = new();
    private readonly Mock<IOllamaModelCatalog> _ollama = new();
    private readonly AppSettingsCoordinator _sut;

    public AppSettingsCoordinatorServerUrlTests() =>
        _sut = new AppSettingsCoordinator(
            _store.Object, Mock.Of<IFolderPicker>(), _ollama.Object, null, null, null,
            NullLogger<AppSettingsCoordinator>.Instance);

    [Fact]
    public void Defaults_HaveNoError()
    {
        _sut.ComfyUiBaseUrlError.Should().BeNull();
        _sut.OllamaBaseUrlError.Should().BeNull();
    }

    [Fact]
    public void ComfyUiUrl_ErrorFollowsEveryEdit()
    {
        using var monitor = _sut.Monitor();

        _sut.ComfyUiBaseUrl = "localhost:8188";
        _sut.ComfyUiBaseUrlError.Should().Contain("http://").And.Contain("https://");
        monitor.Should().RaisePropertyChangeFor(s => s.ComfyUiBaseUrlError);
        _sut.OllamaBaseUrlError.Should().BeNull("each field reports only its own value");

        _sut.ComfyUiBaseUrl = "http://localhost:8188";
        _sut.ComfyUiBaseUrlError.Should().BeNull();

        _sut.ComfyUiBaseUrl = "";
        _sut.ComfyUiBaseUrlError.Should().BeNull("a blank field means the default server");
    }

    [Fact]
    public void OllamaUrl_ErrorFollowsEveryEdit()
    {
        using var monitor = _sut.Monitor();

        _sut.OllamaBaseUrl = "localhost:11434";
        _sut.OllamaBaseUrlError.Should().Contain("http://").And.Contain("https://");
        monitor.Should().RaisePropertyChangeFor(s => s.OllamaBaseUrlError);
        _sut.ComfyUiBaseUrlError.Should().BeNull("each field reports only its own value");

        _sut.OllamaBaseUrl = "";
        _sut.OllamaBaseUrlError.Should().BeNull("a blank field means the default server");
    }

    [Fact]
    public void SavedInvalidUrl_IsFlaggedOnStartup()
    {
        _store.Setup(s => s.LoadComfyUiBaseUrl()).Returns("localhost:8188");

        _sut.LoadSavedSettings();

        _sut.ComfyUiBaseUrlError.Should().NotBeNull();
    }

    [Fact]
    public void InvalidUrl_IsStillSavedAsTyped()
    {
        _sut.ComfyUiBaseUrl = "localhost:8188";
        _sut.OllamaBaseUrl = "localhost:11434";

        _store.Verify(s => s.PersistComfyUiBaseUrl("localhost:8188"));
        _store.Verify(s => s.PersistOllamaBaseUrl("localhost:11434"));
    }

    [Fact]
    public async Task CheckServer_WithABlankField_AsksTheDefaultServer()
    {
        _ollama.Setup(c => c.ListModelInfosAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _sut.OllamaBaseUrl = "";

        await _sut.RefreshOllamaModelsCommand.ExecuteAsync(null);

        _ollama.Verify(c => c.ListModelInfosAsync(ModelConstants.Ollama.DefaultBaseUrl, It.IsAny<CancellationToken>()));
    }
}
