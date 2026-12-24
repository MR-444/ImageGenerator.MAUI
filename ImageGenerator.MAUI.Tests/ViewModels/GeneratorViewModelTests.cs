using FluentAssertions;
using ImageGenerator.MAUI.Core.Application.Interfaces;
using ImageGenerator.MAUI.Core.Domain.ComfyUi;
using ImageGenerator.MAUI.Core.Domain.Descriptors;
using ImageGenerator.MAUI.Core.Domain.Entities;
using ImageGenerator.MAUI.Core.Domain.Enums;
using ImageGenerator.MAUI.Core.Domain.ValueObjects;
using ImageGenerator.MAUI.Infrastructure.Interfaces;
using ImageGenerator.MAUI.Presentation.ViewModels;
using ImageGenerator.MAUI.Shared.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ImageGenerator.MAUI.Tests.TestSupport;

namespace ImageGenerator.MAUI.Tests.ViewModels;

[Collection("OutputPathsState")]
public partial class GeneratorViewModelTests
{
    private const string FakeSavePath = @"C:\fake\generated.png";

    private readonly GeneratorViewModel _viewModel;
    private readonly Mock<IJobRunner> _mockJobRunner;
    private readonly Mock<IApiTokenStore> _mockTokenStore;
    private readonly Mock<IPollinationsTokenStore> _mockPollinationsTokenStore;
    private readonly Mock<IComfyUiAuthStore> _mockComfyUiAuthStore;
    private readonly Mock<ICivitaiTokenStore> _mockCivitaiTokenStore;
    private readonly Mock<IAnthropicTokenStore> _mockAnthropicTokenStore;
    private readonly Mock<ICivitaiPostingService> _mockCivitaiPostingService;
    private readonly Mock<IUiStateStore> _mockUiStateStore;
    private readonly Mock<IModelCatalogCoordinator> _mockCatalogCoordinator;
    private readonly Mock<IPromptBatchParser> _mockPromptBatchParser;
    private readonly Mock<IComfyUiCheckpointService> _mockCheckpointService;
    private readonly Mock<IComfyUiLoraService> _mockLoraService;
    private readonly Mock<IGalleryService> _mockGalleryService;
    private readonly Mock<IFolderPicker> _mockFolderPicker;
    private readonly Mock<IOpenRouterModelCatalog> _mockOpenRouterModelCatalog;

    public GeneratorViewModelTests()
    {
        _mockJobRunner = new Mock<IJobRunner>();
        _mockTokenStore = new Mock<IApiTokenStore>();
        _mockPollinationsTokenStore = new Mock<IPollinationsTokenStore>();
        _mockComfyUiAuthStore = new Mock<IComfyUiAuthStore>();
        _mockCivitaiTokenStore = new Mock<ICivitaiTokenStore>();
        _mockAnthropicTokenStore = new Mock<IAnthropicTokenStore>();
        _mockCivitaiPostingService = new Mock<ICivitaiPostingService>();
        _mockUiStateStore = new Mock<IUiStateStore>();
        _mockCatalogCoordinator = new Mock<IModelCatalogCoordinator>();
        _mockPromptBatchParser = new Mock<IPromptBatchParser>();
        _mockCheckpointService = new Mock<IComfyUiCheckpointService>();
        // The common text-to-image shape: a ResolutionSelector exported at 4 MP, so the pickers
        // keep the standard list. Tests of the other shapes override it.
        _mockCheckpointService
            .Setup(s => s.GetWorkflowResolutionSlotAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ComfyUiResolutionSlot(4.0));
        _mockLoraService = new Mock<IComfyUiLoraService>();
        _mockGalleryService = new Mock<IGalleryService>();
        _mockFolderPicker = new Mock<IFolderPicker>();
        _mockOpenRouterModelCatalog = new Mock<IOpenRouterModelCatalog>();

        _viewModel = CreateViewModel(ModelDescriptorRegistry.Default());
    }

    /// <summary>
    /// Builds a VM over an arbitrary descriptor registry: the production one for most tests, a stub
    /// one where a test needs a capability combination no shipped model has (see
    /// GeneratorViewModelTests.GptKnobs). The mocks are shared with the fixture's VM — they are
    /// verify-only, so a second consumer cannot make assertions ambiguous for the first.
    /// </summary>
    private GeneratorViewModel CreateViewModel(IModelDescriptorRegistry registry) => new(
        _mockJobRunner.Object,
        FixtureTokens(),
        FixtureSettings(_mockUiStateStore.Object, _mockOpenRouterModelCatalog.Object),
        _mockCivitaiPostingService.Object,
        _mockUiStateStore.Object,
        _mockCatalogCoordinator.Object,
        registry,
        _mockPromptBatchParser.Object,
        _mockCheckpointService.Object,
        _mockGalleryService.Object,
        NullLogger<GeneratorViewModel>.Instance,
        comfyUiLoraService: _mockLoraService.Object);

    // The two DI-built coordinators, wired to this fixture's mocks so tests can verify against them.
    private TokenCoordinator FixtureTokens() => TestCoordinators.Tokens(
        _mockTokenStore.Object, _mockPollinationsTokenStore.Object, _mockComfyUiAuthStore.Object,
        _mockCivitaiTokenStore.Object, _mockAnthropicTokenStore.Object,
        civitaiPosting: _mockCivitaiPostingService.Object);

    private AppSettingsCoordinator FixtureSettings(
        IUiStateStore store, IOpenRouterModelCatalog? openRouter = null, IOllamaModelCatalog? ollama = null) =>
        TestCoordinators.Settings(store, _mockFolderPicker.Object, ollama, openRouter,
            anthropicTokenStore: _mockAnthropicTokenStore.Object);

    [Fact]
    public void AllModels_ShouldContainExpectedSeed()
    {
        var values = _viewModel.ProviderFilter.AllModels.Select(m => m.Value).ToList();
        values.Should().Contain(ModelConstants.OpenAI.GptImage15OnReplicate);
        values.Should().Contain(ModelConstants.Flux.Pro11);
        values.Should().Contain(ModelConstants.Flux.Pro11Ultra);
        values.Should().Contain(ModelConstants.Flux.Klein4b);
        values.Should().Contain(ModelConstants.Google.NanoBanana2);
    }

    [Fact]
    public async Task WorkspaceSummary_TracksJobsModelImageCountAndGpuState()
    {
        var gate = new FakeGpuGate();
        var vm = BuildGatedViewModel(gate);
        var notifications = new List<string?>();
        vm.PropertyChanged += (_, e) => notifications.Add(e.PropertyName);

        var job = Job(isRunning: true, StatusKind.Info);
        vm.Queue.Jobs.Add(job);
        job.IsRunning = false;
        vm.Queue.TotalImagesGenerated = 12;
        using var lease = await gate.AcquireAsync();
        var otherModel = vm.ProviderFilter.AllModels
            .First(model => model.Value != vm.ProviderFilter.SelectedModel?.Value);
        vm.ProviderFilter.SelectedModel = otherModel;

        vm.WorkspaceSummary.Should().Contain("1 queued");
        vm.WorkspaceSummary.Should().Contain(otherModel.Display);
        vm.WorkspaceSummary.Should().Contain("12 images");
        vm.WorkspaceSummary.Should().EndWith("GPU busy");
        notifications.Count(name => name == nameof(GeneratorViewModel.WorkspaceSummary))
            .Should().BeGreaterThanOrEqualTo(5);
    }

    [Fact]
    public async Task IsGpuBusy_FollowsTheGate_WhicheverHolderReleasesLast()
    {
        // Two sibling pages hold the gate one after the other. The first one's release must not
        // clear "GPU busy" while the second holds it.
        var gate = new FakeGpuGate();
        var vm = BuildGatedViewModel(gate);

        var first = await gate.AcquireAsync();
        vm.IsGpuBusy.Should().BeTrue();

        var second = await gate.AcquireAsync();
        first.Dispose();
        vm.IsGpuBusy.Should().BeTrue("the second holder still has the GPU");

        second.Dispose();
        vm.IsGpuBusy.Should().BeFalse();
    }

    [Fact]
    public async Task IsGpuBusy_ComfyUiRender_IsOnDuringTheRunAndOffAfterwards()
    {
        var gate = new FakeGpuGate();
        var vm = BuildGatedViewModel(gate);
        vm.Settings.ComfyUiBaseUrl = "http://gpu-box:8188";
        vm.Settings.OllamaBaseUrl = "http://gpu-box:11434";
        vm.Parameters.Model = "comfyui/test";
        vm.Parameters.Prompt = "a cat";

        bool? busyDuringRun = null;
        _mockJobRunner
            .Setup(x => x.RunAsync(It.IsAny<ImageGenerationParameters>(), It.IsAny<CancellationToken>(), It.IsAny<IProgress<JobProgress>?>()))
            .ReturnsAsync(() =>
            {
                busyDuringRun = vm.IsGpuBusy;
                return new JobOutcome(JobOutcomeKind.Saved, FakeSavePath, $"Saved to {FakeSavePath}");
            });

        await vm.GenerateImageCommand.ExecuteAsync(null);

        busyDuringRun.Should().BeTrue();
        vm.IsGpuBusy.Should().BeFalse();
    }

    [Fact]
    public void FeedbackVisibility_FlashTemporarilyTakesPrecedenceOverPersistentStatus()
    {
        _viewModel.StatusMessage = "Persistent warning";

        _viewModel.IsFlashMessageVisible.Should().BeFalse();
        _viewModel.IsPersistentStatusMessageVisible.Should().BeTrue();

        _viewModel.FlashMessage = "Generation started";

        _viewModel.IsFlashMessageVisible.Should().BeTrue();
        _viewModel.IsPersistentStatusMessageVisible.Should().BeFalse();

        _viewModel.FlashMessage = null;

        _viewModel.IsFlashMessageVisible.Should().BeFalse();
        _viewModel.IsPersistentStatusMessageVisible.Should().BeTrue();
    }

    // --- Free GPU memory after rendering ---

    private GeneratorViewModel BuildViewModelWithVram(IComfyUiVramService vram) =>
        new(_mockJobRunner.Object, FixtureTokens(), FixtureSettings(_mockUiStateStore.Object),
            _mockCivitaiPostingService.Object, _mockUiStateStore.Object, _mockCatalogCoordinator.Object,
            ModelDescriptorRegistry.Default(), _mockPromptBatchParser.Object, _mockCheckpointService.Object,
            _mockGalleryService.Object, NullLogger<GeneratorViewModel>.Instance, comfyVram: vram);

    [Fact]
    public async Task MaybeFreeComfyUiVram_FreesOnlyWhenEnabled_ComfyModel_AndIdle()
    {
        var vram = new StubComfyVram();
        var vm = BuildViewModelWithVram(vram);
        vm.Settings.FreeVramAfterRendering = true;

        await vm.Queue.MaybeFreeComfyUiVramAsync("comfyui/anything");
        vram.Calls.Should().Be(1, "enabled + ComfyUI model + no batch running");

        await vm.Queue.MaybeFreeComfyUiVramAsync(ModelConstants.Flux.Pro11);
        vram.Calls.Should().Be(1, "non-ComfyUI models hold no local VRAM");

        vm.Settings.FreeVramAfterRendering = false;
        await vm.Queue.MaybeFreeComfyUiVramAsync("comfyui/anything");
        vram.Calls.Should().Be(1, "the toggle gates it off");
    }

    [Fact]
    public async Task MaybeFreeComfyUiVram_NoServiceWired_DoesNotThrow()
    {
        // The default _viewModel is built without a vram service (optional ctor arg).
        var act = async () => await _viewModel.Queue.MaybeFreeComfyUiVramAsync("comfyui/anything");
        await act.Should().NotThrowAsync();
    }

