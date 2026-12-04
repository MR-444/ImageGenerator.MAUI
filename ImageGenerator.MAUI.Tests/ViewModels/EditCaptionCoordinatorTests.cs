using FluentAssertions;
using ImageGenerator.MAUI.Core.Domain.Entities;
using ImageGenerator.MAUI.Infrastructure.Interfaces;
using ImageGenerator.MAUI.Infrastructure.Services;
using ImageGenerator.MAUI.Presentation.ViewModels;
using ImageGenerator.MAUI.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ImageGenerator.MAUI.Tests.ViewModels;

public class EditCaptionCoordinatorTests
{
    private const string CaptionA = """{"instruction_caption":{"high_level_instruction":"A"}}""";
    private const string CaptionB = """{"instruction_caption":{"high_level_instruction":"B"}}""";

    private readonly UiStateStore _store = new(NullLogger<UiStateStore>.Instance, new StubPreferences());
    private readonly Mock<IEditCaptionService> _service = new();
    private readonly Mock<IOllamaModelCatalog> _ollama = new();
    private readonly FakeGpuGate _gate = new();
    private readonly List<(string Message, StatusKind Kind)> _statuses = [];
    private readonly List<EditCaptionRequest> _requests = [];
    private readonly Queue<EditCaptionResult> _results = new();
    private readonly ImageGenerationParameters _parameters = new() { Prompt = "remove the bicycle" };
    private readonly AppSettingsCoordinator _settings;

    public EditCaptionCoordinatorTests()
    {
        _settings = TestCoordinators.Settings(_store);
        _parameters.ImagePrompts.Add("image-1");
        _store.PersistLlmProvider(ModelRole.EditCaption, ModelProvider.Local);
        _store.PersistLlmModel(ModelRole.EditCaption, ModelProvider.Local, "qwen3-vl:32b");
        _service.Setup(s => s.ExpandAsync(It.IsAny<EditCaptionRequest>(), It.IsAny<CancellationToken>()))
            .Callback<EditCaptionRequest, CancellationToken>((r, _) => _requests.Add(r))
            .ReturnsAsync(() => _results.Count > 0 ? _results.Dequeue() : EditCaptionResult.Ok(CaptionA));
    }

    private EditCaptionCoordinator Build()
    {
        var coordinator = new EditCaptionCoordinator(
            _service.Object, _settings, _store, NullLogger<EditCaptionCoordinator>.Instance, _gate, _ollama.Object);
        coordinator.Attach(() => _parameters);
        coordinator.StatusRaised += (message, kind) => _statuses.Add((message, kind));
        return coordinator;
    }

    [Fact]
    public async Task Expand_ReplacesTheRequestWithTheCaption()
    {
        var coordinator = Build();

        await coordinator.ExpandCommand.ExecuteAsync(null);

        _parameters.Prompt.Should().Be(CaptionA);
        var request = _requests.Should().ContainSingle().Subject;
        request.EditRequest.Should().Be("remove the bicycle");
        request.Base64Images.Should().Equal("image-1");
        request.Target.ModelId.Should().Be("qwen3-vl:32b");
        _statuses.Last().Kind.Should().Be(StatusKind.Success);
        coordinator.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task ExpandAgain_StartsFromTheOriginalRequest_NotFromTheCaption()
    {
        var coordinator = Build();
        _results.Enqueue(EditCaptionResult.Ok(CaptionA));
        _results.Enqueue(EditCaptionResult.Ok(CaptionB));

        await coordinator.ExpandCommand.ExecuteAsync(null);
        await coordinator.ExpandCommand.ExecuteAsync(null);

        _requests.Select(r => r.EditRequest).Should().Equal("remove the bicycle", "remove the bicycle");
        _parameters.Prompt.Should().Be(CaptionB);
    }

    [Fact]
    public async Task Expand_WithAForeignCaptionInTheBox_WarnsAndCallsNothing()
    {
        _parameters.Prompt = CaptionB;
        var coordinator = Build();

        await coordinator.ExpandCommand.ExecuteAsync(null);

        _requests.Should().BeEmpty();
        _parameters.Prompt.Should().Be(CaptionB);
        _statuses.Should().ContainSingle().Which.Kind.Should().Be(StatusKind.Warning);
    }

    [Fact]
    public async Task AFailedExpand_LeavesTheRequestInTheBox()
    {
        _results.Enqueue(EditCaptionResult.Fail("model said nothing"));
        var coordinator = Build();

        await coordinator.ExpandCommand.ExecuteAsync(null);

        _parameters.Prompt.Should().Be("remove the bicycle");
        _statuses.Last().Should().Be(("model said nothing", StatusKind.Error));
        coordinator.RestoreRequestCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task RestoreRequest_PutsTheRequestBack()
    {
        var coordinator = Build();
        coordinator.RestoreRequestCommand.CanExecute(null).Should().BeFalse("nothing was expanded yet");

        await coordinator.ExpandCommand.ExecuteAsync(null);
        coordinator.RestoreRequestCommand.Execute(null);

        _parameters.Prompt.Should().Be("remove the bicycle");
    }

    [Fact]
    public async Task ALocalModelOnTheComfyUiHost_TakesTheGpuGate_AndIsUnloadedAfterwards()
    {
        _settings.ComfyUiBaseUrl = "http://fireengine:8188";
        _settings.OllamaBaseUrl = "http://fireengine:11434";
        var coordinator = Build();

        await coordinator.ExpandCommand.ExecuteAsync(null);

        _gate.Acquired.Should().Be(1);
        _gate.Released.Should().Be(1);
        _ollama.Verify(o => o.UnloadAsync("http://fireengine:11434", "qwen3-vl:32b", CancellationToken.None), Times.Once);
    }

    [Fact]
    public async Task ALocalModelOnAnotherHost_DoesNotWaitForTheGpu()
    {
        _settings.ComfyUiBaseUrl = "http://127.0.0.1:8188";
        _settings.OllamaBaseUrl = "http://fireengine:11434";
        var coordinator = Build();

        await coordinator.ExpandCommand.ExecuteAsync(null);

        _gate.Acquired.Should().Be(0);
    }

    [Fact]
    public async Task AnOpenRouterModel_NeitherTakesTheGateNorUnloadsAnything()
    {
        _store.PersistLlmProvider(ModelRole.EditCaption, ModelProvider.OpenRouter);
        _store.PersistLlmModel(ModelRole.EditCaption, ModelProvider.OpenRouter, "google/some-vision");
        _settings.ComfyUiBaseUrl = "http://fireengine:8188";
        _settings.OllamaBaseUrl = "http://fireengine:11434";
        var coordinator = Build();

        await coordinator.ExpandCommand.ExecuteAsync(null);

        _requests.Single().Target.Provider.Should().Be(ModelProvider.OpenRouter);
        _gate.Acquired.Should().Be(0);
        _ollama.Verify(o => o.UnloadAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void TheRole_KeepsItsOwnPick_ApartFromTheIdeaPagesObserver()
    {
        _store.PersistLlmModel(ModelRole.Observe, ModelProvider.Local, "small-vision");

        Build().Model.SelectedModel.Should().Be("qwen3-vl:32b");
        _store.LoadLlmModel(ModelRole.Observe, ModelProvider.Local).Should().Be("small-vision");
    }
}