    private sealed class StubComfyVram : IComfyUiVramService
    {
        public int Calls { get; private set; }
        public Task TryFreeAsync(CancellationToken ct = default)
        {
            Calls++;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public void Providers_ShouldIncludeAllAndDistinctProviders()
    {
        // Default() now mirrors the DI set (audit fix), so the seeds span both hosted providers.
        _viewModel.ProviderFilter.Providers.Should().BeEquivalentTo("All providers", "Replicate", "Pollinations");
    }

    [Fact]
    public void SelectedProvider_WhenSet_FiltersModels()
    {
        // Put two providers in play so selecting one is observably narrowing.
        _viewModel.ProviderFilter.ApplyCatalog(
        [
            new("Flux 1.1 Pro", ModelConstants.Flux.Pro11, "Replicate"),
            new ModelOption("Pollinations Flux", ModelConstants.Pollinations.Flux, "Pollinations"),
        ]);

        _viewModel.ProviderFilter.SelectedProvider = "Replicate";

        _viewModel.ProviderFilter.FilteredModels.Should().OnlyContain(m => m.Provider == "Replicate");
        _viewModel.ProviderFilter.FilteredModels.Should().ContainSingle();
    }

    [Fact]
    public void SelectedModel_WhenChanged_UpdatesParametersModel()
    {
        var target = _viewModel.ProviderFilter.AllModels.First(m => m.Value == ModelConstants.Flux.Klein4b);

        _viewModel.ProviderFilter.SelectedModel = target;

        _viewModel.Parameters.Model.Should().Be(ModelConstants.Flux.Klein4b);
    }

    // --- GPU gate: a ComfyUI render holds the shared GPU permit; cloud providers don't ---

    private GeneratorViewModel BuildGatedViewModel(IGpuGate gate) =>
        new(
            _mockJobRunner.Object,
            FixtureTokens(),
            FixtureSettings(_mockUiStateStore.Object),
            _mockCivitaiPostingService.Object,
            _mockUiStateStore.Object,
            _mockCatalogCoordinator.Object,
            ModelDescriptorRegistry.Default(),
            _mockPromptBatchParser.Object,
            _mockCheckpointService.Object,
            _mockGalleryService.Object,
            NullLogger<GeneratorViewModel>.Instance,
            gpuGate: gate);

    [Fact]
    public async Task GenerateImage_ComfyUiModel_SameHostAsOllama_AcquiresAndReleasesGpuGate()
    {
        var gate = new FakeGpuGate();
        var vm = BuildGatedViewModel(gate);
        vm.Settings.ComfyUiBaseUrl = "http://GPU-Box:8188";   // note the case difference vs the Ollama default
        vm.Settings.OllamaBaseUrl = "http://gpu-box:11434";
        vm.Parameters.Model = "comfyui/test";            // tokenless local provider
        vm.Parameters.Prompt = "a cat";

        _mockJobRunner
            .Setup(x => x.RunAsync(It.IsAny<ImageGenerationParameters>(), It.IsAny<CancellationToken>(), It.IsAny<IProgress<JobProgress>?>()))
            .ReturnsAsync(new JobOutcome(JobOutcomeKind.Saved, FakeSavePath, $"Saved to {FakeSavePath}"));

        await vm.GenerateImageCommand.ExecuteAsync(null);

        gate.Acquired.Should().Be(1, "the render must hold the local GPU while it runs");
        gate.Released.Should().Be(1, "the gate is released after the post-render VRAM free");
    }

    [Fact]
    public async Task GenerateImage_NonComfyUiModel_DoesNotAcquireGpuGate()
    {
        var gate = new FakeGpuGate();
        var vm = BuildGatedViewModel(gate);
        vm.Settings.ComfyUiBaseUrl = "http://gpu-box:8188";
        vm.Settings.OllamaBaseUrl = "http://gpu-box:11434";
        vm.Parameters.Model = ModelConstants.Flux.Pro11;  // Replicate — never touches the GPU server's VRAM
        vm.Parameters.ApiToken = "valid-token";
        vm.Parameters.Prompt = "a cat";

        _mockJobRunner
            .Setup(x => x.RunAsync(It.IsAny<ImageGenerationParameters>(), It.IsAny<CancellationToken>(), It.IsAny<IProgress<JobProgress>?>()))
            .ReturnsAsync(new JobOutcome(JobOutcomeKind.Saved, FakeSavePath, $"Saved to {FakeSavePath}"));

        await vm.GenerateImageCommand.ExecuteAsync(null);

        gate.Acquired.Should().Be(0, "cloud providers don't contend for the local GPU");
    }

    [Fact]
    public async Task GenerateImage_WithValidParameters_ShouldGenerateImage()
    {
        _viewModel.Parameters.ApiToken = "valid-token";
        _viewModel.Parameters.Prompt = "test prompt";

        _mockJobRunner
            .Setup(x => x.RunAsync(It.IsAny<ImageGenerationParameters>(), It.IsAny<CancellationToken>(), It.IsAny<IProgress<JobProgress>?>()))
            .ReturnsAsync(new JobOutcome(JobOutcomeKind.Saved, FakeSavePath, $"Saved to {FakeSavePath}"));

        await _viewModel.GenerateImageCommand.ExecuteAsync(null);

        _viewModel.Queue.Jobs.Should().HaveCount(1);
        _viewModel.Queue.Jobs[0].StatusMessage.Should().StartWith("Saved to ");
        _viewModel.Queue.Jobs[0].StatusKind.Should().Be(StatusKind.Success);
        _viewModel.Queue.Jobs[0].ResultPath.Should().NotBeNull();
        _viewModel.Queue.Jobs[0].IsRunning.Should().BeFalse();
    }

    [Fact]
    public async Task GenerateImage_SavedOutcome_SetsLatestCompletedJob()
    {
        _viewModel.Parameters.ApiToken = "valid-token";
        _viewModel.Parameters.Prompt = "test prompt";
        _mockJobRunner
            .Setup(x => x.RunAsync(It.IsAny<ImageGenerationParameters>(), It.IsAny<CancellationToken>(), It.IsAny<IProgress<JobProgress>?>()))
            .ReturnsAsync(new JobOutcome(JobOutcomeKind.Saved, FakeSavePath, $"Saved to {FakeSavePath}"));

        await _viewModel.GenerateImageCommand.ExecuteAsync(null);

        // Drives the featured (large uncropped) queue card on the main page.
        _viewModel.Queue.LatestCompletedJob.Should().BeSameAs(_viewModel.Queue.Jobs[0]);
    }

    [Fact]
    public async Task GenerateImage_SavedOutcome_FeaturesNewestJob()
    {
        _viewModel.Parameters.ApiToken = "valid-token";
        _viewModel.Parameters.Prompt = "test prompt";
        _mockJobRunner
            .Setup(x => x.RunAsync(It.IsAny<ImageGenerationParameters>(), It.IsAny<CancellationToken>(), It.IsAny<IProgress<JobProgress>?>()))
            .ReturnsAsync(new JobOutcome(JobOutcomeKind.Saved, FakeSavePath, $"Saved to {FakeSavePath}"));

        await _viewModel.GenerateImageCommand.ExecuteAsync(null);

        _viewModel.Queue.Jobs[0].IsFeatured.Should().BeTrue();
    }

    [Fact]
    public async Task GenerateImage_SecondSave_MovesFeaturedFlagToNewest()
    {
        _viewModel.Parameters.ApiToken = "valid-token";
        _viewModel.Parameters.Prompt = "test prompt";
        _mockJobRunner
            .Setup(x => x.RunAsync(It.IsAny<ImageGenerationParameters>(), It.IsAny<CancellationToken>(), It.IsAny<IProgress<JobProgress>?>()))
            .ReturnsAsync(new JobOutcome(JobOutcomeKind.Saved, FakeSavePath, $"Saved to {FakeSavePath}"));

        await _viewModel.GenerateImageCommand.ExecuteAsync(null);
        await _viewModel.GenerateImageCommand.ExecuteAsync(null);

        // Newest is Jobs[0]; the previous newest (now Jobs[1]) must lose the crown so exactly
        // one card renders the large preview.
        _viewModel.Queue.Jobs[0].IsFeatured.Should().BeTrue();
        _viewModel.Queue.Jobs[1].IsFeatured.Should().BeFalse();
    }

    [Fact]
    public async Task GenerateImage_FailedOutcome_LeavesLatestCompletedJobNull()
    {
        _viewModel.Parameters.ApiToken = "valid-token";
        _viewModel.Parameters.Prompt = "test prompt";
        _mockJobRunner
            .Setup(x => x.RunAsync(It.IsAny<ImageGenerationParameters>(), It.IsAny<CancellationToken>(), It.IsAny<IProgress<JobProgress>?>()))
            .ReturnsAsync(new JobOutcome(JobOutcomeKind.Failed, null, "boom"));

        await _viewModel.GenerateImageCommand.ExecuteAsync(null);

        // A failed/canceled job must never become the featured image.
        _viewModel.Queue.LatestCompletedJob.Should().BeNull();
    }

    [Fact]
    public async Task GenerateImage_WithMissingFields_ShouldShowError()
    {
        _viewModel.Parameters.ApiToken = "";
        _viewModel.Parameters.Prompt = "";

        await _viewModel.GenerateImageCommand.ExecuteAsync(null);

        _viewModel.StatusMessage.Should().Contain("API Token");
        _viewModel.StatusMessage.Should().Contain("Prompt");
        _viewModel.StatusKind.Should().Be(StatusKind.Error);
        _viewModel.Queue.Jobs.Should().BeEmpty();
    }

    [Fact]
    public void UpdateCustomAspectRatio_WhenCustomSelected_ShouldEnableCustomInput()
    {
        _viewModel.Parameters.AspectRatio = "custom";

        _viewModel.IsCustomAspectRatio.Should().BeTrue();
    }

    [Fact]
    public void ValidateParameters_WithEmptyToken_ShouldSetInvalid()
    {
        _viewModel.Parameters.ApiToken = "";
        _viewModel.Parameters.Prompt = "anything";

        _viewModel.IsValid.Should().BeFalse();
    }

    [Fact]
    public void ValidateParameters_WithEmptyPrompt_ShouldSetInvalid()
    {
        _viewModel.Parameters.ApiToken = "valid-token";
        _viewModel.Parameters.Prompt = "";

        _viewModel.IsValid.Should().BeFalse();
    }

    [Fact]
    public void ValidateParameters_WithTokenAndPrompt_ShouldSetValid()
    {
        _viewModel.Parameters.ApiToken = "valid-token";
        _viewModel.Parameters.Prompt = "a cat on a sofa";

        _viewModel.IsValid.Should().BeTrue();
    }

    [Fact]
    public void AddImage_OnFlux2Model_AutoSelectsMatchInputImage()
    {
        _viewModel.ProviderFilter.SelectedModel = _viewModel.ProviderFilter.AllModels.First(m => m.Value == ModelConstants.Flux.Klein4b);
        _viewModel.Pickers.AspectRatio.Options.Should().Contain("match_input_image");

        _viewModel.InputImages.SelectedImages.Add(FakeImage("a"));

        _viewModel.Parameters.AspectRatio.Should().Be("match_input_image");
    }

    [Fact]
    public void RemoveLastImage_OnFlux2Model_FallsBackToFirstAspectRatio()
    {
        _viewModel.ProviderFilter.SelectedModel = _viewModel.ProviderFilter.AllModels.First(m => m.Value == ModelConstants.Flux.Klein4b);
        _viewModel.InputImages.SelectedImages.Add(FakeImage("a"));
        _viewModel.Parameters.AspectRatio.Should().Be("match_input_image");

        _viewModel.InputImages.SelectedImages.Clear();

        _viewModel.Parameters.AspectRatio.Should().NotBe("match_input_image");
    }

    private static InputImagesCoordinator.InputImageItem FakeImage(string base64 = "abc", string name = "test.png") =>
        new(base64, null, name);

    [Fact]
    public void SelectedModel_Changed_AdjustsAspectRatioOptionsToSupportedList()
    {
        // Switching from Flux 1.1 Pro (has "custom") to Klein 4B (no "custom") must narrow the list.
        _viewModel.ProviderFilter.SelectedModel = _viewModel.ProviderFilter.AllModels.First(m => m.Value == ModelConstants.Flux.Klein4b);

        _viewModel.Pickers.AspectRatio.Options.Should().NotContain("custom");
        _viewModel.Pickers.AspectRatio.Options.Should().Contain("1:1");
    }

    [Fact]
    public async Task GenerateImage_WhenJobRunnerThrowsException_ShouldHandleError()
    {
        _viewModel.Parameters.ApiToken = "valid-token";
        _viewModel.Parameters.Prompt = "test prompt";
        _mockJobRunner
            .Setup(x => x.RunAsync(It.IsAny<ImageGenerationParameters>(), It.IsAny<CancellationToken>(), It.IsAny<IProgress<JobProgress>?>()))
            .ThrowsAsync(new Exception("Test error"));

        await _viewModel.GenerateImageCommand.ExecuteAsync(null);

        _viewModel.Queue.Jobs.Should().HaveCount(1);
        _viewModel.Queue.Jobs[0].StatusMessage.Should().Be("Error: Test error");
        _viewModel.Queue.Jobs[0].StatusKind.Should().Be(StatusKind.Error);
        _viewModel.Queue.Jobs[0].ResultPath.Should().BeNull();
        _viewModel.Queue.Jobs[0].IsRunning.Should().BeFalse();
    }

    [Theory]
    [InlineData(ModelConstants.Flux.Pro11,                  true,  true,  true,  true,  true,  true)]
    [InlineData(ModelConstants.Flux.Pro11Ultra,             true,  false, false, true,  true,  true)]
    [InlineData(ModelConstants.Flux.Klein4b,                false, false, true,  true,  true,  true)]
    [InlineData(ModelConstants.OpenAI.GptImage15OnReplicate, false, false, true, true,  false, true)]
    [InlineData(ModelConstants.Google.NanoBanana2,          false, false, false, true,  false, true)]
    public void Capabilities_MatchExpectedMatrixPerModel(
        string modelValue,
        bool safety,
        bool upsampling,
        bool outputQuality,
        bool aspectRatio,
        bool seed,
        bool imagePrompt)
    {
        _viewModel.ProviderFilter.SelectedModel = _viewModel.ProviderFilter.AllModels.First(m => m.Value == modelValue);

        _viewModel.Capabilities.SafetyTolerance.Should().Be(safety);
        _viewModel.Capabilities.PromptUpsampling.Should().Be(upsampling);
        _viewModel.Capabilities.OutputQuality.Should().Be(outputQuality);
        _viewModel.Capabilities.AspectRatio.Should().Be(aspectRatio);
        _viewModel.Capabilities.Seed.Should().Be(seed);
        _viewModel.Capabilities.ImagePrompt.Should().Be(imagePrompt);
    }

    [Fact]
    public void Capabilities_NanoBanana2_ExposesResolution()
    {
        _viewModel.ProviderFilter.SelectedModel = _viewModel.ProviderFilter.AllModels.First(m => m.Value == ModelConstants.Google.NanoBanana2);

        _viewModel.SupportsResolution.Should().BeTrue();
        _viewModel.Pickers.Resolution.Options.Should().BeEquivalentTo("1K", "2K", "4K");
    }

    [Fact]
    public void Capabilities_GptImage15_ExposesAllFourGptOptionLists()
    {
        _viewModel.ProviderFilter.SelectedModel = _viewModel.ProviderFilter.AllModels.First(m => m.Value == ModelConstants.OpenAI.GptImage15OnReplicate);

        _viewModel.SupportsGptQuality.Should().BeTrue();
        _viewModel.Capabilities.GptBackgroundOptions.Should().NotBeNull();
        _viewModel.Capabilities.GptModerationOptions.Should().NotBeNull();
        _viewModel.Capabilities.GptInputFidelityOptions.Should().NotBeNull();
        _viewModel.Pickers.GptQuality.Options.Should().BeEquivalentTo("auto", "low", "medium", "high");
        _viewModel.Pickers.GptBackground.Options.Should().BeEquivalentTo("auto", "transparent", "opaque");
        _viewModel.Pickers.GptModeration.Options.Should().BeEquivalentTo("auto", "low");
        _viewModel.Pickers.GptInputFidelity.Options.Should().BeEquivalentTo("low", "high");
    }

    [Fact]
    public void Capabilities_NonGptModel_HidesGptOptionLists()
    {
        _viewModel.ProviderFilter.SelectedModel = _viewModel.ProviderFilter.AllModels.First(m => m.Value == ModelConstants.Flux.Pro11);

        _viewModel.SupportsGptQuality.Should().BeFalse();
        _viewModel.Capabilities.GptBackgroundOptions.Should().BeNull();
        _viewModel.SupportsResolution.Should().BeFalse();
    }

    [Fact]
    public void Capabilities_FluxKlein4b_ReturnsTwelveAspectRatios()
    {
        var caps = ModelDescriptorRegistry.Default().CapabilitiesFor(ModelConstants.Flux.Klein4b).Capabilities;

        caps.AspectRatios.Should().HaveCount(12).And.Contain("match_input_image");
        caps.SafetyTolerance.Should().BeFalse();
        caps.PromptUpsampling.Should().BeFalse();
        caps.Seed.Should().BeTrue();
        caps.ImagePrompt.Should().BeTrue();
    }

    [Fact]
    public void Capabilities_GptImage15OnReplicate_ReturnsThreeAspectRatios()
    {
        var caps = ModelDescriptorRegistry.Default().CapabilitiesFor(ModelConstants.OpenAI.GptImage15OnReplicate).Capabilities;

        caps.AspectRatios.Should().BeEquivalentTo("1:1", "3:2", "2:3");
        caps.AspectRatioLabel.Should().Be("Aspect ratio");
        caps.Seed.Should().BeFalse();
        caps.ImagePrompt.Should().BeTrue();
    }

    [Fact]
    public void Width_WhenSetBelowMin_IsClampedToMin()
    {
        _viewModel.Parameters.Width = 10;
        _viewModel.Parameters.Width.Should().Be(ValidationConstants.ImageWidthMin);
    }

    [Fact]
    public void Width_WhenSetAboveMax_IsClampedToMax()
    {
        _viewModel.Parameters.Width = 999_999;
        _viewModel.Parameters.Width.Should().Be(ValidationConstants.ImageWidthMax);
    }

    [Fact]
    public void Height_WhenSetBelowMin_IsClampedToMin()
    {
        _viewModel.Parameters.Height = 0;
        _viewModel.Parameters.Height.Should().Be(ValidationConstants.ImageHeightMin);
    }

    [Fact]
    public void Height_WhenSetAboveMax_IsClampedToMax()
    {
        _viewModel.Parameters.Height = 10_000;
        _viewModel.Parameters.Height.Should().Be(ValidationConstants.ImageHeightMax);
    }

    [Fact]
    public async Task RefreshModels_Success_IngestsMergedListAndReportsSuccess()
    {
        _viewModel.Parameters.ApiToken = "valid-token";
        var merged = new List<ModelOption>
        {
            new("flux-2", "black-forest-labs/flux-2", "Replicate"),
            new("gpt-image-1.5", "openai/gpt-image-1.5", "Replicate")
        };
        _mockCatalogCoordinator
            .Setup(x => x.RefreshAsync("valid-token", It.IsAny<CancellationToken>()))
            .ReturnsAsync(merged);

        await _viewModel.RefreshModelsCommand.ExecuteAsync(null);

        _viewModel.ProviderFilter.AllModels.Select(m => m.Value)
            .Should().Contain("black-forest-labs/flux-2")
            .And.Contain("openai/gpt-image-1.5");
        _viewModel.StatusKind.Should().Be(StatusKind.Success);
    }

    [Fact]
    public async Task LoadCachedCatalog_WithMergedResult_IngestsModelsAndProviders()
    {
        var merged = new List<ModelOption>
        {
            new("flux-2-pro", "black-forest-labs/flux-2-pro", "Replicate"),
            new("gpt-image-1.5", "openai/gpt-image-1.5", "Replicate")
        };
        _mockCatalogCoordinator
            .Setup(x => x.LoadCachedAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(merged);

        await _viewModel.LoadCachedCatalogAsync();

        _viewModel.ProviderFilter.AllModels.Select(m => m.Value)
            .Should().Contain("black-forest-labs/flux-2-pro")
            .And.Contain("openai/gpt-image-1.5");
        _viewModel.ProviderFilter.Providers.Should().Contain("Replicate");
    }

    [Fact]
    public async Task LoadCachedCatalog_WhenCoordinatorReturnsNull_KeepsHardcodedSeed()
    {
        var seed = _viewModel.ProviderFilter.AllModels.ToList();
        _mockCatalogCoordinator
            .Setup(x => x.LoadCachedAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<ModelOption>?)null);

        await _viewModel.LoadCachedCatalogAsync();

        _viewModel.ProviderFilter.AllModels.Should().BeEquivalentTo(seed);
    }

    [Fact]
    public async Task LoadCachedCatalog_AfterAFailedLoad_TriesAgain()
    {
        _mockCatalogCoordinator
            .SetupSequence(x => x.LoadCachedAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("disk busy"))
            .ReturnsAsync([new ModelOption("Retried", "comfyui/retried", ProviderConstants.ComfyUi)]);

        await _viewModel.LoadCachedCatalogAsync();
        await _viewModel.LoadCachedCatalogAsync();

        _viewModel.ProviderFilter.AllModels.Should().Contain(m => m.Value == "comfyui/retried");
    }

    [Fact]
    public async Task LoadCachedCatalog_AfterAFailedLoadAndARefresh_KeepsTheRefreshedCatalog()
    {
        _mockCatalogCoordinator
            .Setup(x => x.LoadCachedAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("disk busy"));
        _mockCatalogCoordinator
            .Setup(x => x.RefreshAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ModelOption("Fresh", "comfyui/fresh", ProviderConstants.ComfyUi)]);

        await _viewModel.LoadCachedCatalogAsync();
        await _viewModel.RefreshModelsCommand.ExecuteAsync(null);
        await _viewModel.LoadCachedCatalogAsync();

        _mockCatalogCoordinator.Verify(x => x.LoadCachedAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ProgressArrivingAfterTheOutcome_DoesNotOverwriteIt()
    {
        IProgress<JobProgress>? progress = null;
        _mockJobRunner
            .Setup(x => x.RunAsync(It.IsAny<ImageGenerationParameters>(), It.IsAny<CancellationToken>(), It.IsAny<IProgress<JobProgress>?>()))
            .Callback((ImageGenerationParameters _, CancellationToken _, IProgress<JobProgress>? p) => progress = p)
            .ReturnsAsync(new JobOutcome(JobOutcomeKind.Saved, FakeSavePath, "Saved"));
        var job = Job(isRunning: true, StatusKind.Info);
        var runningAtReport = false;
        job.PropertyChanged += (_, e) =>
        {
            // The outcome is set and IsRunning is not cleared yet: the window a late report can hit.
            if (e.PropertyName != nameof(GenerationJob.StatusKind)) return;
            runningAtReport = job.IsRunning;
            progress!.Report(new JobProgress("Rendering… 20/20", 1.0));
            Thread.Sleep(200); // Progress<T> delivers on another thread
        };

        // No SynchronizationContext, so Progress<T> posts to the thread pool.
        await Task.Run(() => _viewModel.Queue.RunAsync(job));

        runningAtReport.Should().BeTrue();
        job.StatusMessage.Should().Be("Saved");
        job.Progress.Should().Be(0);
    }

    [Fact]
    public async Task LoadCachedCatalog_RunningTwice_IgnoresSecondInvocation()
    {
        var merged = new List<ModelOption>
        {
            new("flux-2", "black-forest-labs/flux-2", "Replicate")
        };
        _mockCatalogCoordinator
            .Setup(x => x.LoadCachedAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(merged);

        await _viewModel.LoadCachedCatalogAsync();
        await _viewModel.LoadCachedCatalogAsync();

        _mockCatalogCoordinator.Verify(
            x => x.LoadCachedAsync(It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task RefreshModels_Success_UpdatesFilteredModelsFromAllModels()
    {
        _viewModel.Parameters.ApiToken = "valid-token";
        var merged = new List<ModelOption>
        {
            new("flux-2-pro", "black-forest-labs/flux-2-pro", "Replicate"),
            new("gpt-image-1.5", "openai/gpt-image-1.5", "Replicate"),
            new("nano-banana-2", "google/nano-banana-2", "Replicate")
        };
        _mockCatalogCoordinator
            .Setup(x => x.RefreshAsync("valid-token", It.IsAny<CancellationToken>()))
            .ReturnsAsync(merged);

        await _viewModel.RefreshModelsCommand.ExecuteAsync(null);

        // FilteredModels must reflect freshly-applied AllModels, not be stuck on the
        // pre-refresh list.
        _viewModel.ProviderFilter.FilteredModels.Select(m => m.Value)
            .Should().Contain("black-forest-labs/flux-2-pro")
            .And.Contain("openai/gpt-image-1.5")
            .And.Contain("google/nano-banana-2");
        _viewModel.ProviderFilter.Providers.Should().Contain("Replicate");
    }

    [Fact]
    public async Task RefreshModels_EmptyToken_StillFetchesForPollinations()
    {
        // Pollinations' /models endpoint is anonymous, so an empty Replicate token does not
        // gate a refresh: the coordinator is still called, Replicate yields nothing, and
        // any Pollinations result still hydrates the catalog.
        _viewModel.Parameters.ApiToken = "";
        var pollinationsOnly = new List<ModelOption>
        {
            new("Flux (Pollinations)", ModelConstants.Pollinations.Flux, ProviderConstants.Pollinations)
        };
        _mockCatalogCoordinator
            .Setup(x => x.RefreshAsync("", It.IsAny<CancellationToken>()))
            .ReturnsAsync(pollinationsOnly);

        await _viewModel.RefreshModelsCommand.ExecuteAsync(null);

        _mockCatalogCoordinator.Verify(x => x.RefreshAsync("", It.IsAny<CancellationToken>()), Times.Once);
        _viewModel.StatusKind.Should().Be(StatusKind.Success);
        _viewModel.ProviderFilter.AllModels.Select(m => m.Value).Should().Contain(ModelConstants.Pollinations.Flux);
    }

    [Fact]
    public async Task RefreshModels_NullResult_KeepsExistingCatalogAndReportsError()
    {
        _viewModel.Parameters.ApiToken = "valid-token";
        var originalModels = _viewModel.ProviderFilter.AllModels.ToList();
        _mockCatalogCoordinator
            .Setup(x => x.RefreshAsync("valid-token", It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<ModelOption>?)null);

        await _viewModel.RefreshModelsCommand.ExecuteAsync(null);

        _viewModel.ProviderFilter.AllModels.Should().BeEquivalentTo(originalModels);
        _viewModel.StatusKind.Should().Be(StatusKind.Error);
    }

    [Fact]
    public async Task GenerateImage_WhenJobRunnerReturnsCanceledMessage_ShouldSetCanceledKind()
    {
        _viewModel.Parameters.ApiToken = "valid-token";
        _viewModel.Parameters.Prompt = "test prompt";
        _mockJobRunner
            .Setup(x => x.RunAsync(It.IsAny<ImageGenerationParameters>(), It.IsAny<CancellationToken>(), It.IsAny<IProgress<JobProgress>?>()))
            .ReturnsAsync(new JobOutcome(JobOutcomeKind.Failed, null, "Image generation was canceled."));

        await _viewModel.GenerateImageCommand.ExecuteAsync(null);

        _viewModel.Queue.Jobs.Should().HaveCount(1);
        _viewModel.Queue.Jobs[0].StatusKind.Should().Be(StatusKind.Canceled);
        _viewModel.Queue.Jobs[0].ResultPath.Should().BeNull();
    }

    [Fact]
    public void TokenProvider_ValueChange_PersistsAndForwardsToParameters()
    {
        var replicate = _viewModel.Tokens.Providers.Single(p => p.Key == "replicate");

        replicate.Value = "fresh-token";

        _mockTokenStore.Verify(x => x.Persist("fresh-token"), Times.Once);
        _viewModel.Parameters.ApiToken.Should().Be("fresh-token");
    }

    // The token rows hold what the user can see; Parameters holds what the services read, and a row
    // pushes into it. Replacing the whole instance therefore has to re-seed both slots from the
    // rows, or the picker still shows a token while generation refuses with "API Token missing".
    // Nothing swaps the instance today (Remix restores into the live one, pinned just below), but
    // AttachParameters + OnParametersChanged exist exactly to support a swap, so a swap must not be
    // able to lose credentials quietly.
    [Fact]
    public void Parameters_WhenInstanceIsReplaced_SeedsBothTokenSlotsFromTheRows()
    {
        _viewModel.Tokens.Providers.Single(p => p.Key == "replicate").Value = "fresh-token";
        _viewModel.Tokens.Providers.Single(p => p.Key == "pollinations").Value = "poll-token";

        _viewModel.Parameters = new ImageGenerationParameters { Model = ModelConstants.Flux.Pro11 };

        _viewModel.Parameters.ApiToken.Should().Be("fresh-token",
            "the row is the truth the picker shows, and a bare new instance starts with an empty slot");
        _viewModel.Parameters.PollinationsApiToken.Should().Be("poll-token");
    }

    // The other half of the same contract: the recipe path. A saved image carries settings, never
    // credentials, so restoring it must leave a pasted token in place.
    [Fact]
    public async Task RemixFromImage_KeepsThePastedApiToken()
    {
        const string path = @"C:\fake\flux-remix-token.png";
        _viewModel.Tokens.Providers.Single(p => p.Key == "replicate").Value = "keep-me";
        StubRecipe(path,
            ("Prompt", "a remix prompt"),
            ("ModelName", ModelConstants.Flux.Pro11),
            ("Seed", "5"));

        await _viewModel.RemixFromImageAsync(path);

        _viewModel.Parameters.Prompt.Should().Be("a remix prompt"); // the remix really ran
        _viewModel.Parameters.ApiToken.Should().Be("keep-me",
            "remixing an image must not send the user off to paste the token again");
    }

    [Fact]
    public void TokenProvider_PollinationsValueChange_PersistsToPollinationsStore()
    {
        var pollinations = _viewModel.Tokens.Providers.Single(p => p.Key == "pollinations");

        pollinations.Value = "poll-token";

        _mockPollinationsTokenStore.Verify(x => x.Persist("poll-token"), Times.Once);
        _viewModel.Parameters.PollinationsApiToken.Should().Be("poll-token");
        // Replicate store must stay untouched — token slots are independent.
        _mockTokenStore.Verify(x => x.Persist("poll-token"), Times.Never);
    }

    [Fact]
    public void ForgetSelectedToken_ClearsActiveProviderOnly()
    {
        // Default selected provider is "replicate" — set both tokens, forget Replicate,
        // and assert the Pollinations slot is untouched.
        _mockTokenStore.Setup(x => x.ForgetAsync()).ReturnsAsync(true);
        _viewModel.Tokens.Providers.Single(p => p.Key == "replicate").Value = "some-token";
        _viewModel.Tokens.Providers.Single(p => p.Key == "pollinations").Value = "poll-token";

        _viewModel.Tokens.ForgetSelectedCommand.Execute(null);

        _viewModel.Parameters.ApiToken.Should().BeEmpty();
        _viewModel.Parameters.PollinationsApiToken.Should().Be("poll-token");
        _mockTokenStore.Verify(x => x.ForgetAsync(), Times.Once);
        _mockPollinationsTokenStore.Verify(x => x.ForgetAsync(), Times.Never);
    }

    [Fact]
    public async Task LoadAllTokensAsync_PopulatesEveryProviderFromItsOwnStore()
    {
        _mockTokenStore.Setup(x => x.LoadAsync()).ReturnsAsync("saved-replicate");
        _mockPollinationsTokenStore.Setup(x => x.LoadAsync()).ReturnsAsync("saved-pollinations");

        await _viewModel.Tokens.LoadAllAsync();

        _viewModel.Parameters.ApiToken.Should().Be("saved-replicate");
        _viewModel.Parameters.PollinationsApiToken.Should().Be("saved-pollinations");
        _viewModel.Tokens.Providers.Single(p => p.Key == "replicate").Value.Should().Be("saved-replicate");
        _viewModel.Tokens.Providers.Single(p => p.Key == "pollinations").Value.Should().Be("saved-pollinations");
    }

    [Fact]
    public async Task LoadAllTokensAsync_IsIdempotent_WhenCalledTwice()
    {
        _mockTokenStore.Setup(x => x.LoadAsync()).ReturnsAsync("saved-replicate");
        _mockPollinationsTokenStore.Setup(x => x.LoadAsync()).ReturnsAsync("saved-pollinations");

        await _viewModel.Tokens.LoadAllAsync();
        await _viewModel.Tokens.LoadAllAsync();

        _mockTokenStore.Verify(x => x.LoadAsync(), Times.Once);
        _mockPollinationsTokenStore.Verify(x => x.LoadAsync(), Times.Once);
    }

    [Fact]
    public async Task TokenProvider_ComfyUiAuthRow_LoadsAndPersists_WithoutTouchingParameters()
    {
        // The ComfyUI services read the auth store directly per run — the value must never
        // land in ImageGenerationParameters (ComfyUI stays tokenless for validation).
        _mockComfyUiAuthStore.Setup(x => x.LoadAsync()).ReturnsAsync("Bearer saved");

        await _viewModel.Tokens.LoadAllAsync();
        var comfyui = _viewModel.Tokens.Providers.Single(p => p.Key == "comfyui");

        comfyui.Value.Should().Be("Bearer saved");
        comfyui.Value = "Bearer fresh";

        _mockComfyUiAuthStore.Verify(x => x.Persist("Bearer fresh"), Times.Once);
        _viewModel.Parameters.ApiToken.Should().BeEmpty();
        _viewModel.Parameters.PollinationsApiToken.Should().BeNullOrEmpty();
    }

    // --- Card title + strength gate state machine ---

    [Theory]
    [InlineData(ModelConstants.Flux.Pro11,                  "Input Image (optional)")]
    [InlineData(ModelConstants.Flux.Pro11Ultra,             "Input Image (optional)")]
    [InlineData(ModelConstants.Flux.Klein4b,                "Input Image (optional)")]
    [InlineData(ModelConstants.OpenAI.GptImage15OnReplicate, "Input Images (optional, up to 10)")]
    [InlineData(ModelConstants.Google.NanoBanana2,          "Input Images (optional, up to 14)")]
    public void ImagePromptCardTitle_ReflectsMaxImageInputs(string model, string expected)
    {
        _viewModel.ProviderFilter.SelectedModel = _viewModel.ProviderFilter.AllModels.First(m => m.Value == model);

        _viewModel.InputImages.ImagePromptCardTitle.Should().Be(expected);
    }

    [Fact]
    public void SupportsImagePromptStrength_RequiresBothUltraModelAndAtLeastOneImage()
    {
        _viewModel.ProviderFilter.SelectedModel = _viewModel.ProviderFilter.AllModels.First(m => m.Value == ModelConstants.Flux.Pro11Ultra);
        _viewModel.InputImages.SupportsImagePromptStrength.Should().BeFalse("no image yet");

        _viewModel.InputImages.SelectedImages.Add(FakeImage("a"));
        _viewModel.InputImages.SupportsImagePromptStrength.Should().BeTrue();

        _viewModel.InputImages.SelectedImages.Clear();
        _viewModel.InputImages.SupportsImagePromptStrength.Should().BeFalse("image removed");
    }

    [Fact]
    public void SupportsImagePromptStrength_NonUltraModel_StaysFalseEvenWithImages()
    {
        _viewModel.ProviderFilter.SelectedModel = _viewModel.ProviderFilter.AllModels.First(m => m.Value == ModelConstants.Flux.Klein4b);
        _viewModel.InputImages.SelectedImages.Add(FakeImage("a"));

        _viewModel.InputImages.SupportsImagePromptStrength.Should().BeFalse();
    }

    // --- Multi-image commands ---

    [Fact]
    public async Task AddImageCommand_AtCap_SetsErrorStatus_AndDoesNotOpenPicker()
    {
        // Flux 1.1 Pro has MaxImageInputs = 1.
        _viewModel.ProviderFilter.SelectedModel = _viewModel.ProviderFilter.AllModels.First(m => m.Value == ModelConstants.Flux.Pro11);
        _viewModel.InputImages.SelectedImages.Add(FakeImage("a"));

        _viewModel.InputImages.CanAddImage.Should().BeFalse();
        await _viewModel.InputImages.AddImageCommand.ExecuteAsync(null);

        _viewModel.StatusKind.Should().Be(StatusKind.Error);
        _viewModel.StatusMessage.Should().Contain("Maximum");
        _viewModel.InputImages.SelectedImages.Should().HaveCount(1);
    }

    [Fact]
    public void RemoveImageCommand_RemovesOnlyTargetedItem()
    {
        var a = FakeImage("a", "a.png");
        var b = FakeImage("b", "b.png");
        var c = FakeImage("c", "c.png");
        _viewModel.InputImages.SelectedImages.Add(a);
        _viewModel.InputImages.SelectedImages.Add(b);
        _viewModel.InputImages.SelectedImages.Add(c);

        _viewModel.InputImages.RemoveImageCommand.Execute(b);

        _viewModel.InputImages.SelectedImages.Should().ContainInOrder(a, c);
        _viewModel.InputImages.SelectedImages.Should().NotContain(b);
        // Remove must not blank the status line, which would wipe active warnings.
        _viewModel.StatusMessage.Should().Be("Removed b.png.");
        _viewModel.StatusKind.Should().Be(StatusKind.Info);
    }

    [Fact]
    public void ClearImagesCommand_EmptiesCollection()
    {
        _viewModel.InputImages.SelectedImages.Add(FakeImage("a"));
        _viewModel.InputImages.SelectedImages.Add(FakeImage("b"));

        _viewModel.InputImages.ClearImagesCommand.Execute(null);

        _viewModel.InputImages.SelectedImages.Should().BeEmpty();
        _viewModel.StatusMessage.Should().Be("Input images cleared.");
        _viewModel.StatusKind.Should().Be(StatusKind.Info);
    }

    [Fact]
    public void SwitchModelWithNarrowerCap_TruncatesSelectedImagesToNewCap()
    {
        // Start on nano-banana-2 (cap 14), load 5 images, switch to Flux 1.1 Pro (cap 1).
        _viewModel.ProviderFilter.SelectedModel = _viewModel.ProviderFilter.AllModels.First(m => m.Value == ModelConstants.Google.NanoBanana2);
        for (var i = 0; i < 5; i++) _viewModel.InputImages.SelectedImages.Add(FakeImage($"img{i}"));
        _viewModel.InputImages.SelectedImages.Should().HaveCount(5);

        _viewModel.ProviderFilter.SelectedModel = _viewModel.ProviderFilter.AllModels.First(m => m.Value == ModelConstants.Flux.Pro11);

        _viewModel.InputImages.SelectedImages.Should().HaveCount(1);
        _viewModel.InputImages.CanAddImage.Should().BeFalse();
    }

    [Fact]
    public void CanAddImage_FlipsAtExactlyTheCap()
    {
        // gpt-image-1.5: cap is 10.
        _viewModel.ProviderFilter.SelectedModel = _viewModel.ProviderFilter.AllModels.First(m => m.Value == ModelConstants.OpenAI.GptImage15OnReplicate);

        for (var i = 0; i < 9; i++)
        {
            _viewModel.InputImages.SelectedImages.Add(FakeImage($"img{i}"));
            _viewModel.InputImages.CanAddImage.Should().BeTrue($"only {i + 1} of 10 added");
        }

        _viewModel.InputImages.SelectedImages.Add(FakeImage("img10"));
        _viewModel.InputImages.CanAddImage.Should().BeFalse("reached cap");
    }

    [Fact]
    public void ImagePrompts_MirrorsSelectedImagesOnChange()
    {
        _viewModel.InputImages.SelectedImages.Add(FakeImage("a", "a.png"));
        _viewModel.InputImages.SelectedImages.Add(FakeImage("b", "b.png"));

        _viewModel.Parameters.ImagePrompts.Should().ContainInOrder("a", "b");

        _viewModel.InputImages.SelectedImages.RemoveAt(0);
        _viewModel.Parameters.ImagePrompts.Should().ContainInOrder("b").And.HaveCount(1);
    }

    [Fact]
    public async Task GenerateImage_TwoConcurrentCalls_EachJobKeepsItsOwnPromptSnapshot()
    {
        // Two generations must be isolated so that editing Parameters.Prompt between clicks
        // (or even mid-flight) never bleeds across jobs.
        _viewModel.Parameters.ApiToken = "valid-token";

        var gate1 = new TaskCompletionSource<JobOutcome>();
        var gate2 = new TaskCompletionSource<JobOutcome>();
        var call = 0;
        _mockJobRunner
            .Setup(x => x.RunAsync(It.IsAny<ImageGenerationParameters>(), It.IsAny<CancellationToken>(), It.IsAny<IProgress<JobProgress>?>()))
            .Returns(() => Interlocked.Increment(ref call) == 1 ? gate1.Task : gate2.Task);

        _viewModel.Parameters.Prompt = "PROMPT_A";
        var run1 = _viewModel.GenerateImageCommand.ExecuteAsync(null);

        _viewModel.Parameters.Prompt = "PROMPT_B";
        var run2 = _viewModel.GenerateImageCommand.ExecuteAsync(null);

        // Both jobs must already be in the collection with frozen prompt snapshots,
        // before either runner call has completed.
        _viewModel.Queue.Jobs.Should().HaveCount(2);
        _viewModel.Queue.Jobs[0].Prompt.Should().Be("PROMPT_B"); // newest first (Insert at 0)
        _viewModel.Queue.Jobs[1].Prompt.Should().Be("PROMPT_A");
        _viewModel.Queue.Jobs[0].Parameters.Prompt.Should().Be("PROMPT_B");
        _viewModel.Queue.Jobs[1].Parameters.Prompt.Should().Be("PROMPT_A");

        // Release both tasks with a canceled-style outcome so RunJobAsync exits cleanly.
        gate1.SetResult(new JobOutcome(JobOutcomeKind.Failed, null, "canceled"));
        gate2.SetResult(new JobOutcome(JobOutcomeKind.Failed, null, "canceled"));
        await Task.WhenAll(run1, run2);
    }

    [Fact]
    public void AspectRatio_SwitchingToCompatibleModel_StaysPut()
    {
        _viewModel.ProviderFilter.SelectedModel = _viewModel.ProviderFilter.AllModels.First(m => m.Value == ModelConstants.Flux.Pro11Ultra);
        _viewModel.Pickers.AspectRatio.Selected = "21:9";

        _viewModel.ProviderFilter.SelectedModel = _viewModel.ProviderFilter.AllModels.First(m => m.Value == ModelConstants.Flux.Pro11);

        _viewModel.Parameters.AspectRatio.Should().Be("21:9");
    }

    [Fact]
    public void AspectRatio_SwitchingToIncompatibleModelThenBack_RestoresPreferred()
    {
        _viewModel.ProviderFilter.SelectedModel = _viewModel.ProviderFilter.AllModels.First(m => m.Value == ModelConstants.Flux.Pro11);
        _viewModel.Pickers.AspectRatio.Selected = "21:9";

        // GPT 1.5's AR list is just ["1:1", "3:2", "2:3"] — 21:9 is rejected, AR falls back.
        _viewModel.ProviderFilter.SelectedModel = _viewModel.ProviderFilter.AllModels.First(m => m.Value == ModelConstants.OpenAI.GptImage15OnReplicate);
        _viewModel.Parameters.AspectRatio.Should().NotBe("21:9");

        _viewModel.ProviderFilter.SelectedModel = _viewModel.ProviderFilter.AllModels.First(m => m.Value == ModelConstants.Flux.Pro11);

        _viewModel.Parameters.AspectRatio.Should().Be("21:9", "the preferred AR is restored when the new model supports it again");
    }

    [Fact]
    public void AspectRatio_UserPickOverridesInitialDefault()
    {
        // Constructor seeds the initial AR (16:9) as the preferred. A user pick replaces it.
        _viewModel.ProviderFilter.SelectedModel = _viewModel.ProviderFilter.AllModels.First(m => m.Value == ModelConstants.Flux.Pro11);
        _viewModel.Parameters.AspectRatio = "1:1";

        // GPT 1.5 supports both 16:9 (no, actually only 1:1 / 3:2 / 2:3) and 1:1 — 1:1 must win.
        _viewModel.ProviderFilter.SelectedModel = _viewModel.ProviderFilter.AllModels.First(m => m.Value == ModelConstants.OpenAI.GptImage15OnReplicate);

        _viewModel.Parameters.AspectRatio.Should().Be("1:1");
    }

    [Fact]
    public void AspectRatio_RemoveAllImages_FallsBackToPreferredWhenValid()
    {
        // Start on NanoBanana2 which supports both "16:9" and "match_input_image".
        _viewModel.ProviderFilter.SelectedModel = _viewModel.ProviderFilter.AllModels.First(m => m.Value == ModelConstants.Google.NanoBanana2);
        _viewModel.Pickers.AspectRatio.Selected = "16:9";

        _viewModel.InputImages.SelectedImages.Add(FakeImage("a"));
        _viewModel.Parameters.AspectRatio.Should().Be("match_input_image", "auto-select on 0→1 with a model that supports it");

        _viewModel.InputImages.SelectedImages.Clear();

        // Without sticky logic this would fall back to "1:1" (first non-match-input AR in NanoBanana2).
        _viewModel.Parameters.AspectRatio.Should().Be("16:9", "the user's preferred AR is restored when images are cleared");
    }

    [Fact]
    public void Prompt_WhenChanged_PersistsToUiStateStore()
    {
        _viewModel.Parameters.Prompt = "a serene mountain landscape";

        _mockUiStateStore.Verify(s => s.PersistPrompt("a serene mountain landscape"), Times.Once);
    }

    [Fact]
    public void Model_WhenChanged_PersistsToUiStateStore()
    {
        _viewModel.Parameters.Model = ModelConstants.Flux.Pro11;

        _mockUiStateStore.Verify(s => s.PersistModel(ModelConstants.Flux.Pro11), Times.Once);
    }

    [Fact]
    public void LoadSavedUiState_RestoresPromptAndModelFromStore()
    {
        _mockUiStateStore.Setup(s => s.LoadPrompt()).Returns("restored prompt");
        _mockUiStateStore.Setup(s => s.LoadModel()).Returns(ModelConstants.Flux.Pro11);

        _viewModel.LoadSavedUiState();

        _viewModel.Parameters.Prompt.Should().Be("restored prompt");
        _viewModel.Parameters.Model.Should().Be(ModelConstants.Flux.Pro11);
    }

    [Fact]
    public void LoadSavedUiState_WhenSavedModelNotInCatalog_LeavesModelUnchanged()
    {
        var initialModel = _viewModel.Parameters.Model;
        _mockUiStateStore.Setup(s => s.LoadPrompt()).Returns((string?)null);
        _mockUiStateStore.Setup(s => s.LoadModel()).Returns("openai/never-existed");

        _viewModel.LoadSavedUiState();

        _viewModel.Parameters.Model.Should().Be(initialModel);
    }

    [Fact]
    public void LoadSavedUiState_WhenStoreReturnsNullOrEmpty_LeavesParametersUntouched()
    {
        var initialPrompt = _viewModel.Parameters.Prompt;
        var initialModel = _viewModel.Parameters.Model;
        _mockUiStateStore.Setup(s => s.LoadPrompt()).Returns((string?)null);
        _mockUiStateStore.Setup(s => s.LoadModel()).Returns(string.Empty);

        _viewModel.LoadSavedUiState();

        _viewModel.Parameters.Prompt.Should().Be(initialPrompt);
        _viewModel.Parameters.Model.Should().Be(initialModel);
    }

    [Fact]
    public async Task LoadCachedCatalog_DoesNotPersistModelDuringHydrate()
    {
        // ApplyCatalog reassigning FilteredModels makes MAUI's Picker reset SelectedItem to the
        // first row, which would round-trip through SelectedModel → Parameters.Model → PersistModel
        // and overwrite the saved value. The suppression flag must keep PersistModel silent for
        // the entire hydrate.
        var merged = new List<ModelOption>
        {
            new("flux-2-max", ModelConstants.Flux.Max2, "Replicate"),
            new("flux-1.1-pro", ModelConstants.Flux.Pro11, "Replicate"),
            new("gpt-image-2", ModelConstants.OpenAI.GptImage2OnReplicate, "Replicate"),
        };
        _mockCatalogCoordinator
            .Setup(c => c.LoadCachedAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(merged);

        await _viewModel.LoadCachedCatalogAsync();

        _mockUiStateStore.Verify(s => s.PersistModel(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public void LoadSavedUiState_DoesNotPersistModel_OnRestoreOfSameValue()
    {
        // The redundant re-persist of a value we just read is wasted I/O; the suppression flag
        // also defends against any UI side-effect during the SelectedModel write.
        _mockUiStateStore.Setup(s => s.LoadModel()).Returns(ModelConstants.Flux.Pro11);

        _viewModel.LoadSavedUiState();

        _mockUiStateStore.Verify(s => s.PersistModel(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public void LoadSavedUiState_IsIdempotent_WhenCalledTwice()
    {
        _mockUiStateStore.Setup(s => s.LoadPrompt()).Returns("restored prompt");
        _mockUiStateStore.Setup(s => s.LoadModel()).Returns(ModelConstants.Flux.Pro11);

        _viewModel.LoadSavedUiState();
        _viewModel.LoadSavedUiState();

        _mockUiStateStore.Verify(s => s.LoadPrompt(), Times.Once);
        _mockUiStateStore.Verify(s => s.LoadModel(), Times.Once);
    }

    [Fact]
    public void Model_UserPickAfterRestore_StillPersists()
    {
        // The suppression flag is scoped tightly: a real user pick after boot must still
        // persist. This is the positive case that complements the two negative cases above.
        _mockUiStateStore.Setup(s => s.LoadModel()).Returns(ModelConstants.Flux.Pro11);
        _viewModel.LoadSavedUiState();
        _viewModel.Parameters.Model.Should().Be(ModelConstants.Flux.Pro11, "the restore has to have happened");

        SelectModel(ModelConstants.Flux.Klein4b);

        _mockUiStateStore.Verify(s => s.PersistModel(ModelConstants.Flux.Klein4b), Times.Once);
        _mockUiStateStore.Verify(s => s.PersistModel(It.IsAny<string>()), Times.Once, "only the pick is saved, not the restore");
    }

    // Repro for the bug "model isn't persisted, always shows flux-2-max" — simulate the full
    // OnAppearing sequence (catalog hydrate → restore from store) and verify the user's last-
    // picked model survives a "restart" (a fresh VM instance reading the same store).
    [Fact]
    public async Task ModelPersistAndRestore_AcrossSimulatedRestart_PicksRestoredValue()
    {
        // Stand-in shared store: behaves like a real Preferences-backed singleton, so the
        // second VM "restart" sees the value the first VM wrote.
        string? sharedPrompt = null;
        string? sharedModel = null;
        var sharedStore = new Mock<IUiStateStore>();
        sharedStore.Setup(s => s.PersistPrompt(It.IsAny<string>())).Callback<string>(v => sharedPrompt = v);
        sharedStore.Setup(s => s.PersistModel(It.IsAny<string>())).Callback<string>(v => sharedModel = v);
        sharedStore.Setup(s => s.LoadPrompt()).Returns(() => sharedPrompt);
        sharedStore.Setup(s => s.LoadModel()).Returns(() => sharedModel);

        // Realistic merged catalog (live entries with raw Display, mirrors a real cache hydrate).
        var merged = new List<ModelOption>
        {
            new("flux-1.1-pro", ModelConstants.Flux.Pro11, "Replicate"),
            new("flux-2-max", ModelConstants.Flux.Max2, "Replicate"),
            new("gpt-image-1.5", ModelConstants.OpenAI.GptImage15OnReplicate, "Replicate"),
            new("gpt-image-2", ModelConstants.OpenAI.GptImage2OnReplicate, "Replicate"),
        };
        var coordinator1 = new Mock<IModelCatalogCoordinator>();
        coordinator1.Setup(c => c.LoadCachedAsync(It.IsAny<CancellationToken>())).ReturnsAsync(merged);

        // Session 1: hydrate catalog, user picks gpt-image-2.
        var vm1 = new GeneratorViewModel(
            new Mock<IJobRunner>().Object,
            TestCoordinators.Tokens(),
            TestCoordinators.Settings(sharedStore.Object),
            new Mock<ICivitaiPostingService>().Object,
            sharedStore.Object,
            coordinator1.Object,
            ModelDescriptorRegistry.Default(),
            new Mock<IPromptBatchParser>().Object,
            new Mock<IComfyUiCheckpointService>().Object,
            new Mock<IGalleryService>().Object,
            NullLogger<GeneratorViewModel>.Instance);

        await vm1.LoadCachedCatalogAsync();
        vm1.LoadSavedUiState();  // first launch: nothing stored, no-op

        vm1.ProviderFilter.SelectedModel = vm1.ProviderFilter.FilteredModels.First(m => m.Value == ModelConstants.OpenAI.GptImage2OnReplicate);

        sharedModel.Should().Be(ModelConstants.OpenAI.GptImage2OnReplicate,
            "the user's pick must be persisted exactly, not overwritten by a downstream auto-selection");

        // Session 2: fresh VM (simulates app restart). Same store, same catalog.
        var coordinator2 = new Mock<IModelCatalogCoordinator>();
        coordinator2.Setup(c => c.LoadCachedAsync(It.IsAny<CancellationToken>())).ReturnsAsync(merged);

        var vm2 = new GeneratorViewModel(
            new Mock<IJobRunner>().Object,
            TestCoordinators.Tokens(),
            TestCoordinators.Settings(sharedStore.Object),
            new Mock<ICivitaiPostingService>().Object,
            sharedStore.Object,
            coordinator2.Object,
            ModelDescriptorRegistry.Default(),
            new Mock<IPromptBatchParser>().Object,
            new Mock<IComfyUiCheckpointService>().Object,
            new Mock<IGalleryService>().Object,
            NullLogger<GeneratorViewModel>.Instance);

        await vm2.LoadCachedCatalogAsync();
        vm2.LoadSavedUiState();

        vm2.Parameters.Model.Should().Be(ModelConstants.OpenAI.GptImage2OnReplicate);
        vm2.ProviderFilter.SelectedModel?.Value.Should().Be(ModelConstants.OpenAI.GptImage2OnReplicate);
        sharedModel.Should().Be(ModelConstants.OpenAI.GptImage2OnReplicate,
            "the stored value must still be the user's pick after the simulated restart");
    }

    // --- Ideogram V4 ---

    private static ModelOption IdeogramOption(GeneratorViewModel vm) =>
        vm.ProviderFilter.AllModels.First(m => m.Value == ModelConstants.Ideogram.V4Quality);

    [Fact]
    public void SelectIdeogram_ShowsIdeogramOptions_AndResolutionPicker()
    {
        _viewModel.ProviderFilter.SelectedModel = IdeogramOption(_viewModel);

        _viewModel.SupportsIdeogramOptions.Should().BeTrue();
        _viewModel.SupportsResolution.Should().BeTrue("the single shared picker is visible for Ideogram too");
    }

    [Fact]
    public void SelectIdeogram_ForcesOutputFormatToPng()
    {
        _viewModel.Parameters.OutputFormat = ImageOutputFormat.Webp;

        _viewModel.ProviderFilter.SelectedModel = IdeogramOption(_viewModel);

        _viewModel.Parameters.OutputFormat.Should().Be(ImageOutputFormat.Png);
    }

    [Fact]
    public void LeavingIdeogram_ClearsUseJsonPrompt()
    {
        _viewModel.ProviderFilter.SelectedModel = IdeogramOption(_viewModel);
        _viewModel.Parameters.UseJsonPrompt = true;

        _viewModel.ProviderFilter.SelectedModel =
            _viewModel.ProviderFilter.AllModels.First(m => m.Value == ModelConstants.Flux.Pro11);

        _viewModel.Parameters.UseJsonPrompt.Should().BeFalse();
    }

    [Fact]
    public void JsonPromptMode_GatesValidityOnValidJson()
    {
        _viewModel.Parameters.ApiToken = "token";
        _viewModel.ProviderFilter.SelectedModel = IdeogramOption(_viewModel);
        _viewModel.Parameters.UseJsonPrompt = true;

        _viewModel.Parameters.Prompt = "not json";
        _viewModel.IsValid.Should().BeFalse("structured-JSON mode requires the box to be valid JSON");

        _viewModel.Parameters.Prompt = """{"high_level_description":"a cat"}""";
        _viewModel.IsValid.Should().BeTrue();
    }

    // --- Batch (textfile) ---

    [Fact]
    public async Task RunBatchAsync_PreservesFileOrder_TopJobIsFirstPrompt()
    {
        _viewModel.Parameters.ApiToken = "valid-token";
        _mockJobRunner
            .Setup(x => x.RunAsync(It.IsAny<ImageGenerationParameters>(), It.IsAny<CancellationToken>(), It.IsAny<IProgress<JobProgress>?>()))
            .ReturnsAsync(new JobOutcome(JobOutcomeKind.Saved, FakeSavePath, $"Saved to {FakeSavePath}"));

        await _viewModel.Batch.RunBatchAsync(["P1", "P2", "P3"]);

        _viewModel.Queue.Jobs.Should().HaveCount(3);
        _viewModel.Queue.Jobs[0].Prompt.Should().Be("P1");
        _viewModel.Queue.Jobs[1].Prompt.Should().Be("P2");
        _viewModel.Queue.Jobs[2].Prompt.Should().Be("P3");
        _viewModel.Queue.Jobs.Should().AllSatisfy(j =>
        {
            j.StatusKind.Should().Be(StatusKind.Success);
            j.IsRunning.Should().BeFalse();
        });
        _viewModel.Batch.IsBatchRunning.Should().BeFalse();
        _viewModel.StatusMessage.Should().Contain("3 ok").And.Contain("0 failed");
    }

    [Fact]
    public async Task RunBatchAsync_OneJobFails_OthersStillRunAndSummaryFlagsFailure()
    {
        _viewModel.Parameters.ApiToken = "valid-token";
        var call = 0;
        _mockJobRunner
            .Setup(x => x.RunAsync(It.IsAny<ImageGenerationParameters>(), It.IsAny<CancellationToken>(), It.IsAny<IProgress<JobProgress>?>()))
            .ReturnsAsync(() =>
            {
                Interlocked.Increment(ref call);
                // Middle prompt fails; others succeed.
                return call == 2
                    ? new JobOutcome(JobOutcomeKind.Failed, null, "boom")
                    : new JobOutcome(JobOutcomeKind.Saved, FakeSavePath, $"Saved to {FakeSavePath}");
            });

        await _viewModel.Batch.RunBatchAsync(["A", "B", "C"]);

        _viewModel.Queue.Jobs.Should().HaveCount(3);
        _viewModel.Queue.Jobs[0].StatusKind.Should().Be(StatusKind.Success); // A
        _viewModel.Queue.Jobs[1].StatusKind.Should().Be(StatusKind.Error);   // B
        _viewModel.Queue.Jobs[2].StatusKind.Should().Be(StatusKind.Success); // C
        _viewModel.StatusMessage.Should().Contain("2 ok").And.Contain("1 failed");
        _viewModel.StatusKind.Should().Be(StatusKind.Warning);
    }

    [Fact]
    public async Task RunBatchAsync_RandomizeSeed_GivesEachJobADistinctSeed()
    {
        _viewModel.Parameters.ApiToken = "valid-token";
        // Pick a model that supports seed so RandomizeSeed actually matters.
        _viewModel.ProviderFilter.SelectedModel = _viewModel.ProviderFilter.AllModels.First(m => m.Value == ModelConstants.Flux.Pro11);
        _viewModel.Parameters.RandomizeSeed = true;

        var capturedSeeds = new List<long>();
        _mockJobRunner
            .Setup(x => x.RunAsync(It.IsAny<ImageGenerationParameters>(), It.IsAny<CancellationToken>(), It.IsAny<IProgress<JobProgress>?>()))
            .ReturnsAsync((ImageGenerationParameters p, CancellationToken _, IProgress<JobProgress>? _) =>
            {
                capturedSeeds.Add(p.Seed);
                return new JobOutcome(JobOutcomeKind.Saved, FakeSavePath, "ok");
            });

        await _viewModel.Batch.RunBatchAsync(["p1", "p2", "p3"]);

        capturedSeeds.Should().HaveCount(3);
        capturedSeeds.Distinct().Should().HaveCount(3,
            "each prompt should get its own randomized seed when RandomizeSeed is true");
    }

    [Fact]
    public async Task RunBatchAsync_EmptyList_NoJobsAddedAndIsBatchRunningStaysFalse()
    {
        _viewModel.Parameters.ApiToken = "valid-token";

        await _viewModel.Batch.RunBatchAsync([]);

        _viewModel.Queue.Jobs.Should().BeEmpty();
        _viewModel.Batch.IsBatchRunning.Should().BeFalse();
    }

    [Fact]
    public async Task CancelBatch_LetsInFlightJobFinish_AndDrainsQueue()
    {
        // Replicate predictions are already paid for once they're submitted — the user's
        // explicit constraint is that CancelBatch must not abort the in-flight job, only
        // stop the queue from starting any further jobs.
        _viewModel.Parameters.ApiToken = "valid-token";

        var firstJobGate = new TaskCompletionSource<JobOutcome>();
        var firstJobStarted = new TaskCompletionSource<bool>();
        var runAsyncCalls = 0;
        _mockJobRunner
            .Setup(x => x.RunAsync(It.IsAny<ImageGenerationParameters>(), It.IsAny<CancellationToken>(), It.IsAny<IProgress<JobProgress>?>()))
            .Returns((ImageGenerationParameters _, CancellationToken _, IProgress<JobProgress>? _) =>
            {
                if (Interlocked.Increment(ref runAsyncCalls) == 1)
                {
                    firstJobStarted.TrySetResult(true);
                    return firstJobGate.Task;
                }
                // If the loop ever reaches a second call, the test fails — the queue
                // should have been drained without invoking the runner again.
                throw new InvalidOperationException("Runner should not be called for canceled-queued jobs.");
            });

        var batchTask = _viewModel.Batch.RunBatchAsync(["first", "second", "third"]);

        await firstJobStarted.Task; // wait until the first job is actually running
        _viewModel.Batch.CancelBatchCommand.Execute(null);

        // Let the in-flight job finish naturally (success).
        firstJobGate.SetResult(new JobOutcome(JobOutcomeKind.Saved, FakeSavePath, $"Saved to {FakeSavePath}"));
        await batchTask;

        _viewModel.Queue.Jobs.Should().HaveCount(3);
        _viewModel.Queue.Jobs[0].StatusKind.Should().Be(StatusKind.Success, "the in-flight job should finish, not be canceled");
        _viewModel.Queue.Jobs[1].StatusKind.Should().Be(StatusKind.Canceled);
        _viewModel.Queue.Jobs[2].StatusKind.Should().Be(StatusKind.Canceled);
        runAsyncCalls.Should().Be(1, "queued jobs after the cancel must not be submitted to the runner");
        _viewModel.StatusMessage.Should().Contain("1 ok").And.Contain("2 canceled");
    }

    // --- Structured-JSON validation chain (paste/clear/paste + state label) ------------------

    private void SelectIdeogramTurbo()
    {
        var ideogram = _viewModel.ProviderFilter.AllModels.First(m => m.Value == ModelConstants.Ideogram.V4Turbo);
        _viewModel.ProviderFilter.SelectedModel = ideogram;
        _viewModel.Parameters.ApiToken = "valid-token";
    }

    // Pins the VM half of the paste -> clear -> paste-new repro: every Prompt write must
    // revalidate. (The in-app bug was the WinUI Editor binding not delivering the writes;
    // the view fix splits the binding, this proves the VM does its part for each delivery.)
    [Fact]
    public void IsValid_JsonMode_TracksEveryPromptRewrite()
    {
        SelectIdeogramTurbo();
        _viewModel.Parameters.UseJsonPrompt = true;

        _viewModel.Parameters.Prompt = "{\"high_level_description\":\"x\"}";
        _viewModel.IsValid.Should().BeTrue();

        _viewModel.Parameters.Prompt = string.Empty;
        _viewModel.IsValid.Should().BeFalse();

        _viewModel.Parameters.Prompt = "definitely not json";
        _viewModel.IsValid.Should().BeFalse();

        _viewModel.Parameters.Prompt = "{\"high_level_description\":\"y\"}";
        _viewModel.IsValid.Should().BeTrue();
    }

    [Fact]
    public void JsonPromptStateText_NullOutsideStructuredMode()
    {
        SelectIdeogramTurbo();
        _viewModel.Parameters.Prompt = "anything";

        _viewModel.JsonPromptStateText.Should().BeNull("checkbox is off");

        _viewModel.Parameters.UseJsonPrompt = true;
        _viewModel.JsonPromptStateText.Should().NotBeNull();

        _viewModel.Parameters.UseJsonPrompt = false;
        _viewModel.JsonPromptStateText.Should().BeNull("toggling off must clear the label");
    }

    [Fact]
    public void JsonPromptStateText_NullForNonIdeogramModels()
    {
        _viewModel.Parameters.ApiToken = "valid-token";
        _viewModel.Parameters.Prompt = "plain prompt"; // default model is GPT, not Ideogram

        _viewModel.JsonPromptStateText.Should().BeNull();
    }

    [Fact]
    public void LoadSavedUiState_RestoresUseJsonPrompt_OnSavedIdeogramModel()
    {
        _mockUiStateStore.Setup(s => s.LoadPrompt()).Returns("{\"a\":1}");
        _mockUiStateStore.Setup(s => s.LoadModel()).Returns(ModelConstants.Ideogram.V4Turbo);
        _mockUiStateStore.Setup(s => s.LoadUseJsonPrompt()).Returns(true);

        _viewModel.LoadSavedUiState();

        _viewModel.Parameters.UseJsonPrompt.Should().BeTrue();
        // The restore itself must not re-persist (it isn't a user preference change).
        _mockUiStateStore.Verify(s => s.PersistUseJsonPrompt(It.IsAny<bool>()), Times.Never);
    }

    [Fact]
    public void LoadSavedUiState_IgnoresSavedToggle_OnNonIdeogramModel()
    {
        _mockUiStateStore.Setup(s => s.LoadModel()).Returns(ModelConstants.Flux.Pro11);
        _mockUiStateStore.Setup(s => s.LoadUseJsonPrompt()).Returns(true);

        _viewModel.LoadSavedUiState();

        _viewModel.Parameters.UseJsonPrompt.Should().BeFalse("the toggle is meaningless on non-Ideogram models");
    }

    [Fact]
    public void UseJsonPrompt_UserToggle_Persists()
    {
        SelectIdeogramTurbo();

        _viewModel.Parameters.UseJsonPrompt = true;

        _mockUiStateStore.Verify(s => s.PersistUseJsonPrompt(true), Times.Once);
    }

    [Fact]
    public void UseJsonPrompt_AutoClearOnModelSwitch_DoesNotPersistFalse()
    {
        SelectIdeogramTurbo();
        _viewModel.Parameters.UseJsonPrompt = true;

        var flux = _viewModel.ProviderFilter.AllModels.First(m => m.Value == ModelConstants.Flux.Pro11);
        _viewModel.ProviderFilter.SelectedModel = flux;

        _viewModel.Parameters.UseJsonPrompt.Should().BeFalse("RefreshCapabilities auto-clears on non-Ideogram models");
        _mockUiStateStore.Verify(s => s.PersistUseJsonPrompt(false), Times.Never,
            "a capability-driven clear must not erase the user's saved preference");
    }

    private const string ComfyModelId = "comfyui/Ideogram workflow_MR";

    private void SelectComfyWorkflow()
    {
        // Workflow entries come from the folder-scan catalog, not the seed list — surface one
        // (next to the models the switch tests hop between) the way ApplyCatalog would after
        // a real load. ApplyCatalog replaces AllModels, so include everything needed.
        _viewModel.ProviderFilter.ApplyCatalog(
        [
            new ModelOption("Ideogram V4 Turbo", ModelConstants.Ideogram.V4Turbo, "Replicate"),
            new ModelOption("Flux 1.1 Pro", ModelConstants.Flux.Pro11, "Replicate"),
            new ModelOption("Ideogram workflow_MR (ComfyUI)", ComfyModelId, "ComfyUI"),
        ]);
        _viewModel.ProviderFilter.SelectedModel =
            _viewModel.ProviderFilter.AllModels.First(m => m.Value == ComfyModelId);
    }

    [Fact]
    public void UseJsonPrompt_SurvivesIdeogramToComfySwitch_ButClearsOnFlux()
    {
        SelectComfyWorkflow();
        SelectIdeogramTurbo();
        _viewModel.Parameters.UseJsonPrompt = true;

        _viewModel.ProviderFilter.SelectedModel =
            _viewModel.ProviderFilter.AllModels.First(m => m.Value == ComfyModelId);
        _viewModel.Parameters.UseJsonPrompt.Should().BeTrue(
            "ComfyUI workflow models consume the caption JSON, so the toggle must survive");

        var flux = _viewModel.ProviderFilter.AllModels.First(m => m.Value == ModelConstants.Flux.Pro11);
        _viewModel.ProviderFilter.SelectedModel = flux;
        _viewModel.Parameters.UseJsonPrompt.Should().BeFalse("Flux has no JSON prompt field");
    }

    [Fact]
    public void IsValid_ComfyModel_RequiresNoApiToken_ButValidatesJsonMode()
    {
        SelectComfyWorkflow();
        _viewModel.Parameters.ApiToken = "";
        _viewModel.Parameters.Prompt = "a plain prompt";

        _viewModel.IsValid.Should().BeTrue("the ComfyUI server is the user's own — no token exists");

        _viewModel.Parameters.UseJsonPrompt = true;
        _viewModel.IsValid.Should().BeFalse("JSON mode demands valid JSON");
        _viewModel.JsonPromptStateText.Should().Contain("not valid");

        _viewModel.Parameters.Prompt = "{\"high_level_description\":\"x\"}";
        _viewModel.IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task GenerateImage_ComfyModel_RunsWithoutApiToken()
    {
        SelectComfyWorkflow();
        _viewModel.Parameters.ApiToken = "";
        _viewModel.Parameters.Prompt = "a plain prompt";

        _mockJobRunner
            .Setup(x => x.RunAsync(It.IsAny<ImageGenerationParameters>(), It.IsAny<CancellationToken>(), It.IsAny<IProgress<JobProgress>?>()))
            .ReturnsAsync(new JobOutcome(JobOutcomeKind.Saved, FakeSavePath, $"Saved to {FakeSavePath}"));

        await _viewModel.GenerateImageCommand.ExecuteAsync(null);

        _viewModel.Queue.Jobs.Should().HaveCount(1, "the missing-token gate must exempt comfyui/* models");
        _viewModel.Queue.Jobs[0].StatusKind.Should().Be(StatusKind.Success);
    }

    [Fact]
    public void Resolution_UserPick_Persists()
    {
        SelectIdeogramTurbo(); // RefreshCapabilities defaults Resolution to "Auto" (suppressed)

        _viewModel.Pickers.Resolution.Selected = "1440x2880";

        _mockUiStateStore.Verify(s => s.PersistResolution("1440x2880", It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public void Resolution_CapabilityFallbackOnModelSwitch_DoesNotPersist()
    {
        SelectIdeogramTurbo(); // forces Resolution -> "Auto" because the prior value isn't Ideogram-valid

        _viewModel.Parameters.Resolution.Should().Be("Auto");
        _mockUiStateStore.Verify(s => s.PersistResolution(It.IsAny<string>(), It.IsAny<string?>()), Times.Never,
            "a capability fallback isn't a user pick and must not overwrite the saved choice");
    }

    [Fact]
    public void LoadSavedUiState_RestoresResolution_WhenSavedModelOffersIt()
    {
        _mockUiStateStore.Setup(s => s.LoadModel()).Returns(ModelConstants.Ideogram.V4Turbo);
        _mockUiStateStore.Setup(s => s.LoadResolution(It.IsAny<string?>())).Returns("1440x2880");

        _viewModel.LoadSavedUiState();

        _viewModel.Parameters.Resolution.Should().Be("1440x2880");
        // The restore itself must not re-persist.
        _mockUiStateStore.Verify(s => s.PersistResolution(It.IsAny<string>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public void LoadSavedUiState_IgnoresResolution_NotOfferedByTheModel()
    {
        _mockUiStateStore.Setup(s => s.LoadModel()).Returns(ModelConstants.Ideogram.V4Turbo);
        _mockUiStateStore.Setup(s => s.LoadResolution(It.IsAny<string?>())).Returns("999x999");

        _viewModel.LoadSavedUiState();

        _viewModel.Parameters.Resolution.Should().Be("Auto", "the capability fallback stays when the saved value is foreign");
    }

    [Fact]
    public void JsonPromptStateText_ReflectsJsonValidity()
    {
        SelectIdeogramTurbo();
        _viewModel.Parameters.UseJsonPrompt = true;

        _viewModel.Parameters.Prompt = "{\"a\":1}";
        _viewModel.JsonPromptStateText.Should().Contain("valid ✓");

        _viewModel.Parameters.Prompt = "not json";
        _viewModel.JsonPromptStateText.Should().Contain("not valid");
    }

    [Fact]
    public void JsonPromptStateText_InvalidJson_ShowsParseDetailWithPosition()
    {
        // "not valid JSON" alone sent the user hunting through a 1700-char compact blob for
        // a missing root brace (2026-06-11); the label must say what broke and where.
        SelectIdeogramTurbo();
        _viewModel.Parameters.UseJsonPrompt = true;

        _viewModel.Parameters.Prompt = "{\"a\":1"; // unclosed root object

        _viewModel.JsonPromptStateText.Should().Contain("not valid");
        _viewModel.JsonPromptStateText.Should().Contain("pos", "the parse-error position guides the fix");
    }

    // The tests below fake what the WinUI Picker does to its PickerChoice: it pushes null (or its
    // first item) while ItemsSource is swapped, synchronously from inside the Options change, and
    // null again on a later dispatcher tick. None of that is a pick: nothing may be persisted, and
    // the value in Parameters must survive.

    private void PushDuringSwap(PickerChoice choice, Func<PickerChoice, string?> push) =>
        choice.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PickerChoice.Options)) choice.Selected = push(choice);
        };

    [Fact]
    public void Resolution_PickerNullPushDuringOptionsSwap_DoesNotPersist_AndFallbackRecovers()
    {
        PushDuringSwap(_viewModel.Pickers.Resolution, _ => null);

        SelectIdeogramTurbo();

        _mockUiStateStore.Verify(s => s.PersistResolution(It.IsAny<string>(), It.IsAny<string?>()), Times.Never,
            "a binding artifact must never overwrite the saved resolution");
        _viewModel.Parameters.Resolution.Should().Be("Auto");
        _viewModel.Pickers.Resolution.Selected.Should().Be("Auto");
    }

    [Fact]
    public void Resolution_PickerFirstItemPushDuringOptionsSwap_DoesNotPersist()
    {
        // A Picker that resets to the first row pushes a value that IS in the new list; only the
        // swap itself tells it from a user pick.
        PushDuringSwap(_viewModel.Pickers.Resolution, c => c.Options.Count > 0 ? c.Options[0] : null);

        SelectIdeogramTurbo();

        _mockUiStateStore.Verify(s => s.PersistResolution(It.IsAny<string>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public void Resolution_PushOutsideCurrentOptions_IsIgnored()
    {
        SelectIdeogramTurbo();
        var before = _viewModel.Parameters.Resolution;

        // A null on binding attach (page recreation), or a value the current model doesn't offer.
        _viewModel.Pickers.Resolution.Selected = null;
        _viewModel.Pickers.Resolution.Selected = "999x999";

        _viewModel.Parameters.Resolution.Should().Be(before);
        _mockUiStateStore.Verify(s => s.PersistResolution(It.IsAny<string>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public void Resolution_ProgrammaticWrite_IsShownButNotPersisted()
    {
        SelectIdeogramTurbo();

        _viewModel.Parameters.Resolution = "1440x2880"; // a restore, Remix, or the editor's Apply

        _viewModel.Pickers.Resolution.Selected.Should().Be("1440x2880");
        _mockUiStateStore.Verify(s => s.PersistResolution(It.IsAny<string>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public void LoadSavedUiState_RestoresResolution_DespitePickerNullPushOnOptionsSwap()
    {
        // The in-app startup: the model restore swaps the options, the Picker pushes null mid-swap,
        // and the saved value must still both survive in storage and win in Parameters.
        _mockUiStateStore.Setup(s => s.LoadModel()).Returns(ModelConstants.Ideogram.V4Turbo);
        _mockUiStateStore.Setup(s => s.LoadResolution(It.IsAny<string?>())).Returns("1440x2880");
        PushDuringSwap(_viewModel.Pickers.Resolution, _ => null);

        _viewModel.LoadSavedUiState();

        _viewModel.Parameters.Resolution.Should().Be("1440x2880");
        _mockUiStateStore.Verify(s => s.PersistResolution(It.IsAny<string>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public void LoadSavedUiState_RestoresAspectRatio_DespitePickerPushOnOptionsSwap()
    {
        // The AR Picker pushes a VALID first option on the swap, not null.
        SelectComfyWorkflow(); // catalog contains the workflow entry (its AR list has "2:3 (Portrait Photo)")
        SelectIdeogramTurbo(); // move away so the restore below actually switches back and swaps the AR options
        _mockUiStateStore.Setup(s => s.LoadModel()).Returns(ComfyModelId);
        _mockUiStateStore.Setup(s => s.LoadAspectRatio(It.IsAny<string?>())).Returns("2:3 (Portrait Photo)");
        PushDuringSwap(_viewModel.Pickers.AspectRatio, c => c.Options.Count > 0 ? c.Options[0] : null);

        _viewModel.LoadSavedUiState();

        _viewModel.Parameters.AspectRatio.Should().Be("2:3 (Portrait Photo)");
        _mockUiStateStore.Verify(
            s => s.PersistAspectRatio(It.IsAny<string>(), It.IsAny<string?>()), Times.Never,
            "a binding artifact must never overwrite the saved aspect ratio");
    }

    [Fact]
    public void Resolution_SurvivesIdeogramToIdeogramModelSwitch_DespitePickerNullPush()
    {
        PushDuringSwap(_viewModel.Pickers.Resolution, _ => null);
        SelectIdeogramTurbo();
        _viewModel.Pickers.Resolution.Selected = "1440x2880"; // user pick, persists once

        var quality = _viewModel.ProviderFilter.AllModels.First(m => m.Value == ModelConstants.Ideogram.V4Quality);
        _viewModel.ProviderFilter.SelectedModel = quality;

        _viewModel.Parameters.Resolution.Should().Be("1440x2880", "the new model offers the same value");
        _mockUiStateStore.Verify(s => s.PersistResolution("1440x2880", It.IsAny<string?>()), Times.Once,
            "only the user pick persists; the switch must neither re-persist nor overwrite");
    }

    [Fact]
    public void Resolution_SavedValueAdopted_WhenSwitchingToModelThatOffersIt()
    {
        // Mid-session sticky restore: coming from a model without resolutions, the saved
        // user preference (not the first option) wins when the new model offers it.
        _mockUiStateStore.Setup(s => s.LoadResolution(It.IsAny<string?>())).Returns("1440x2880");

        SelectIdeogramTurbo();

        _viewModel.Parameters.Resolution.Should().Be("1440x2880");
        _mockUiStateStore.Verify(s => s.PersistResolution(It.IsAny<string>(), It.IsAny<string?>()), Times.Never,
            "adopting the saved value is a restore, not a user pick");
    }

    // Resolution persistence is per option-format FAMILY (ComfyUI MP presets vs everything
    // else): the store keys on the model id so Ideogram <-> ComfyUI switches restore each
    // family's last pick instead of slamming to the first option.

    [Fact]
    public void Resolution_ComfyPick_PersistsUnderTheComfyModelsFamily()
    {
        SelectComfyWorkflow();

        _viewModel.Pickers.Resolution.Selected = "2.0 MP";

        _mockUiStateStore.Verify(s => s.PersistResolution("2.0 MP", ComfyModelId), Times.Once);
    }

    [Fact]
    public void RefreshCapabilities_LoadsSavedResolution_ForTheNewModelsFamily()
    {
        _mockUiStateStore.Setup(s => s.LoadResolution(ComfyModelId)).Returns("2.0 MP");

        SelectComfyWorkflow();

        _viewModel.Parameters.Resolution.Should().Be("2.0 MP",
            "the switch must consult the NEW model's family, not the legacy key");
    }

    [Fact]
    public void Resolution_SwitchIdeogramToComfyAndBack_RestoresEachFamilysChoice()
    {
        _mockUiStateStore
            .Setup(s => s.LoadResolution(It.Is<string?>(m => ModelConstants.ComfyUi.IsId(m))))
            .Returns("2.0 MP");
        _mockUiStateStore
            .Setup(s => s.LoadResolution(It.Is<string?>(m => !ModelConstants.ComfyUi.IsId(m))))
            .Returns("1440x2880");

        SelectComfyWorkflow();
        SelectIdeogramTurbo();
        _viewModel.Parameters.Resolution.Should().Be("1440x2880");

        _viewModel.ProviderFilter.SelectedModel =
            _viewModel.ProviderFilter.AllModels.First(m => m.Value == ComfyModelId);
        _viewModel.Parameters.Resolution.Should().Be("2.0 MP");

        SelectIdeogramTurbo();
        _viewModel.Parameters.Resolution.Should().Be("1440x2880");
    }

    [Fact]
    public void LoadSavedUiState_RestoresComfyResolution_WhenSavedModelIsComfy()
    {
        SelectComfyWorkflow(); // catalog contains the workflow entry
        SelectIdeogramTurbo(); // move away so the restore below actually switches back
        _mockUiStateStore.Setup(s => s.LoadModel()).Returns(ComfyModelId);
        _mockUiStateStore.Setup(s => s.LoadResolution(ComfyModelId)).Returns("2.0 MP");

        _viewModel.LoadSavedUiState();

        _viewModel.Parameters.Model.Should().Be(ComfyModelId);
        _viewModel.Parameters.Resolution.Should().Be("2.0 MP");
    }

    // --- ComfyUI resolution slot (ResolutionSelector) ----------------------------------------
    // Both pickers patch a ResolutionSelector only. A workflow without one sizes itself, so the
    // pickers hide and no megapixels are sent; one exported above 4 MP offers values up to its own.

    private void SetupResolutionSlot(ComfyUiResolutionSlot? slot) =>
        _mockCheckpointService
            .Setup(s => s.GetWorkflowResolutionSlotAsync(ComfyWorkflowName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(slot);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ComfyWorkflow_TakesReferenceImages_FollowsTheWorkflowProbe(bool edits)
    {
        _mockCheckpointService
            .Setup(s => s.GetWorkflowInputImageCountAsync(ComfyWorkflowName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);
        _mockCheckpointService
            .Setup(s => s.GetWorkflowTakesReferenceImagesAsync(ComfyWorkflowName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(edits);

        SelectComfyWorkflow();
        _viewModel.ComfyUi.TakesReferenceImages.Should().Be(edits);

        SelectIdeogramTurbo();
        _viewModel.ComfyUi.TakesReferenceImages.Should().BeFalse("only a ComfyUI workflow edits through image_k");
    }

    // --- ComfyUI img2img strength (the workflow's single literal denoise) --------------------

    private void SetupDenoiseSlot(double? baked) =>
        _mockCheckpointService
            .Setup(s => s.GetWorkflowDenoiseAsync(ComfyWorkflowName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(baked);

    [Fact]
    public void ComfyWorkflow_WithDenoiseSlot_ShowsTheSliderAtTheWorkflowsValue()
    {
        SetupDenoiseSlot(0.7);

        SelectComfyWorkflow();

        _viewModel.ComfyUi.SupportsDenoise.Should().BeTrue();
        _viewModel.ComfyUi.Denoise.Should().Be(0.7);
        _viewModel.Parameters.ComfyUiDenoise.Should().Be(0.7);
    }

    [Theory]
    [InlineData(0.4321, 0.45)]
    [InlineData(0.62, 0.6)]
    [InlineData(0.01, 0.1)]
    [InlineData(1.0, 1.0)]
    public void DenoiseSlider_SnapsToSteps(double slider, double expected)
    {
        SetupDenoiseSlot(0.7);
        SelectComfyWorkflow();

        _viewModel.ComfyUi.Denoise = slider;

        _viewModel.Parameters.ComfyUiDenoise.Should().Be(expected);
    }

    [Fact]
    public void ComfyWorkflow_WithoutDenoiseSlot_HidesTheSliderAndSendsNoDenoise()
    {
        SetupDenoiseSlot(0.7);
        SelectComfyWorkflow();
        SetupDenoiseSlot(null);

        SelectIdeogramTurbo();
        _viewModel.Parameters.ComfyUiDenoise.Should().BeNull("a non-ComfyUI model has no strength slot");
        SelectComfyWorkflow();

        _viewModel.ComfyUi.SupportsDenoise.Should().BeFalse();
        _viewModel.Parameters.ComfyUiDenoise.Should().BeNull();
        _viewModel.ComfyUi.Denoise = 0.3;
        _viewModel.Parameters.ComfyUiDenoise.Should().BeNull("a hidden slider patches nothing");
    }

    [Fact]
    public void ComfyWorkflow_WithoutResolutionSelector_HidesBothPickersAndSendsNoMegapixels()
    {
        SetupResolutionSlot(null);

        SelectComfyWorkflow();

        _viewModel.Capabilities.AspectRatio.Should().BeFalse();
        _viewModel.SupportsResolution.Should().BeFalse();
        _viewModel.Pickers.Resolution.Options.Should().BeEmpty();
        _viewModel.Parameters.Resolution.Should().BeEmpty(
            "a megapixel value nothing patches must not reach the request or the metadata");
        _mockUiStateStore.Verify(s => s.PersistResolution(It.IsAny<string>(), It.IsAny<string?>()), Times.Never,
            "hiding the picker is not a user pick");
    }

    [Fact]
    public void ComfyWorkflow_WithoutResolutionSelector_ThenAWorkflowWithOne_ShowsThePickersAgain()
    {
        SetupResolutionSlot(null);
        SelectComfyWorkflow();
        SelectIdeogramTurbo();
        SetupResolutionSlot(new ComfyUiResolutionSlot(4.0));

        SelectComfyWorkflow();

        _viewModel.Capabilities.AspectRatio.Should().BeTrue();
        _viewModel.SupportsResolution.Should().BeTrue();
        _viewModel.Parameters.Resolution.Should().NotBeEmpty();
    }

    [Fact]
    public void ComfyWorkflow_WithLinkedMegapixels_ShowsOnlyTheAspectRatio()
    {
        SetupResolutionSlot(new ComfyUiResolutionSlot(null, HasAspectRatio: true));

        SelectComfyWorkflow();

        _viewModel.Capabilities.AspectRatio.Should().BeTrue();
        _viewModel.SupportsResolution.Should().BeFalse();
        _viewModel.Parameters.Resolution.Should().BeEmpty("nothing patches the megapixels");
    }

    [Fact]
    public void ComfyWorkflow_ScalingItsInputImage_ShowsOnlyMegapixelsAtItsOwnValue()
    {
        // A 1.0 MP pick carried over from another workflow must not shrink an img2img job.
        _viewModel.Parameters.Resolution = "1.0 MP";
        SetupResolutionSlot(new ComfyUiResolutionSlot(4.0, HasAspectRatio: false));

        SelectComfyWorkflow();

        _viewModel.Capabilities.AspectRatio.Should().BeFalse("the input image sets the aspect ratio");
        _viewModel.SupportsResolution.Should().BeTrue();
        _viewModel.Parameters.Resolution.Should().Be("4.0 MP");
    }

    [Fact]
    public void ComfyWorkflow_ScalingItsInputImage_RestoresTheSavedPick()
    {
        SetupResolutionSlot(new ComfyUiResolutionSlot(4.0, HasAspectRatio: false));
        _mockUiStateStore.Setup(s => s.LoadResolution(ComfyModelId)).Returns("2.0 MP");

        SelectComfyWorkflow();

        _viewModel.Parameters.Resolution.Should().Be("2.0 MP");
    }

    [Fact]
    public void ComfyWorkflow_ExportedAt4MP_KeepsTheStandardMegapixelList()
    {
        SetupResolutionSlot(new ComfyUiResolutionSlot(4.0));

        SelectComfyWorkflow();

        _viewModel.Pickers.Resolution.Options.Should().Equal(
            "1.0 MP", "0.5 MP", "1.5 MP", "2.0 MP", "3.0 MP", "4.0 MP");
    }

    [Fact]
    public void ComfyWorkflow_ExportedAbove4MP_OffersHigherValuesAndRestoresASavedOne()
    {
        SetupResolutionSlot(new ComfyUiResolutionSlot(8.0));
        _mockUiStateStore.Setup(s => s.LoadResolution(ComfyModelId)).Returns("8.0 MP (slow)");

        SelectComfyWorkflow();

        _viewModel.Pickers.Resolution.Options.Should().EndWith(["4.0 MP", "6.0 MP (slow)", "8.0 MP (slow)"]);
        _viewModel.Parameters.Resolution.Should().Be("8.0 MP (slow)",
            "the static list could not restore the saved value, so the workflow's own list does");
        _viewModel.Pickers.Resolution.Selected.Should().Be("8.0 MP (slow)");
        _viewModel.Capabilities.Resolutions.Should().Contain("8.0 MP (slow)");
        _mockUiStateStore.Verify(s => s.PersistResolution(It.IsAny<string>(), It.IsAny<string?>()), Times.Never,
            "a restore is not a user pick");
    }

    [Fact]
    public void ComfyWorkflow_ExportedAbove4MP_KeepsAStandardCurrentValue()
    {
        SetupResolutionSlot(new ComfyUiResolutionSlot(16.0));
        _mockUiStateStore.Setup(s => s.LoadResolution(ComfyModelId)).Returns("2.0 MP");

        SelectComfyWorkflow();

        _viewModel.Parameters.Resolution.Should().Be("2.0 MP");
    }

    [Fact]
    public void Resolution_DeferredNullPush_IsIgnoredAndThePickerGetsTheValueBack()
    {
        // In-app, the WinUI ComboBox finishes its ItemsSource rebuild on a LATER dispatcher tick
        // than the options swap and pushes SelectedItem=null then, outside the swap.
        SelectIdeogramTurbo();
        _viewModel.Pickers.Resolution.Selected = "1440x2880"; // user pick
        var reannounced = 0;
        _viewModel.Pickers.Resolution.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PickerChoice.Selected)) reannounced++;
        };

        _viewModel.Pickers.Resolution.Selected = null; // the deferred platform push

        _viewModel.Parameters.Resolution.Should().Be("1440x2880", "a null push is never a user pick");
        _viewModel.Pickers.Resolution.Selected.Should().Be("1440x2880");
        reannounced.Should().Be(1, "the Picker must be told to show the value again");
        _mockUiStateStore.Verify(s => s.PersistResolution("1440x2880", It.IsAny<string?>()), Times.Once,
            "only the pick persists");
    }

    [Fact]
    public void Resolution_ComfyDeferredNullPush_IsIgnored()
    {
        // The same, for the ComfyUI megapixel family, where the 2026-06-11 livelock froze the app.
        SelectComfyWorkflow();
        _viewModel.Pickers.Resolution.Selected = "4.0 MP"; // user pick

        _viewModel.Pickers.Resolution.Selected = null; // the deferred platform push

        _viewModel.Parameters.Resolution.Should().Be("4.0 MP", "a null push is never a user pick");
        _mockUiStateStore.Verify(s => s.PersistResolution("4.0 MP", It.IsAny<string?>()), Times.Once,
            "only the pick persists");
    }

    [Fact]
    public void EditorResolutionPick_WritesThroughToGenerator_AndPersists()
    {
        // The editor hands the resolution back via ApplyToGenerator only on Apply; a
        // pick must ALSO reach the generator immediately so leaving via back navigation
        // doesn't discard it.
        SelectIdeogramTurbo();
        var editor = CreateEditor();

        editor.SelectedResolution = "1440x2880"; // deliberately NO ApplyToGenerator call

        _viewModel.Parameters.Resolution.Should().Be("1440x2880");
        _mockUiStateStore.Verify(s => s.PersistResolution("1440x2880", It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public void EditorSeeding_DoesNotWriteBackToGenerator()
    {
        // Seeding reflects the generator's state; its Auto fallback for unknown values must
        // not clobber the generator's choice just because the editor opened.
        SelectIdeogramTurbo();
        _viewModel.Pickers.Resolution.Selected = "1440x2880";
        var editor = new IdeogramStructureEditorViewModel(
            Mock.Of<IJsonPromptFileService>(),
            Mock.Of<IFileLauncher>(),
            NullLogger<IdeogramStructureEditorViewModel>.Instance,
            _viewModel);

        editor.SetIncomingResolution("999x999");

        editor.SelectedResolution.Should().Be("Auto");
        _viewModel.Parameters.Resolution.Should().Be("1440x2880");
        _mockUiStateStore.Verify(s => s.PersistResolution("1440x2880", It.IsAny<string?>()), Times.Once,
            "only the user's original pick persists");
    }

    [Fact]
    public void EditorApply_WritesJsonPromptAndResolution_DirectlyToGenerator()
    {
        // Direct hand-off, NOT a //MainPage?ideogramJson=… route: Shell re-applies string
        // query parameters on every back navigation, which would resurrect the stale JSON
        // over a freshly typed prompt whenever the user backed out of the editor.
        SelectIdeogramTurbo();
        var editor = CreateEditor();
        editor.SelectedResolution = "1440x2880";
        _viewModel.Parameters.Resolution = "Auto"; // changed behind the editor's back

        editor.ApplyToGenerator("{\"a\":1}");

        _viewModel.Parameters.Prompt.Should().Be("{\"a\":1}");
        _viewModel.Parameters.UseJsonPrompt.Should().BeTrue();
        _viewModel.Parameters.Resolution.Should().Be("1440x2880", "Apply re-adopts the editor's pick");
    }

    [Theory]
    [InlineData("{\"instruction_caption\":{\"high_level_instruction\":\"night\"}}")]
    [InlineData("{\"high_level_description\":\"one brace is missing\"")]
    [InlineData("a plain text prompt")]
    public async Task EditorApply_ReplacesAPromptItCouldNotLoad_OnlyAfterAYes(string prompt)
    {
        SelectIdeogramTurbo();
        _viewModel.Parameters.UseJsonPrompt = false;
        _viewModel.Parameters.Prompt = prompt;
        var editor = CreateEditor();
        editor.LoadFromJson(prompt);
        editor.HighLevelDescription = "A poster";
        editor.Background = "navy sky";

        editor.Confirm = (_, _, _, _) => Task.FromResult(false);
        await editor.ApplyCommand.ExecuteAsync(null);
        _viewModel.Parameters.Prompt.Should().Be(prompt, "the answer was no");
        _viewModel.Parameters.UseJsonPrompt.Should().BeFalse();

        editor.Confirm = (_, _, _, _) => Task.FromResult(true);
        await editor.ApplyCommand.ExecuteAsync(null);
        _viewModel.Parameters.Prompt.Should().Contain("A poster");
    }

    private IdeogramStructureEditorViewModel OpenEditorOnPicture(int width, int height)
    {
        const string caption = "{\"high_level_description\":\"a\",\"compositional_deconstruction\":{\"background\":\"b\",\"elements\":[]}}";
        var editor = CreateEditor();
        _viewModel.Navigation.PendingEditorPicture = new EditorPicture("a.png", width, height);
        editor.LoadFromJson(caption);
        editor.TakePendingPicture(caption);
        return editor;
    }

    [Theory]
    [InlineData("Auto")]
    [InlineData("2880x1440")]
    public void EditorCanvas_HasThePicturesShape_WhateverThePickerSays(string picked)
    {
        SelectIdeogramTurbo();
        var editor = OpenEditorOnPicture(800, 1200);
        _viewModel.Navigation.PendingEditorPicture.Should().BeNull("the hand-off is read once");

        editor.SetCanvasStageSize(900, 600);
        editor.SelectedResolution = picked;

        editor.CanvasWidthRequest.Should().BeApproximately(400, 0.001);
        editor.CanvasHeightRequest.Should().BeApproximately(600, 0.001);
        editor.CanvasNote.Should().Contain("800 × 1200");
        editor.CanvasNote.Contains("New images").Should().Be(picked != "Auto", "only a pick of another shape is worth a note");
        editor.HasUnsavedEdits.Should().BeFalse();

        editor.RemovePictureCommand.Execute(null);
        (editor.CanvasWidthRequest / editor.CanvasHeightRequest).Should()
            .BeApproximately(picked == "Auto" ? 1 : 2, 0.001, "without a picture the picker decides again");
    }

    [Fact]
    public void EditorCanvas_HasThePicturesShape_InAspectRatioMode()
    {
        SelectComfyWorkflow();
        var editor = OpenEditorOnPicture(1200, 800);

        editor.SetCanvasStageSize(900, 900);

        editor.IsAspectRatioMode.Should().BeTrue();
        editor.CanvasWidthRequest.Should().BeApproximately(900, 0.001);
        editor.CanvasHeightRequest.Should().BeApproximately(600, 0.001);
    }

    [Theory]
    [InlineData("my own prompt", 1)]
    [InlineData("", 0)]
    [InlineData("{\"high_level_description\":\"a\",\"compositional_deconstruction\":{\"background\":\"b\",\"elements\":[]}}", 0)]
    public async Task EditorApply_FromAPicture_AsksBeforeItReplacesAnotherPrompt(string prompt, int questions)
    {
        SelectIdeogramTurbo();
        _viewModel.Parameters.Prompt = prompt;
        var editor = OpenEditorOnPicture(800, 1200);
        var asked = 0;
        editor.Confirm = (_, _, _, _) => { asked++; return Task.FromResult(false); };

        await editor.ApplyCommand.ExecuteAsync(null);

        asked.Should().Be(questions);
        if (questions > 0) _viewModel.Parameters.Prompt.Should().Be(prompt);
    }

    [Fact]
    public async Task EditorApply_WithAnOpenEnrichPreview_AsksBeforeItWrites()
    {
        SelectIdeogramTurbo();
        _viewModel.Parameters.Prompt = string.Empty;
        var editor = CreateEditor();
        editor.HighLevelDescription = "A poster";
        editor.Background = "navy sky";
        editor.HasEnrichPreview = true;
        var asked = 0;

        editor.Confirm = (_, _, _, _) => { asked++; return Task.FromResult(false); };
        await editor.ApplyCommand.ExecuteAsync(null);
        _viewModel.Parameters.Prompt.Should().BeEmpty("the answer was no");
        editor.HasEnrichPreview.Should().BeTrue();

        editor.Confirm = (_, _, _, _) => { asked++; return Task.FromResult(true); };
        await editor.ApplyCommand.ExecuteAsync(null);
        _viewModel.Parameters.Prompt.Should().Contain("A poster");
        editor.HasUnsavedEdits.Should().BeFalse("closing must not ask a second time");
        asked.Should().Be(2);
    }

    [Fact]
    public void EditorApply_ArMode_LeavesGeneratorResolutionAlone()
    {
        // In AR mode SelectedResolution is an aspect-ratio combo string that isn't in the
        // generator's resolution picker — the choice must ignore it (the live
        // write-through already delivered the pick via Parameters.AspectRatio).
        SelectComfyWorkflow();
        var editor = CreateEditor();
        var resolutionBefore = _viewModel.Parameters.Resolution;

        editor.ApplyToGenerator("{\"a\":1}");

        _viewModel.Parameters.Prompt.Should().Be("{\"a\":1}");
        _viewModel.Parameters.UseJsonPrompt.Should().BeTrue();
        _viewModel.Parameters.Resolution.Should().Be(resolutionBefore);
    }

    // --- Editor AR mode (host model = ComfyUI workflow) -----------------------------------
    // On comfyui/* the output shape is the ResolutionSelector's aspect-ratio combo string,
    // not an Ideogram "WxH" resolution: the editor's picker mirrors the generator's AR
    // options and writes through to Parameters.AspectRatio.

    private IdeogramStructureEditorViewModel CreateEditor() => new(
        Mock.Of<IJsonPromptFileService>(),
        Mock.Of<IFileLauncher>(),
        NullLogger<IdeogramStructureEditorViewModel>.Instance,
        _viewModel);

    [Fact]
    public void Editor_ComfyModel_ListsGeneratorAspectRatioOptions_AndAspectRatioTitle()
    {
        SelectComfyWorkflow();

        var editor = CreateEditor();

        editor.IsAspectRatioMode.Should().BeTrue();
        editor.ResolutionPickerTitle.Should().Be("Aspect ratio");
        editor.ResolutionOptions.Should().BeEquivalentTo(_viewModel.Pickers.AspectRatio.Options);
    }

    [Fact]
    public void Editor_IdeogramModel_StaysInResolutionMode()
    {
        SelectIdeogramTurbo();

        var editor = CreateEditor();

        editor.IsAspectRatioMode.Should().BeFalse();
        editor.ResolutionPickerTitle.Should().Be("Target resolution");
        editor.ResolutionOptions.Should().Contain("1440x2880");
    }

    [Fact]
    public void Editor_ComfyModel_SeedsSelectionFromIncomingAspectRatio_WithoutWritingBack()
    {
        SelectComfyWorkflow();
        _viewModel.Parameters.AspectRatio = "3:4 (Portrait Standard)";
        var editor = CreateEditor();

        editor.SetIncomingResolution("3:4 (Portrait Standard)");

        editor.SelectedResolution.Should().Be("3:4 (Portrait Standard)");
        _viewModel.Parameters.AspectRatio.Should().Be("3:4 (Portrait Standard)");
    }

    [Fact]
    public void Editor_ComfyModel_UnknownIncomingValue_FallsBackToFirstAspectRatio()
    {
        SelectComfyWorkflow();
        var editor = CreateEditor();

        editor.SetIncomingResolution("1440x2880"); // an Ideogram resolution is foreign here

        editor.SelectedResolution.Should().Be(_viewModel.Pickers.AspectRatio.Options[0]);
    }

    [Fact]
    public void Editor_ComfyModel_AspectRatioPick_WritesThroughToGeneratorAspectRatio()
    {
        SelectComfyWorkflow();
        var editor = CreateEditor();

        editor.SelectedResolution = "9:16 (Portrait Widescreen)";

        _viewModel.Parameters.AspectRatio.Should().Be("9:16 (Portrait Widescreen)");
    }

    [Fact]
    public void Editor_ComfyModel_AspectRatioPick_NeverTouchesGeneratorResolution()
    {
        SelectComfyWorkflow();
        _viewModel.Parameters.Resolution = "2.0 MP"; // user's MP pick must survive
        var editor = CreateEditor();

        editor.SelectedResolution = "9:16 (Portrait Widescreen)";

        _viewModel.Parameters.Resolution.Should().Be("2.0 MP");
    }

    [Fact]
    public void Editor_ComfyModel_CanvasShapeFollowsAspectRatioLabel()
    {
        SelectComfyWorkflow();
        var editor = CreateEditor();

        editor.SelectedResolution = "3:4 (Portrait Standard)";

        editor.CanvasHeightRequest.Should().Be(IdeogramStructureEditorViewModel.CanvasFitBox);
        editor.CanvasWidthRequest.Should().BeApproximately(
            IdeogramStructureEditorViewModel.CanvasFitBox * 3 / 4, 0.001);
    }

    [Fact]
    public void BuildEditorRoute_ComfyModel_CarriesTheAspectRatio()
    {
        SelectComfyWorkflow();
        _viewModel.Parameters.AspectRatio = "3:4 (Portrait Standard)";

        _viewModel.Navigation.BuildEditorRoute("{}").Should().Contain(
            $"resolution={Uri.EscapeDataString("3:4 (Portrait Standard)")}");
    }

    [Fact]
    public void BuildEditorRoute_IdeogramModel_CarriesTheResolution()
    {
        SelectIdeogramTurbo();
        _viewModel.Parameters.Resolution = "1440x2880";

        _viewModel.Navigation.BuildEditorRoute("{}").Should().Contain("resolution=1440x2880");
    }

    // --- Live job progress (ComfyUI ws → job card) ------------------------------------------

    [Fact]
    public async Task ProgressReports_UpdateJobCard_AndClearWithTheOutcome()
    {
        _viewModel.Parameters.ApiToken = "valid-token";
        _viewModel.Parameters.Prompt = "a cat";
        IProgress<JobProgress>? sink = null;
        var started = new TaskCompletionSource();
        var gate = new TaskCompletionSource<JobOutcome>();
        _mockJobRunner
            .Setup(x => x.RunAsync(It.IsAny<ImageGenerationParameters>(), It.IsAny<CancellationToken>(), It.IsAny<IProgress<JobProgress>?>()))
            .Returns((ImageGenerationParameters _, CancellationToken __, IProgress<JobProgress>? prog) =>
            {
                sink = prog;
                started.TrySetResult();
                return gate.Task;
            });

        var run = _viewModel.GenerateImageCommand.ExecuteAsync(null);
        await started.Task;
        var job = _viewModel.Queue.Jobs[0];

        sink.Should().NotBeNull("the VM must hand the runner a progress sink");
        sink!.Report(new JobProgress("Rendering… 5/20", 0.25));

        // Progress<T> marshals through the ThreadPool in tests — wait for delivery.
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (job.StatusMessage != "Rendering… 5/20" && DateTime.UtcNow < deadline) await Task.Delay(10);

        job.StatusMessage.Should().Be("Rendering… 5/20");
        job.Progress.Should().Be(0.25);
        job.HasProgress.Should().BeTrue();

        gate.SetResult(new JobOutcome(JobOutcomeKind.Saved, FakeSavePath, $"Saved to {FakeSavePath}"));
        await run;

        job.HasProgress.Should().BeFalse("the bar must disappear with the final outcome");
        job.StatusMessage.Should().Contain("Saved to");
    }

    [Fact]
    public async Task ProgressReport_AfterCompletion_IsIgnored()
    {
        _viewModel.Parameters.ApiToken = "valid-token";
        _viewModel.Parameters.Prompt = "a cat";
        IProgress<JobProgress>? sink = null;
        _mockJobRunner
            .Setup(x => x.RunAsync(It.IsAny<ImageGenerationParameters>(), It.IsAny<CancellationToken>(), It.IsAny<IProgress<JobProgress>?>()))
            .Returns((ImageGenerationParameters _, CancellationToken __, IProgress<JobProgress>? prog) =>
            {
                sink = prog;
                return Task.FromResult(new JobOutcome(JobOutcomeKind.Saved, FakeSavePath, $"Saved to {FakeSavePath}"));
            });

        await _viewModel.GenerateImageCommand.ExecuteAsync(null);
        var job = _viewModel.Queue.Jobs[0];
        job.IsRunning.Should().BeFalse();

        // A straggler ws frame delivered after the outcome landed must not overwrite it.
        sink!.Report(new JobProgress("Rendering… 19/20", 0.95));
        await Task.Delay(150);

        job.StatusMessage.Should().Contain("Saved to");
        job.HasProgress.Should().BeFalse();
    }

    // --- ComfyUI baked-model display ---------------------------------------------------------
    // The workflow file IS the model choice, so the loader's model is a read-only line: name
    // from the file probe, label by loader kind. Hidden when the workflow has no literal loader.

    private const string ComfyWorkflowName = "Ideogram workflow_MR";

    private void SetupModelSlotService(ComfyUiModelSlot? slot) =>
        _mockCheckpointService
            .Setup(s => s.GetWorkflowModelSlotAsync(ComfyWorkflowName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(slot);

    [Fact]
    public async Task ComfyModel_WithBakedCheckpoint_ShowsReadOnlyModelName()
    {
        SetupModelSlotService(new ComfyUiModelSlot(ComfyUiLoaderKind.Checkpoint, "baked.safetensors"));

        SelectComfyWorkflow();
        await _viewModel.ComfyUi.RefreshBakedModelAsync(ComfyModelId);

        _viewModel.ComfyUi.SupportsCheckpoint.Should().BeTrue();
        _viewModel.ComfyUi.BakedModelName.Should().Be("baked.safetensors");
        _viewModel.ComfyUi.CheckpointLabel.Should().Be("Checkpoint");
        _viewModel.Parameters.ComfyUiModelDisplay.Should().Be("baked.safetensors",
            "the job card and metadata report which model produced the image");
    }

    [Fact]
    public async Task ComfyModel_SingleUnetWorkflow_LabelsTheModelLineDiffusionModel()
    {
        SetupModelSlotService(new ComfyUiModelSlot(ComfyUiLoaderKind.Unet, "ideogram4_fp8_scaled.safetensors"));

        SelectComfyWorkflow();
        await _viewModel.ComfyUi.RefreshBakedModelAsync(ComfyModelId);

        _viewModel.ComfyUi.SupportsCheckpoint.Should().BeTrue();
        _viewModel.ComfyUi.CheckpointLabel.Should().Be("Diffusion model");
        _viewModel.ComfyUi.BakedModelName.Should().Be("ideogram4_fp8_scaled.safetensors");
    }

    [Fact]
    public async Task ComfyModel_WithoutUnambiguousLoader_HidesTheModelLine()
    {
        // Covers no-loader, link-only, AND multi-UNET pairings — the slot probe returns null
        // for all of them.
        SetupModelSlotService(null);

        SelectComfyWorkflow();
        await _viewModel.ComfyUi.RefreshBakedModelAsync(ComfyModelId);

        _viewModel.ComfyUi.SupportsCheckpoint.Should().BeFalse();
        _viewModel.ComfyUi.BakedModelName.Should().BeEmpty();
        _viewModel.Parameters.ComfyUiModelDisplay.Should().BeEmpty();
    }

    [Fact]
    public async Task NonComfyModel_ClearsTheModelLine()
    {
        SetupModelSlotService(new ComfyUiModelSlot(ComfyUiLoaderKind.Unet, "ideogram4_fp8_scaled.safetensors"));
        SelectComfyWorkflow();
        await _viewModel.ComfyUi.RefreshBakedModelAsync(ComfyModelId);
        _viewModel.ComfyUi.CheckpointLabel.Should().Be("Diffusion model");

        SelectIdeogramTurbo();
        await _viewModel.ComfyUi.RefreshBakedModelAsync(ModelConstants.Ideogram.V4Turbo);

        _viewModel.ComfyUi.SupportsCheckpoint.Should().BeFalse();
        _viewModel.ComfyUi.CheckpointLabel.Should().Be("Checkpoint");
        _viewModel.ComfyUi.BakedModelName.Should().BeEmpty();
        _viewModel.Parameters.ComfyUiModelDisplay.Should().BeEmpty(
            "a stale model name must not linger in Clone() snapshots of other models");
    }

    // --- ComfyUI quality-preset picker (workflow's single CustomCombo node) -----------------
    // Mirrors the checkpoint picker, minus the async server fetch: the options come from the
    // workflow file itself, baked choice first (= no patch).

    private void SetupPresetService(ComfyUiQualityPresetSlot? slot) =>
        _mockCheckpointService
            .Setup(s => s.GetWorkflowQualityPresetSlotAsync(ComfyWorkflowName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(slot);

    private static ComfyUiQualityPresetSlot SamplePresetSlot() =>
        new("Default", ["Quality", "Default", "Turbo"]);

    [Fact]
    public async Task ComfyModel_WithSingleCombo_ShowsPresetPickerWithBakedChoiceFirst()
    {
        SetupPresetService(SamplePresetSlot());

        SelectComfyWorkflow();
        await _viewModel.ComfyUi.RefreshQualityPresetOptionsAsync(ComfyModelId);

        _viewModel.ComfyUi.SupportsQualityPreset.Should().BeTrue();
        // The baked choice leads and its duplicate among the options is removed.
        _viewModel.ComfyUi.QualityPresetChoice.Options.Should().Equal("Default", "Quality", "Turbo");
        _viewModel.ComfyUi.QualityPresetChoice.Selected.Should().Be("Default");
        _viewModel.Parameters.ComfyUiPreset.Should().BeEmpty("the baked selection means no patch");
        _viewModel.Parameters.ComfyUiPresetDisplay.Should().Be("Default",
            "the display field records the resolved preset even for the baked default");
    }

    [Fact]
    public async Task ComfyModel_WithoutSingleCombo_HidesPresetPicker()
    {
        // Covers no-combo, multi-combo, and link-driven choice — the probe returns null for
        // all of them.
        SetupPresetService(null);

        SelectComfyWorkflow();
        await _viewModel.ComfyUi.RefreshQualityPresetOptionsAsync(ComfyModelId);

        _viewModel.ComfyUi.SupportsQualityPreset.Should().BeFalse();
        _viewModel.ComfyUi.QualityPresetChoice.Options.Should().BeEmpty();
        _viewModel.Parameters.ComfyUiPreset.Should().BeEmpty();
    }

    [Fact]
    public async Task ExplicitPresetPick_WritesParametersAndPersists_BakedPickWritesEmpty()
    {
        SetupPresetService(SamplePresetSlot());
        SelectComfyWorkflow();
        await _viewModel.ComfyUi.RefreshQualityPresetOptionsAsync(ComfyModelId);

        _viewModel.ComfyUi.QualityPresetChoice.Selected = "Turbo";

        _viewModel.Parameters.ComfyUiPreset.Should().Be("Turbo");
        _viewModel.Parameters.ComfyUiPresetDisplay.Should().Be("Turbo");
        _mockUiStateStore.Verify(s => s.PersistComfyUiPreset("Turbo", ComfyWorkflowName), Times.Once);

        _viewModel.ComfyUi.QualityPresetChoice.Selected = "Default";

        _viewModel.Parameters.ComfyUiPreset.Should().BeEmpty("re-picking the baked choice means no patch again");
        _viewModel.Parameters.ComfyUiPresetDisplay.Should().Be("Default",
            "but the display field still records it, so the metadata/card report the baked default");
    }

    [Fact]
    public async Task PresetRestore_SameLabelThatIsNowTheBakedChoice_ClearsThePatch()
    {
        // The label shown does not change, but on the second workflow it is the baked choice,
        // so it means "no patch". A restore must apply that even though Selected stays "Turbo".
        _mockUiStateStore.Setup(s => s.LoadComfyUiPreset(ComfyWorkflowName)).Returns("Turbo");
        SetupPresetService(SamplePresetSlot());
        SelectComfyWorkflow();
        await _viewModel.ComfyUi.RefreshQualityPresetOptionsAsync(ComfyModelId);
        _viewModel.Parameters.ComfyUiPreset.Should().Be("Turbo");

        SetupPresetService(new ComfyUiQualityPresetSlot("Turbo", ["Turbo", "Quality"]));
        await _viewModel.ComfyUi.RefreshQualityPresetOptionsAsync(ComfyModelId);

        _viewModel.ComfyUi.QualityPresetChoice.Selected.Should().Be("Turbo");
        _viewModel.Parameters.ComfyUiPreset.Should().BeEmpty("the baked choice means no patch");
        _mockUiStateStore.Verify(s => s.PersistComfyUiPreset(It.IsAny<string>(), It.IsAny<string>()), Times.Never,
            "a restore is not a pick");
    }

    [Fact]
    public async Task SavedPreset_RestoredWhenStillOffered_ElseBakedChoice()
    {
        SetupPresetService(SamplePresetSlot());
        _mockUiStateStore.Setup(s => s.LoadComfyUiPreset(ComfyWorkflowName)).Returns("Turbo");

        SelectComfyWorkflow();
        await _viewModel.ComfyUi.RefreshQualityPresetOptionsAsync(ComfyModelId);

        _viewModel.ComfyUi.QualityPresetChoice.Selected.Should().Be("Turbo");
        _viewModel.Parameters.ComfyUiPreset.Should().Be("Turbo");
        // The restore is programmatic, not a user pick — it must not re-persist.
        _mockUiStateStore.Verify(s => s.PersistComfyUiPreset(It.IsAny<string>(), It.IsAny<string>()), Times.Never);

        // A saved label the workflow no longer offers must never be invented into the selection.
        _mockUiStateStore.Setup(s => s.LoadComfyUiPreset(ComfyWorkflowName)).Returns("Vanished");
        await _viewModel.ComfyUi.RefreshQualityPresetOptionsAsync(ComfyModelId);

        _viewModel.ComfyUi.QualityPresetChoice.Selected.Should().Be("Default");
        _viewModel.Parameters.ComfyUiPreset.Should().BeEmpty();
    }

    [Fact]
    public async Task NonComfyModel_ClearsPresetState()
    {
        SetupPresetService(SamplePresetSlot());
        SelectComfyWorkflow();
        await _viewModel.ComfyUi.RefreshQualityPresetOptionsAsync(ComfyModelId);
        _viewModel.ComfyUi.QualityPresetChoice.Selected = "Turbo";

        SelectIdeogramTurbo();
        await _viewModel.ComfyUi.RefreshQualityPresetOptionsAsync(ModelConstants.Ideogram.V4Turbo);

        _viewModel.ComfyUi.SupportsQualityPreset.Should().BeFalse();
        _viewModel.ComfyUi.QualityPresetChoice.Options.Should().BeEmpty();
        _viewModel.Parameters.ComfyUiPreset.Should().BeEmpty(
            "a stale preset must not linger in Clone() snapshots of other models");
        _viewModel.Parameters.ComfyUiPresetDisplay.Should().BeEmpty(
            "the display field is cleared too, so other models' cards don't show a stale preset");
    }

    [Fact]
    public async Task PresetNullSelectionPush_IsIgnored()
    {
        SetupPresetService(SamplePresetSlot());
        SelectComfyWorkflow();
        await _viewModel.ComfyUi.RefreshQualityPresetOptionsAsync(ComfyModelId);
        _viewModel.ComfyUi.QualityPresetChoice.Selected = "Turbo";

        // The WinUI ComboBox pushes SelectedItem=null on ItemsSource swaps.
        _viewModel.ComfyUi.QualityPresetChoice.Selected = null;

        _viewModel.Parameters.ComfyUiPreset.Should().Be("Turbo",
            "a platform null push is a binding artifact, never a user pick");
        _mockUiStateStore.Verify(s => s.PersistComfyUiPreset("Turbo", ComfyWorkflowName), Times.Once,
            "only the explicit pick persists");
    }

    // --- Krea-2 LoRA picker (host /models/loras catalog) -----------------------------------

    private void SetupKrea2Loras(params string[] names)
    {
        _mockCheckpointService
            .Setup(s => s.GetWorkflowIsKrea2Async(ComfyWorkflowName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _mockLoraService
            .Setup(s => s.GetLoraNamesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(names);
    }

    [Fact]
    public async Task Krea2Workflow_CanSwitchBetweenExplicitLoraAndNoLora()
    {
        SetupKrea2Loras(@"Krea2\portrait.safetensors", "style.safetensors");
        SelectComfyWorkflow();

        await _viewModel.ComfyUi.RefreshKrea2LoraOptionsAsync(ComfyModelId);

        _viewModel.ComfyUi.SupportsKrea2Lora.Should().BeTrue();
        _viewModel.ComfyUi.Krea2LoraChoice.Options.Should().Equal(
            ComfyUiWorkflowCoordinator.NoKrea2LoraOption,
            @"Krea2\portrait.safetensors", "style.safetensors");
        _viewModel.ComfyUi.Krea2LoraChoice.Selected.Should().Be(ComfyUiWorkflowCoordinator.NoKrea2LoraOption);
        _viewModel.Parameters.ComfyUiLora.Should().BeEmpty();

        _viewModel.ComfyUi.Krea2LoraChoice.Selected = @"Krea2\portrait.safetensors";

        _viewModel.ComfyUi.IsKrea2LoraSelected.Should().BeTrue();
        _viewModel.Parameters.ComfyUiLora.Should().Be(@"Krea2\portrait.safetensors");
        _viewModel.Parameters.ComfyUiLoraDisplay.Should().Be(@"Krea2\portrait.safetensors");
        _mockUiStateStore.Verify(s => s.PersistComfyUiLora(
            @"Krea2\portrait.safetensors", ComfyWorkflowName), Times.Once);

        _viewModel.ComfyUi.Krea2LoraChoice.Selected = ComfyUiWorkflowCoordinator.NoKrea2LoraOption;

        _viewModel.ComfyUi.IsKrea2LoraSelected.Should().BeFalse();
        _viewModel.Parameters.ComfyUiLora.Should().BeEmpty();
        _viewModel.Parameters.ComfyUiLoraDisplay.Should().BeEmpty();
        _mockUiStateStore.Verify(s => s.PersistComfyUiLora(
            ComfyUiWorkflowCoordinator.NoKrea2LoraOption, ComfyWorkflowName), Times.Once);
    }

    [Fact]
    public async Task Krea2Workflow_RestoresSavedLoraOnlyWhenHostStillOffersIt()
    {
        SetupKrea2Loras("saved.safetensors", "other.safetensors");
        _mockUiStateStore.Setup(s => s.LoadComfyUiLora(ComfyWorkflowName))
            .Returns("saved.safetensors");
        SelectComfyWorkflow();

        await _viewModel.ComfyUi.RefreshKrea2LoraOptionsAsync(ComfyModelId);

        _viewModel.ComfyUi.Krea2LoraChoice.Selected.Should().Be("saved.safetensors");
        _viewModel.Parameters.ComfyUiLora.Should().Be("saved.safetensors");
        _mockUiStateStore.Verify(
            s => s.PersistComfyUiLora(It.IsAny<string>(), It.IsAny<string>()), Times.Never);

        _mockUiStateStore.Setup(s => s.LoadComfyUiLora(ComfyWorkflowName))
            .Returns("removed.safetensors");
        _viewModel.ComfyUi.Krea2LoraChoice.Selected = ComfyUiWorkflowCoordinator.NoKrea2LoraOption;
        await _viewModel.ComfyUi.RefreshKrea2LoraOptionsAsync(ComfyModelId);
        _viewModel.ComfyUi.Krea2LoraChoice.Selected.Should().Be(ComfyUiWorkflowCoordinator.NoKrea2LoraOption);
        _viewModel.Parameters.ComfyUiLora.Should().BeEmpty();
    }

    [Fact]
    public async Task Krea2Workflow_MapsLegacyNonePreferenceToNoLora()
    {
        SetupKrea2Loras("style.safetensors");
        _mockUiStateStore.Setup(s => s.LoadComfyUiLora(ComfyWorkflowName))
            .Returns("None");
        SelectComfyWorkflow();

        await _viewModel.ComfyUi.RefreshKrea2LoraOptionsAsync(ComfyModelId);

        _viewModel.ComfyUi.Krea2LoraChoice.Selected.Should().Be(ComfyUiWorkflowCoordinator.NoKrea2LoraOption);
        _viewModel.Parameters.ComfyUiLora.Should().BeEmpty();
    }

    [Fact]
    public async Task NonKreaWorkflow_HidesLoraStateAndDoesNotCallHost()
    {
        _mockCheckpointService
            .Setup(s => s.GetWorkflowIsKrea2Async(ComfyWorkflowName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        SelectComfyWorkflow();

        await _viewModel.ComfyUi.RefreshKrea2LoraOptionsAsync(ComfyModelId);

        _viewModel.ComfyUi.SupportsKrea2Lora.Should().BeFalse();
        _viewModel.ComfyUi.Krea2LoraChoice.Options.Should().BeEmpty();
        _mockLoraService.Verify(s => s.GetLoraNamesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    // --- ComfyUI upscale factor -------------------------------------------------------------
    // The factor patches the UltimateSDUpscale of the selected workflow when it owns one, and
    // otherwise the chain target's ("Upscale-Sample"). It must only reach Parameters — and with
    // it the "UpscaleBy" metadata line — when it will really be applied, so no render claims
    // "UpscaleBy: 1.5" without having upscaled.

    private const string UpscaleWorkflowName = "Upscale-Sample";

    // A designated upscale workflow exists, with its own baked factor.
    private void SetupUpscaleChain(double bakedFactor = 2.0)
    {
        _mockCheckpointService
            .Setup(s => s.FindUpscaleWorkflowNameAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(UpscaleWorkflowName);
        _mockCheckpointService
            .Setup(s => s.GetWorkflowUpscaleFactorAsync(UpscaleWorkflowName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(bakedFactor);
    }

    // The selected workflow carries its own UltimateSDUpscale (standalone upscaling).
    private void SetupOwnUpscaleSlot(double bakedFactor)
        => _mockCheckpointService
            .Setup(s => s.GetWorkflowUpscaleFactorAsync(ComfyWorkflowName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(bakedFactor);

    [Fact]
    public async Task ChainTargetFactor_WithChainOff_KeepsOutOfTheParameters()
    {
        SetupUpscaleChain();
        _mockUiStateStore.Setup(s => s.LoadComfyUiUpscaleFactor(UpscaleWorkflowName)).Returns("1.5");
        SelectComfyWorkflow();

        await _viewModel.ComfyUi.RefreshUpscaleOptionAsync(ComfyModelId);

        _viewModel.Parameters.UpscaleAfterRender.Should().BeFalse();
        _viewModel.ComfyUi.UpscaleFactorChoice.Selected.Should().Be("1.5×", "the saved pick is still restored");
        _viewModel.Parameters.ComfyUiUpscaleFactor.Should().BeNull(
            "this render upscales nothing, so its metadata must not claim UpscaleBy: 1.5");
        _viewModel.ComfyUi.IsUpscaleFactorVisible.Should().BeFalse(
            "an editable factor with no workflow to patch is a dead control");
        _mockUiStateStore.Verify(
            s => s.PersistComfyUiUpscaleFactor(It.IsAny<string>(), It.IsAny<string>()), Times.Never,
            "restoring is not a user pick");
    }

    [Fact]
    public async Task ChainTargetFactor_ArmsAndDisarmsWithTheUpscaleAfterRenderCheckbox()
    {
        SetupUpscaleChain();
        _mockUiStateStore.Setup(s => s.LoadComfyUiUpscaleFactor(UpscaleWorkflowName)).Returns("1.5");
        SelectComfyWorkflow();
        await _viewModel.ComfyUi.RefreshUpscaleOptionAsync(ComfyModelId);

        _viewModel.Parameters.UpscaleAfterRender = true;
        _viewModel.Parameters.ComfyUiUpscaleFactor.Should().Be(1.5,
            "the chained upscale pass is what gets patched, so the factor is now in force");
        _viewModel.ComfyUi.IsUpscaleFactorVisible.Should().BeTrue();

        _viewModel.Parameters.UpscaleAfterRender = false;
        _viewModel.Parameters.ComfyUiUpscaleFactor.Should().BeNull();
        _viewModel.ComfyUi.UpscaleFactorChoice.Selected.Should().Be("1.5×",
            "unchecking disarms the factor but must not forget the user's pick");
    }

    [Fact]
    public async Task FactorPickedWhileChainIsOff_AppliesOnceTheChainIsOn()
    {
        SetupUpscaleChain();
        SelectComfyWorkflow();
        await _viewModel.ComfyUi.RefreshUpscaleOptionAsync(ComfyModelId);

        _viewModel.ComfyUi.UpscaleFactorChoice.Selected = "3×";
        _viewModel.Parameters.ComfyUiUpscaleFactor.Should().BeNull();
        _mockUiStateStore.Verify(s => s.PersistComfyUiUpscaleFactor("3", UpscaleWorkflowName), Times.Once,
            "an explicit pick persists even while it is inert");

        _viewModel.Parameters.UpscaleAfterRender = true;
        _viewModel.Parameters.ComfyUiUpscaleFactor.Should().Be(3.0);
    }

    [Fact]
    public async Task ChainTargetFactor_AtTheBakedDefault_WritesNoOverride()
    {
        SetupUpscaleChain(bakedFactor: 2.0);
        _mockUiStateStore.Setup(s => s.LoadComfyUiUpscaleFactor(UpscaleWorkflowName)).Returns("3");
        SelectComfyWorkflow();
        await _viewModel.ComfyUi.RefreshUpscaleOptionAsync(ComfyModelId);
        _viewModel.Parameters.UpscaleAfterRender = true;

        _viewModel.ComfyUi.UpscaleFactorChoice.Selected = "2×";

        _viewModel.Parameters.ComfyUiUpscaleFactor.Should().BeNull(
            "the baked value means no patch — same sentinel convention as the preset picker");
    }

    [Fact]
    public async Task OwnWorkflowFactor_AppliesWithoutAnyChain()
    {
        SetupUpscaleChain();          // a chain exists…
        SetupOwnUpscaleSlot(2.0);     // …but the selected workflow owns the upscale slot
        _mockUiStateStore.Setup(s => s.LoadComfyUiUpscaleFactor(ComfyWorkflowName)).Returns("1.5");
        SelectComfyWorkflow();

        await _viewModel.ComfyUi.RefreshUpscaleOptionAsync(ComfyModelId);

        _viewModel.Parameters.UpscaleAfterRender.Should().BeFalse();
        _viewModel.Parameters.ComfyUiUpscaleFactor.Should().Be(1.5,
            "the render itself is what gets patched, so no chain has to be running");
        _viewModel.ComfyUi.IsUpscaleFactorVisible.Should().BeTrue();
    }

    [Fact]
    public async Task OwnWorkflowFactor_AtTheBakedDefault_WritesNoOverride()
    {
        SetupUpscaleChain();
        SetupOwnUpscaleSlot(2.0);
        SelectComfyWorkflow();

        await _viewModel.ComfyUi.RefreshUpscaleOptionAsync(ComfyModelId);

        _viewModel.ComfyUi.UpscaleFactorChoice.Selected.Should().Be("2×");
        _viewModel.Parameters.ComfyUiUpscaleFactor.Should().BeNull();
    }

    [Fact]
    public async Task RefreshUpscaleOption_OffComfyUi_ClearsTheFactorAndItsIntent()
    {
        SetupOwnUpscaleSlot(2.0);
        _mockUiStateStore.Setup(s => s.LoadComfyUiUpscaleFactor(ComfyWorkflowName)).Returns("1.5");
        SelectComfyWorkflow();
        await _viewModel.ComfyUi.RefreshUpscaleOptionAsync(ComfyModelId);
        _viewModel.Parameters.ComfyUiUpscaleFactor.Should().Be(1.5);

        await _viewModel.ComfyUi.RefreshUpscaleOptionAsync(ModelConstants.Flux.Pro11);

        _viewModel.Parameters.ComfyUiUpscaleFactor.Should().BeNull(
            "a stale factor must not ride into another model's Clone() snapshot");
        _viewModel.ComfyUi.SupportsUpscaleFactor.Should().BeFalse();
        _viewModel.ComfyUi.IsUpscaleFactorVisible.Should().BeFalse();
        _viewModel.ComfyUi.UpscaleFactorChoice.Selected.Should().BeNull();

        // Back to the workflow: the persisted pick is restored, not lost with the intent.
        await _viewModel.ComfyUi.RefreshUpscaleOptionAsync(ComfyModelId);
        _viewModel.Parameters.ComfyUiUpscaleFactor.Should().Be(1.5);
    }

    // --- CivitAI posting ---

    [Fact]
    public async Task Generate_WithPostToCivitaiChecked_PostsAfterSave()
    {
        _viewModel.Parameters.ApiToken = "valid-token";
        _viewModel.Parameters.Prompt = "test prompt";
        _viewModel.Parameters.PostToCivitai = true;
        _mockJobRunner
            .Setup(x => x.RunAsync(It.IsAny<ImageGenerationParameters>(), It.IsAny<CancellationToken>(), It.IsAny<IProgress<JobProgress>?>()))
            .ReturnsAsync(new JobOutcome(JobOutcomeKind.Saved, FakeSavePath, $"Saved to {FakeSavePath}"));
        var posted = new TaskCompletionSource();
        _mockCivitaiPostingService
            .Setup(s => s.PostImageAsync(FakeSavePath, It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, object>?>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CivitaiPostResult(true, 1, "https://civitai.com/posts/1", "Posted to CivitAI (draft)."))
            .Callback(() => posted.TrySetResult());

        await _viewModel.GenerateImageCommand.ExecuteAsync(null);
        // The posting hook is fire-and-forget by design; wait for the service call to land.
        await posted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        _viewModel.Queue.Jobs[0].Parameters.PostToCivitai.Should().BeTrue("the checkbox must survive the Clone() snapshot");
        _mockCivitaiPostingService.Verify(
            s => s.PostImageAsync(FakeSavePath, It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, object>?>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task Generate_WithPostToCivitaiUnchecked_NeverCallsThePostingService()
    {
        _viewModel.Parameters.ApiToken = "valid-token";
        _viewModel.Parameters.Prompt = "test prompt";
        _mockJobRunner
            .Setup(x => x.RunAsync(It.IsAny<ImageGenerationParameters>(), It.IsAny<CancellationToken>(), It.IsAny<IProgress<JobProgress>?>()))
            .ReturnsAsync(new JobOutcome(JobOutcomeKind.Saved, FakeSavePath, $"Saved to {FakeSavePath}"));

        await _viewModel.GenerateImageCommand.ExecuteAsync(null);

        _mockCivitaiPostingService.Verify(
            s => s.PostImageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, object>?>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task PostJobToCivitai_Success_SetsStatusAndUrlOnTheJob()
    {
        var job = new GenerationJob(new ImageGenerationParameters { Prompt = "p", CivitaiIncludeMeta = true });
        _mockCivitaiPostingService
            .Setup(s => s.PostImageAsync(FakeSavePath, It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, object>?>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CivitaiPostResult(true, 42, "https://civitai.com/posts/42", "Posted to CivitAI (draft)."));

        await _viewModel.Queue.PostJobToCivitaiAsync(job, FakeSavePath);

        job.CivitaiStatusMessage.Should().Be("Posted to CivitAI (draft).");
        job.CivitaiPostUrl.Should().Be("https://civitai.com/posts/42");
        // CivitaiIncludeMeta=true must translate into a non-null meta dictionary.
        _mockCivitaiPostingService.Verify(
            s => s.PostImageAsync(FakeSavePath, It.IsAny<string>(), It.Is<IReadOnlyDictionary<string, object>?>(m => m != null && (string)m["prompt"] == "p"), It.IsAny<int?>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PostJobToCivitai_StatesTheAspectRatioOnlyWhenItWasApplied(bool applied)
    {
        var job = new GenerationJob(new ImageGenerationParameters
        {
            Model = ComfyModelId, Prompt = "p", CivitaiIncludeMeta = true,
            AspectRatio = "1:1 (Square)", AspectRatioApplied = applied
        });
        IReadOnlyDictionary<string, object>? sent = null;
        _mockCivitaiPostingService
            .Setup(s => s.PostImageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, object>?>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string _, IReadOnlyDictionary<string, object>? meta, int? _, CancellationToken _) => sent = meta)
            .ReturnsAsync(new CivitaiPostResult(true, 1, "u", "ok"));

        await _viewModel.Queue.PostJobToCivitaiAsync(job, FakeSavePath);

        sent!.ContainsKey("Aspect ratio").Should().Be(applied);
    }

    [Fact]
    public async Task PostJobToCivitai_MetaUnchecked_PassesNullMeta()
    {
        var job = new GenerationJob(new ImageGenerationParameters { Prompt = "p", CivitaiIncludeMeta = false });
        _mockCivitaiPostingService
            .Setup(s => s.PostImageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, object>?>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CivitaiPostResult(true, 1, "u", "ok"));

        await _viewModel.Queue.PostJobToCivitaiAsync(job, FakeSavePath);

        _mockCivitaiPostingService.Verify(
            s => s.PostImageAsync(FakeSavePath, It.IsAny<string>(), null, It.IsAny<int?>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task PostJobToCivitai_Failure_LeavesJobStatusUntouched()
    {
        var job = new GenerationJob(new ImageGenerationParameters { Prompt = "p" })
        {
            StatusKind = StatusKind.Success,
            StatusMessage = "Saved.",
        };
        _mockCivitaiPostingService
            .Setup(s => s.PostImageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, object>?>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CivitaiPostResult(false, null, null, "HTTP 500"));

        await _viewModel.Queue.PostJobToCivitaiAsync(job, FakeSavePath);

        job.CivitaiStatusMessage.Should().Be("CivitAI post failed: HTTP 500");
        job.CivitaiPostUrl.Should().BeNull();
        job.StatusKind.Should().Be(StatusKind.Success, "a failed CivitAI post must never demote a saved image");
        job.StatusMessage.Should().Be("Saved.");
    }

    [Fact]
    public async Task PostJobToCivitai_ServiceThrows_IsSwallowedIntoTheStatusLine()
    {
        var job = new GenerationJob(new ImageGenerationParameters { Prompt = "p" });
        _mockCivitaiPostingService
            .Setup(s => s.PostImageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, object>?>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("boom"));

        var act = () => _viewModel.Queue.PostJobToCivitaiAsync(job, FakeSavePath);

        await act.Should().NotThrowAsync("a fire-and-forget continuation must never take the app down");
        job.CivitaiStatusMessage.Should().Contain("boom");
    }

    [Fact]
    public async Task PostJobToCivitai_ModelRefSet_PassesParsedVersionId()
    {
        var job = new GenerationJob(new ImageGenerationParameters
        {
            Prompt = "p",
            CivitaiModelRef = "https://civitai.com/posts/create?modelId=2676710&modelVersionId=3005491&returnUrl=x",
        });
        _mockCivitaiPostingService
            .Setup(s => s.PostImageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, object>?>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CivitaiPostResult(true, 1, "u", "Posted to CivitAI (draft)."));

        await _viewModel.Queue.PostJobToCivitaiAsync(job, FakeSavePath);

        _mockCivitaiPostingService.Verify(
            s => s.PostImageAsync(FakeSavePath, It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, object>?>(), 3005491, It.IsAny<CancellationToken>()),
            Times.Once);
        job.CivitaiStatusMessage.Should().Be("Posted to CivitAI (draft).");
    }

    [Fact]
    public async Task PostJobToCivitai_UnrecognizableModelRef_PostsWithoutLinkAndSaysSo()
    {
        var job = new GenerationJob(new ImageGenerationParameters { Prompt = "p", CivitaiModelRef = "typo!!" });
        _mockCivitaiPostingService
            .Setup(s => s.PostImageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, object>?>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CivitaiPostResult(true, 1, "u", "Posted to CivitAI (draft)."));

        await _viewModel.Queue.PostJobToCivitaiAsync(job, FakeSavePath);

        _mockCivitaiPostingService.Verify(
            s => s.PostImageAsync(FakeSavePath, It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, object>?>(), null, It.IsAny<CancellationToken>()),
            Times.Once);
        job.CivitaiStatusMessage.Should().Contain("Model reference not recognized");
    }

    [Fact]
    public void CivitaiModelRef_Changed_PersistsViaUiStateStore()
    {
        _viewModel.Parameters.CivitaiModelRef = "3005491";

        _mockUiStateStore.Verify(s => s.PersistCivitaiModelRef("3005491"), Times.Once);
    }

    [Fact]
    public void LoadSavedUiState_RestoresCivitaiModelRef()
    {
        _mockUiStateStore.Setup(s => s.LoadCivitaiModelRef()).Returns("3005491");

        _viewModel.LoadSavedUiState();

        _viewModel.Parameters.CivitaiModelRef.Should().Be("3005491");
    }

    [Fact]
    public async Task TestCivitaiConnection_WritesResultMessageToStatus()
    {
        _mockCivitaiPostingService
            .Setup(s => s.TestConnectionAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CivitaiConnectionResult(true, "Connected as Silmas."));

        await _viewModel.Tokens.TestCivitaiConnectionCommand.ExecuteAsync(null);

        _viewModel.Tokens.CivitaiConnectionStatus.Should().Be("Connected as Silmas.");
    }

    // ---- Remix from an image ----------------------------------------------------------------

    private void StubRecipe(string path, params (string Key, string Value)[] lines)
    {
        var dict = lines.ToDictionary(l => l.Key, l => l.Value, StringComparer.Ordinal);
        _mockGalleryService
            .Setup(s => s.ReadMetadataAsync(path, It.IsAny<CancellationToken>()))
            .ReturnsAsync(dict);
    }

    [Fact]
    public async Task RemixFromImage_FluxProRecipe_RestoresModelPromptSeedAndDisablesRandomize()
    {
        const string path = @"C:\fake\flux.png";
        StubRecipe(path,
            ("Prompt", "a remix prompt"),
            ("ModelName", ModelConstants.Flux.Pro11),
            ("Seed", "987654321"),
            ("AspectRatio", "3:2"),
            ("Format", "Jpg"),
            ("Quality", "80"),
            ("Upsampling", "True"));

        await _viewModel.RemixFromImageAsync(path);

        _viewModel.Parameters.Model.Should().Be(ModelConstants.Flux.Pro11);
        _viewModel.Parameters.Prompt.Should().Be("a remix prompt");
        _viewModel.Parameters.Seed.Should().Be(987654321);
        // Without this the seed would be re-rolled at generate time, defeating reproducibility.
        _viewModel.Parameters.RandomizeSeed.Should().BeFalse();
        _viewModel.Parameters.AspectRatio.Should().Be("3:2");
        _viewModel.Parameters.OutputFormat.Should().Be(ImageOutputFormat.Jpg);
        _viewModel.Parameters.OutputQuality.Should().Be(80);
        _viewModel.Parameters.PromptUpsampling.Should().BeTrue();
        _viewModel.StatusKind.Should().Be(StatusKind.Success);
    }

    [Fact]
    public async Task RemixFromImage_UnknownModel_LoadsPromptAndSeedOnly_WithWarning()
    {
        const string path = @"C:\fake\unknown.png";
        var originalModel = _viewModel.Parameters.Model;
        StubRecipe(path,
            ("Prompt", "orphan prompt"),
            ("ModelName", "vendor/deleted-model"),
            ("Seed", "42"));

        await _viewModel.RemixFromImageAsync(path);

        _viewModel.Parameters.Prompt.Should().Be("orphan prompt");
        _viewModel.Parameters.Seed.Should().Be(42);
        _viewModel.Parameters.RandomizeSeed.Should().BeFalse();
        _viewModel.Parameters.Model.Should().Be(originalModel);
        _viewModel.StatusKind.Should().Be(StatusKind.Warning);
    }

    [Fact]
    public async Task RemixFromImage_NoMetadata_SetsWarningAndChangesNothing()
    {
        const string path = @"C:\fake\nometa.png";
        var prompt = _viewModel.Parameters.Prompt;
        var model = _viewModel.Parameters.Model;
        _mockGalleryService
            .Setup(s => s.ReadMetadataAsync(path, It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyDictionary<string, string>?)null);

        await _viewModel.RemixFromImageAsync(path);

        _viewModel.Parameters.Prompt.Should().Be(prompt);
        _viewModel.Parameters.Model.Should().Be(model);
        _viewModel.StatusKind.Should().Be(StatusKind.Warning);
    }

    [Fact]
    public async Task RemixFromImage_IdeogramRecipe_AppliesResolutionAndJsonPromptWithoutPersisting()
    {
        const string path = @"C:\fake\ideogram.png";
        StubRecipe(path,
            ("Prompt", "{\"x\":1}"),
            ("ModelName", ModelConstants.Ideogram.V4Balanced),
            ("Resolution", "2048x2048"),
            ("JsonPrompt", "True"),
            ("CopyrightDetection", "True"));

        await _viewModel.RemixFromImageAsync(path);

        _viewModel.Parameters.Model.Should().Be(ModelConstants.Ideogram.V4Balanced);
        _viewModel.Parameters.Resolution.Should().Be("2048x2048");
        _viewModel.Parameters.UseJsonPrompt.Should().BeTrue();
        _viewModel.Parameters.EnableCopyrightDetection.Should().BeTrue();
        // A programmatic restore must never overwrite the user's persisted preferences.
        _mockUiStateStore.Verify(s => s.PersistResolution(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        _mockUiStateStore.Verify(s => s.PersistUseJsonPrompt(It.IsAny<bool>()), Times.Never);
    }

    [Fact]
    public async Task RemixFromImage_AspectRatioNotOfferedByModel_IsIgnored()
    {
        // gpt-image-1.5 only offers 1:1 / 3:2 / 2:3 — a saved "21:9" must not slip through.
        const string path = @"C:\fake\gpt.png";
        StubRecipe(path,
            ("Prompt", "p"),
            ("ModelName", ModelConstants.OpenAI.GptImage15OnReplicate),
            ("AspectRatio", "21:9"));

        await _viewModel.RemixFromImageAsync(path);

        _viewModel.Capabilities.AspectRatios.Should().Contain(_viewModel.Parameters.AspectRatio);
        _viewModel.Parameters.AspectRatio.Should().NotBe("21:9");
    }

    [Fact]
    public async Task RemixFromImage_ThenGenerate_PreservesTheRemixedSeed()
    {
        const string path = @"C:\fake\seed.png";
        StubRecipe(path,
            ("Prompt", "seed test"),
            ("ModelName", ModelConstants.Flux.Pro11),
            ("Seed", "123456"));

        await _viewModel.RemixFromImageAsync(path);
        _viewModel.Parameters.ApiToken = "valid-token";

        ImageGenerationParameters? captured = null;
        _mockJobRunner
            .Setup(x => x.RunAsync(It.IsAny<ImageGenerationParameters>(), It.IsAny<CancellationToken>(), It.IsAny<IProgress<JobProgress>?>()))
            .Callback<ImageGenerationParameters, CancellationToken, IProgress<JobProgress>?>((p, _, _) => captured = p)
            .ReturnsAsync(new JobOutcome(JobOutcomeKind.Saved, FakeSavePath, "ok"));

        await _viewModel.GenerateImageCommand.ExecuteAsync(null);

        captured.Should().NotBeNull();
        captured!.Seed.Should().Be(123456);
    }

    // ---- Clear finished jobs ----------------------------------------------------------------

    private static GenerationJob Job(bool isRunning, StatusKind kind, string? resultPath = null) =>
        new(new ImageGenerationParameters()) { IsRunning = isRunning, StatusKind = kind, ResultPath = resultPath };

    [Fact]
    public void ClearFinishedJobs_RemovesTerminalJobs_KeepsRunningAndQueued()
    {
        var running = Job(isRunning: true, StatusKind.Info);
        var queued = Job(isRunning: false, StatusKind.Info);   // batch "Queued (i/n)" shape
        var saved = Job(isRunning: false, StatusKind.Success, resultPath: "x.png");
        var failed = Job(isRunning: false, StatusKind.Error);
        var canceled = Job(isRunning: false, StatusKind.Canceled);
        foreach (var j in new[] { running, queued, saved, failed, canceled }) _viewModel.Queue.Jobs.Add(j);

        _viewModel.Queue.ClearFinishedJobsCommand.Execute(null);

        _viewModel.Queue.Jobs.Should().HaveCount(2);
        _viewModel.Queue.Jobs.Should().Contain(running).And.Contain(queued);
        _viewModel.Queue.Jobs.Should().NotContain(saved).And.NotContain(failed).And.NotContain(canceled);
    }

    [Fact]
    public async Task ClearFinishedJobs_ResetsLatestCompletedJobAndEmptiesQueue()
    {
        _viewModel.Parameters.ApiToken = "valid-token";
        _viewModel.Parameters.Prompt = "p";
        _mockJobRunner
            .Setup(x => x.RunAsync(It.IsAny<ImageGenerationParameters>(), It.IsAny<CancellationToken>(), It.IsAny<IProgress<JobProgress>?>()))
            .ReturnsAsync(new JobOutcome(JobOutcomeKind.Saved, FakeSavePath, "ok"));
        await _viewModel.GenerateImageCommand.ExecuteAsync(null);
        _viewModel.Queue.LatestCompletedJob.Should().NotBeNull();

        _viewModel.Queue.ClearFinishedJobsCommand.Execute(null);

        _viewModel.Queue.Jobs.Should().BeEmpty();
        _viewModel.Queue.LatestCompletedJob.Should().BeNull("clearing finished jobs removes the featured card");
        _viewModel.Queue.HasJobs.Should().BeFalse();
    }

    [Fact]
    public void HasFinishedJobs_GatesTheClearCommand()
    {
        _viewModel.Queue.ClearFinishedJobsCommand.CanExecute(null).Should().BeFalse("empty queue");

        _viewModel.Queue.Jobs.Add(Job(isRunning: true, StatusKind.Info));
        _viewModel.Queue.Jobs.Add(Job(isRunning: false, StatusKind.Info));   // queued
        _viewModel.Queue.HasFinishedJobs.Should().BeFalse();
        _viewModel.Queue.ClearFinishedJobsCommand.CanExecute(null).Should().BeFalse();

        _viewModel.Queue.Jobs.Add(Job(isRunning: false, StatusKind.Success, resultPath: "x.png"));
        _viewModel.Queue.HasFinishedJobs.Should().BeTrue();
        _viewModel.Queue.ClearFinishedJobsCommand.CanExecute(null).Should().BeTrue();
    }
}
