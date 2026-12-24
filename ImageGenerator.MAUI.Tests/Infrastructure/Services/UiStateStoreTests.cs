using FluentAssertions;
using ImageGenerator.MAUI.Infrastructure.External.Anthropic;
using ImageGenerator.MAUI.Infrastructure.Interfaces;
using ImageGenerator.MAUI.Infrastructure.Services;
using ImageGenerator.MAUI.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;

namespace ImageGenerator.MAUI.Tests.Infrastructure.Services;

public class UiStateStoreTests
{
    // Pin the storage keys here so a typo-rename in the SUT surfaces as a failure
    // rather than a silent loss of persisted UI state across app launches.
    private const string PromptKey = "imggen.last_prompt";
    private const string ModelKey = "imggen.last_model";
    private const string UseJsonPromptKey = "imggen.use_json_prompt";
    private const string OllamaModelKey = "imggen.ollama_model";
    private const string PromptWriterModelKey = "imggen.prompt_writer_model";
    private const string MutationModelKey = "imggen.mutation_model";
    private const string EnrichModelKey = "imggen.enrich_model";
    private const string OllamaVisionModelKey = "imggen.ollama_vision_model";
    private const string OpenRouterVisionModelKey = "imggen.openrouter_vision_model";
    private const string ObserveProviderKey = "imggen.observe_provider";

    // Real (tiny) debounce window for the prompt writer; prompt tests wait comfortably
    // past it so slow CI runners don't race the background write — same numbers as
    // DebouncedSecureStorageWriterTests.
    private static readonly TimeSpan PromptDebounce = TimeSpan.FromMilliseconds(50);
    private const int WaitPastDebounceMs = 250;

    private readonly StubPreferences _preferences = new();
    private readonly UiStateStore _sut;

    public UiStateStoreTests()
    {
        _sut = new UiStateStore(NullLogger<UiStateStore>.Instance, _preferences, PromptDebounce);
    }

    [Fact]
    public void LoadPrompt_KeyMissing_ReturnsNull()
    {
        _sut.LoadPrompt().Should().BeNull();
    }

    [Fact]
    public void LoadPrompt_KeyPresent_ReturnsValue()
    {
        _preferences.Seed(PromptKey, "a cat in a hat");

        _sut.LoadPrompt().Should().Be("a cat in a hat");
    }

    [Fact]
    public void LoadPrompt_EmptyStringValue_ReturnsNull()
    {
        // SafeGet collapses empty -> null so the IsNullOrEmpty guard upstream
        // doesn't have to know whether the platform handler returned "" or null.
        _preferences.Seed(PromptKey, string.Empty);

        _sut.LoadPrompt().Should().BeNull();
    }

    [Fact]
    public void FlushPendingWrites_PersistsScheduledPromptImmediately()
    {
        // App-close path: a prompt still inside the debounce window must reach
        // Preferences synchronously when Window.Destroying flushes the store.
        var sut = new UiStateStore(
            NullLogger<UiStateStore>.Instance, _preferences, TimeSpan.FromMinutes(5));
        sut.PersistPrompt("typed just before closing");

        sut.FlushPendingWrites();

        _preferences.Get(PromptKey, string.Empty).Should().Be("typed just before closing");
    }

    // Resolution is persisted per option-format family: ComfyUI models ("comfyui/*") get
    // their own keys — one PER WORKFLOW, since models tolerate different resolutions —
    // and every other model shares one key.
    private const string ResolutionKey = "imggen.last_resolution";
    private const string ComfyFamilyResolutionKey = "imggen.last_resolution.comfyui";
    private const string ComfyResolutionKey = "imggen.last_resolution.comfyui.Ideogram workflow_MR";
    private const string IdeogramModel = "ideogram-ai/ideogram-v4-balanced";
    private const string ComfyModel = "comfyui/Ideogram workflow_MR";

    [Fact]
    public void LoadResolution_KeyMissing_ReturnsNull()
    {
        _sut.LoadResolution(IdeogramModel).Should().BeNull();
        _sut.LoadResolution(ComfyModel).Should().BeNull();
    }

    [Fact]
    public void Resolution_NonComfyModel_RoundTripsThroughTheLegacyKey()
    {
        _sut.PersistResolution("1440x2880", IdeogramModel);

        _sut.LoadResolution(IdeogramModel).Should().Be("1440x2880");
        _preferences.Get(ResolutionKey, string.Empty).Should().Be("1440x2880");
    }

    [Fact]
    public void Resolution_ComfyModel_RoundTripsThroughTheComfyKey_LeavingLegacyUntouched()
    {
        _sut.PersistResolution("2.0 MP", ComfyModel);

        _sut.LoadResolution(ComfyModel).Should().Be("2.0 MP");
        _preferences.Get(ComfyResolutionKey, string.Empty).Should().Be("2.0 MP");
        _preferences.Get(ResolutionKey, string.Empty).Should().BeEmpty(
            "a ComfyUI pick must not clobber the other models' saved resolution");
    }

    [Fact]
    public void Resolution_FamiliesAreIsolated_EachModelRestoresItsOwnPick()
    {
        _sut.PersistResolution("1440x2880", IdeogramModel);
        _sut.PersistResolution("2.0 MP", ComfyModel);

        _sut.LoadResolution(IdeogramModel).Should().Be("1440x2880");
        _sut.LoadResolution(ComfyModel).Should().Be("2.0 MP");
    }

    [Fact]
    public void LoadResolution_ComfyModel_DoesNotFallBackToTheLegacyKey()
    {
        _preferences.Seed(ResolutionKey, "1440x2880");

        _sut.LoadResolution(ComfyModel).Should().BeNull(
            "an Ideogram 'WxH' string is never a valid ComfyUI MP preset");
    }

    [Fact]
    public void Resolution_ComfyWorkflows_AreIsolated_OneWorkflowsPickNeverLeaksIntoAnother()
    {
        // The live trap this pins: Krea-2 turbo renders 4 MP fine, Krea-2 raw smears above
        // 2 MP — a family-wide key silently carried the 4 MP pick over.
        _sut.PersistResolution("4.0 MP", "comfyui/Krea-2");
        _sut.PersistResolution("2.0 MP", "comfyui/Krea-2-Raw");

        _sut.LoadResolution("comfyui/Krea-2").Should().Be("4.0 MP");
        _sut.LoadResolution("comfyui/Krea-2-Raw").Should().Be("2.0 MP");
    }

    [Fact]
    public void LoadResolution_ComfyWorkflowWithoutOwnPick_FallsBackToTheOldFamilyKey()
    {
        // Pre-per-workflow installs have a value under the family-wide key; it must keep
        // working until the first per-workflow pick replaces it.
        _preferences.Seed(ComfyFamilyResolutionKey, "4.0 MP");

        _sut.LoadResolution(ComfyModel).Should().Be("4.0 MP");

        _sut.PersistResolution("2.0 MP", ComfyModel);
        _sut.LoadResolution(ComfyModel).Should().Be("2.0 MP",
            "a per-workflow pick wins over the legacy family value");
        _preferences.Get(ComfyFamilyResolutionKey, string.Empty).Should().Be("4.0 MP",
            "the family key is read for migration only; writing it would leak one workflow's pick into others");
    }

    [Fact]
    public void LoadResolution_NullModelId_ReadsTheLegacyKey()
    {
        _preferences.Seed(ResolutionKey, "1440x2880");

        _sut.LoadResolution(null).Should().Be("1440x2880");
    }

    [Fact]
    public void ComfyUiLora_RoundTripsPerWorkflow()
    {
        _sut.PersistComfyUiLora(@"Krea2\portrait.safetensors", "Krea2-Sample");
        _sut.PersistComfyUiLora("No LoRA", "Krea2-Raw");

        _sut.LoadComfyUiLora("Krea2-Sample").Should().Be(@"Krea2\portrait.safetensors");
        _sut.LoadComfyUiLora("Krea2-Raw").Should().Be("No LoRA");
        _preferences.Get("imggen.comfyui_lora.Krea2-Sample", string.Empty)
            .Should().Be(@"Krea2\portrait.safetensors");
    }

    // Aspect ratio is persisted per family like resolution: ComfyUI workflows define their own
    // option set, so a portrait pick there must not override the Replicate models' landscape pick.
    private const string AspectRatioKey = "imggen.last_aspect_ratio";
    private const string ComfyAspectRatioKey = "imggen.last_aspect_ratio.comfyui";

    [Fact]
    public void AspectRatio_IsKeptPerModel_AndANeverPickedModelFallsBackToItsFamily()
    {
        _sut.PersistAspectRatio("3:2", "openai/gpt-image-2.6-sunburst");
        _sut.PersistAspectRatio("1:1", "ideogram-ai/ideogram-v4-turbo");

        _sut.LoadAspectRatio("openai/gpt-image-2.6-sunburst").Should().Be("3:2",
            "a later pick on another model must not overwrite this one");
        _sut.LoadAspectRatio("ideogram-ai/ideogram-v4-turbo").Should().Be("1:1");
        _sut.LoadAspectRatio("black-forest-labs/flux-1.1-pro").Should().Be("1:1",
            "a model never picked on gets its family's latest pick");
    }

    [Fact]
    public void GptOption_IsKeptPerFieldAndPerModel()
    {
        _sut.PersistGptOption("moderation", "auto", "openai/gpt-image-2.6-sunburst");
        _sut.PersistGptOption("moderation", "low", "openai/gpt-image-1.5");
        _sut.PersistGptOption("quality", "high", "openai/gpt-image-2.6-sunburst");

        _sut.LoadGptOption("moderation", "openai/gpt-image-2.6-sunburst").Should().Be("auto");
        _sut.LoadGptOption("moderation", "openai/gpt-image-1.5").Should().Be("low");
        _sut.LoadGptOption("quality", "openai/gpt-image-2.6-sunburst").Should().Be("high");
        _sut.LoadGptOption("quality", "openai/gpt-image-1.5").Should().BeNull();
        _preferences.Get("imggen.gpt_option.moderation.openai/gpt-image-2.6-sunburst", string.Empty)
            .Should().Be("auto", "the key is part of what survives an update");
    }

    [Fact]
    public void LoadAspectRatio_KeyMissing_ReturnsNull()
    {
        _sut.LoadAspectRatio(IdeogramModel).Should().BeNull();
        _sut.LoadAspectRatio(ComfyModel).Should().BeNull();
    }

    [Fact]
    public void AspectRatio_FamiliesAreIsolated_EachModelRestoresItsOwnPick()
    {
        _sut.PersistAspectRatio("3:2", IdeogramModel);
        _sut.PersistAspectRatio("2:3", ComfyModel);

        _sut.LoadAspectRatio(IdeogramModel).Should().Be("3:2");
        _sut.LoadAspectRatio(ComfyModel).Should().Be("2:3");
        _preferences.Get(AspectRatioKey, string.Empty).Should().Be("3:2");
        _preferences.Get(ComfyAspectRatioKey, string.Empty).Should().Be("2:3");
    }

    [Fact]
    public void LoadComfyUiBaseUrl_KeyMissing_ReturnsNull()
    {
        _sut.LoadComfyUiBaseUrl().Should().BeNull();
    }

    [Fact]
    public void ComfyUiBaseUrl_RoundTripsThroughPreferences()
    {
        _sut.PersistComfyUiBaseUrl("http://GPU-Box:8188");

        _sut.LoadComfyUiBaseUrl().Should().Be("http://GPU-Box:8188");
    }

    [Fact]
    public void LoadOutputFolder_KeyMissing_ReturnsNull()
    {
        _sut.LoadOutputFolder().Should().BeNull();
    }

    [Fact]
    public void OutputFolder_RoundTripsThroughPreferences()
    {
        _sut.PersistOutputFolder(@"D:\images");

        _sut.LoadOutputFolder().Should().Be(@"D:\images");
    }

    [Fact]
    public void ComfyUiPreset_RoundTripsPerWorkflowKeys()
    {
        // Per-workflow isolation: preset labels are the workflow's own CustomCombo options,
        // so one workflow's pick must never surface for another.
        _sut.PersistComfyUiPreset("Turbo", "Ideogram4-Sample");
        _sut.PersistComfyUiPreset("Quality", "Other Workflow");

        _sut.LoadComfyUiPreset("Ideogram4-Sample").Should().Be("Turbo");
        _sut.LoadComfyUiPreset("Other Workflow").Should().Be("Quality");
        _sut.LoadComfyUiPreset("Never Picked").Should().BeNull();
        _preferences.Get("imggen.comfyui_preset.Ideogram4-Sample", string.Empty)
            .Should().Be("Turbo", "the key shape is pinned like the others above");
    }

    [Fact]
    public void ComfyUiUpscaleAfter_RoundTripsPerWorkflowKeys_DefaultFalse()
    {
        _sut.LoadComfyUiUpscaleAfter("Never Picked").Should().BeFalse();

        _sut.PersistComfyUiUpscaleAfter(true, "Ideogram4-Sample");

        _sut.LoadComfyUiUpscaleAfter("Ideogram4-Sample").Should().BeTrue();
        _sut.LoadComfyUiUpscaleAfter("Other Workflow").Should().BeFalse(
            "the checkbox is a per-workflow habit and must not leak");
        _preferences.Get("imggen.comfyui_upscale_after.Ideogram4-Sample", false)
            .Should().BeTrue("the key shape is pinned like the others above");
    }

    [Fact]
    public void ComfyUiUpscaleFactor_RoundTripsPerWorkflowKeys()
    {
        _sut.LoadComfyUiUpscaleFactor("Never Picked").Should().BeNull();

        _sut.PersistComfyUiUpscaleFactor("2.5", "Flux1-Upscale");

        _sut.LoadComfyUiUpscaleFactor("Flux1-Upscale").Should().Be("2.5");
        _sut.LoadComfyUiUpscaleFactor("Upscale-Sample").Should().BeNull();
        _preferences.Get("imggen.comfyui_upscale_factor.Flux1-Upscale", string.Empty)
            .Should().Be("2.5", "the key shape is pinned like the others above");
    }

    [Fact]
    public void LoadUseJsonPrompt_KeyMissing_ReturnsFalse()
    {
        _sut.LoadUseJsonPrompt().Should().BeFalse();
    }

    [Fact]
    public void UseJsonPrompt_RoundTripsThroughPreferences()
    {
        _sut.PersistUseJsonPrompt(true);
        _sut.LoadUseJsonPrompt().Should().BeTrue();

        _sut.PersistUseJsonPrompt(false);
        _sut.LoadUseJsonPrompt().Should().BeFalse();
    }

    [Fact]
    public void UseSageAttention_KeyMissing_DefaultsOff()
    {
        _sut.LoadUseSageAttention().Should().BeFalse();
    }

    [Fact]
    public void UseSageAttention_RoundTripsThroughPreferences()
    {
        _sut.PersistUseSageAttention(true);
        _sut.LoadUseSageAttention().Should().BeTrue();
        _preferences.Get("imggen.use_sage_attention", false).Should().BeTrue();

        _sut.PersistUseSageAttention(false);
        _sut.LoadUseSageAttention().Should().BeFalse();
    }

    [Fact]
    public void LoadUseJsonPrompt_GetThrows_SwallowedAndReturnsFalse()
    {
        _preferences.Seed(UseJsonPromptKey, true);
        _preferences.ThrowOnGet = new InvalidOperationException("backend down");

        _sut.LoadUseJsonPrompt().Should().BeFalse();
    }

    [Fact]
    public void PersistUseJsonPrompt_SetThrows_IsSwallowed()
    {
        _preferences.ThrowOnSet = new InvalidOperationException("backend down");

        var act = () => _sut.PersistUseJsonPrompt(true);

        act.Should().NotThrow();
    }

    [Fact]
    public void LoadPrompt_ContainsKeyThrows_SwallowedAndReturnsNull()
    {
        _preferences.ThrowOnContainsKey = new InvalidOperationException("backend down");

        _sut.LoadPrompt().Should().BeNull();
    }

    [Fact]
    public void LoadPrompt_GetThrows_SwallowedAndReturnsNull()
    {
        _preferences.Seed(PromptKey, "value");
        _preferences.ThrowOnGet = new InvalidOperationException("backend down");

        _sut.LoadPrompt().Should().BeNull();
    }

    [Fact]
    public void LoadModel_KeyPresent_ReturnsValueFromModelKey()
    {
        // Confirms LoadModel reads imggen.last_model and not imggen.last_prompt.
        _preferences.Seed(ModelKey, "openai/gpt-image-1.5");
        _preferences.Seed(PromptKey, "wrong-key value");

        _sut.LoadModel().Should().Be("openai/gpt-image-1.5");
    }

    [Fact]
    public void LoadModel_GetThrows_SwallowedAndReturnsNull()
    {
        _preferences.Seed(ModelKey, "value");
        _preferences.ThrowOnGet = new InvalidOperationException("backend down");

        _sut.LoadModel().Should().BeNull();
    }

    [Fact]
    public async Task PersistPrompt_WritesToPromptKey_AfterTheDebounceWindow()
    {
        _sut.PersistPrompt("hello");

        _preferences.SetCallCount.Should().Be(0, "the prompt write is debounced, not immediate");
        await Task.Delay(WaitPastDebounceMs);
        _preferences.Get(PromptKey, string.Empty).Should().Be("hello");
    }

    [Fact]
    public async Task PersistPrompt_KeystrokeBurst_CollapsesToOneWriteOfTheLastValue()
    {
        // Hand-typing fires PersistPrompt once per keystroke; only the final value may
        // reach Preferences.
        for (var i = 0; i < 10; i++)
        {
            _sut.PersistPrompt($"a cat in a ha{i}");
        }
        await Task.Delay(WaitPastDebounceMs);

        _preferences.SetCallCount.Should().Be(1);
        _preferences.Get(PromptKey, string.Empty).Should().Be("a cat in a ha9");
    }

    // Skip-identical rule: the startup Loads echo straight back through the VM's persist
    // hooks (LoadPrompt -> Parameters.Prompt -> PersistPrompt with the value just read), so
    // identical rewrites must never reach the backing store.

    [Fact]
    public async Task PersistPrompt_UnchangedValue_SkipsTheWrite()
    {
        _sut.PersistPrompt("hello");
        await Task.Delay(WaitPastDebounceMs);

        _sut.PersistPrompt("hello");
        await Task.Delay(WaitPastDebounceMs);

        _preferences.SetCallCount.Should().Be(1, "identical rewrites are wasted I/O");
        _preferences.Get(PromptKey, string.Empty).Should().Be("hello");
    }

    [Fact]
    public async Task PersistPrompt_ChangedValue_StillWrites()
    {
        _sut.PersistPrompt("hello");
        await Task.Delay(WaitPastDebounceMs);
        _sut.PersistPrompt("hello world");
        await Task.Delay(WaitPastDebounceMs);

        _preferences.SetCallCount.Should().Be(2);
        _preferences.Get(PromptKey, string.Empty).Should().Be("hello world");
    }

    [Fact]
    public async Task PersistPrompt_Clear_PersistsImmediately_AndCancelsThePendingWrite()
    {
        // Clearing must both stick (an empty prompt is a real state) and cancel any
        // not-yet-flushed keystroke value, or stale text would resurrect after the delay.
        _sut.PersistPrompt("stale text");
        _sut.PersistPrompt(string.Empty);
        await Task.Delay(WaitPastDebounceMs);

        _preferences.SetCallCount.Should().Be(1, "only the clear may land");
        _preferences.Get(PromptKey, "sentinel").Should().BeEmpty();
        _sut.LoadPrompt().Should().BeNull("SafeGet collapses empty to null");
    }

    [Fact]
    public void PersistResolution_UnchangedValue_SkipsTheWrite()
    {
        _sut.PersistResolution("2.0 MP", ComfyModel);

        _sut.PersistResolution("2.0 MP", ComfyModel);

        _preferences.SetCallCount.Should().Be(1);
    }

    [Fact]
    public void PersistUseJsonPrompt_UnchangedValue_SkipsTheWrite()
    {
        _sut.PersistUseJsonPrompt(true);

        _sut.PersistUseJsonPrompt(true);

        _preferences.SetCallCount.Should().Be(1);
        _sut.LoadUseJsonPrompt().Should().BeTrue();
    }

    [Fact]
    public void PersistPrompt_SetThrows_SwallowedSilently()
    {
        _preferences.ThrowOnSet = new InvalidOperationException("backend down");

        var act = () => _sut.PersistPrompt("hello");

        act.Should().NotThrow();
    }

    [Fact]
    public void PersistModel_WritesToModelKey()
    {
        _sut.PersistModel("openai/gpt-image-1.5");

        _preferences.Get(ModelKey, string.Empty).Should().Be("openai/gpt-image-1.5");
        _preferences.Get(PromptKey, string.Empty).Should().BeEmpty("PersistModel must not touch the prompt key");
    }

    [Fact]
    public void PersistModel_SetThrows_SwallowedSilently()
    {
        _preferences.ThrowOnSet = new InvalidOperationException("backend down");

        var act = () => _sut.PersistModel("v");

        act.Should().NotThrow();
    }

    // Window bounds persist as "w;h;x;y" (invariant culture, DIPs) under a single key.
    // Anything malformed must degrade to null = "never persisted", never throw at startup.
    private const string WindowBoundsKey = "imggen.window_bounds";

    [Fact]
    public void LoadWindowBounds_KeyMissing_ReturnsNull()
    {
        _sut.LoadWindowBounds().Should().BeNull();
    }

    [Fact]
    public void WindowBounds_RoundTrip_PreservesFractionalDips()
    {
        _sut.PersistWindowBounds(2064.5, 835.25, 114.5, 0);

        _sut.LoadWindowBounds().Should().Be((2064.5, 835.25, 114.5, 0d));
    }

    [Fact]
    public void PersistWindowBounds_WritesInvariantCulture()
    {
        // A comma decimal separator (de-DE) would corrupt the ';'-separated format.
        _sut.PersistWindowBounds(1500.5, 1000, 10, 20);

        _preferences.Get(WindowBoundsKey, string.Empty).Should().Be("1500.5;1000;10;20");
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("1;2;3")]
    [InlineData("1;2;3;4;5")]
    [InlineData("1;zwei;3;4")]
    [InlineData("NaN;2;3;4")]
    [InlineData("Infinity;2;3;4")]
    public void LoadWindowBounds_Malformed_ReturnsNull(string raw)
    {
        _preferences.Seed(WindowBoundsKey, raw);

        _sut.LoadWindowBounds().Should().BeNull();
    }

    [Theory]
    [InlineData(double.NaN, 800, 1, 2)]
    [InlineData(1200, double.PositiveInfinity, 1, 2)]
    [InlineData(1200, 800, double.NaN, 2)]
    [InlineData(1200, 800, 1, double.NegativeInfinity)]
    [InlineData(0, 800, 1, 2)]
    [InlineData(1200, -1, 1, 2)]
    public void PersistWindowBounds_Unusable_KeepsTheLastGoodBounds(double width, double height, double x, double y)
    {
        _sut.PersistWindowBounds(1500, 1000, 10, 20);

        _sut.PersistWindowBounds(width, height, x, y);

        _sut.LoadWindowBounds().Should().Be((1500d, 1000d, 10d, 20d));
    }

    [Fact]
    public void PersistWindowBounds_NegativePosition_IsStored()
    {
        // A monitor left of or above the primary one has negative coordinates.
        _sut.PersistWindowBounds(1500, 1000, -1200, -40);

        _sut.LoadWindowBounds().Should().Be((1500d, 1000d, -1200d, -40d));
    }

    [Fact]
    public void PersistWindowBounds_SetThrows_SwallowedSilently()
    {
        _preferences.ThrowOnSet = new InvalidOperationException("backend down");

        var act = () => _sut.PersistWindowBounds(1, 2, 3, 4);

        act.Should().NotThrow();
    }

    // Color theme: stored as the AppTheme enum int. Default Unspecified = "System" (follow OS),
    // preserving the app's original behavior. The key shape is pinned like the others above.
    private const string AppThemeKey = "imggen.app_theme";

    [Fact]
    public void LoadAppTheme_KeyMissing_ReturnsUnspecified()
    {
        _sut.LoadAppTheme().Should().Be(AppTheme.Unspecified);
    }

    [Theory]
    [InlineData(AppTheme.Light)]
    [InlineData(AppTheme.Dark)]
    [InlineData(AppTheme.Unspecified)]
    public void AppTheme_RoundTripsThroughPreferences(AppTheme theme)
    {
        _sut.PersistAppTheme(theme);

        _sut.LoadAppTheme().Should().Be(theme);
    }

    [Fact]
    public void PersistAppTheme_WritesTheEnumIntUnderTheThemeKey()
    {
        _sut.PersistAppTheme(AppTheme.Dark);

        _preferences.Get(AppThemeKey, -1).Should().Be((int)AppTheme.Dark,
            "the key shape and int encoding are pinned like the others above");
    }

    [Fact]
    public void LoadAppTheme_OutOfRangeStoredValue_DegradesToUnspecified()
    {
        // A corrupt/foreign int must not feed an undefined enum into UserAppTheme at startup.
        _preferences.Seed(AppThemeKey, 99);

        _sut.LoadAppTheme().Should().Be(AppTheme.Unspecified);
    }

    [Fact]
    public void PersistAppTheme_UnchangedValue_SkipsTheWrite()
    {
        _sut.PersistAppTheme(AppTheme.Dark);

        _sut.PersistAppTheme(AppTheme.Dark);

        _preferences.SetCallCount.Should().Be(1, "identical rewrites are wasted I/O");
        _sut.LoadAppTheme().Should().Be(AppTheme.Dark);
    }

    [Fact]
    public void LoadAppTheme_GetThrows_SwallowedAndReturnsUnspecified()
    {
        _preferences.Seed(AppThemeKey, (int)AppTheme.Dark);
        _preferences.ThrowOnGet = new InvalidOperationException("backend down");

        _sut.LoadAppTheme().Should().Be(AppTheme.Unspecified);
    }

    [Fact]
    public void PersistAppTheme_SetThrows_IsSwallowed()
    {
        _preferences.ThrowOnSet = new InvalidOperationException("backend down");

        var act = () => _sut.PersistAppTheme(AppTheme.Dark);

        act.Should().NotThrow();
    }

    // The legacy tier key, imggen.prompt_writer_tier: read-only, read once on the prompt writer's first
    // read. It must never break a startup or overwrite a model someone picked.
    private const string PromptWriterTierKey = "imggen.prompt_writer_tier";
    private const int LegacySonnet = 0;
    private const int LegacyOpus = 1;
    private const int LegacyLocal = 2;

    [Fact]
    public void NoRolePickWritesTheTierKeyItNoLongerReads()
    {
        _preferences.Seed(PromptWriterTierKey, LegacyOpus);

        _sut.PersistLlmProvider(ModelRole.Mutate, ModelProvider.OpenRouter);
        _sut.PersistLlmModel(ModelRole.Mutate, ModelProvider.OpenRouter, "some/slug");
        _sut.PersistLlmProvider(ModelRole.PromptWrite, ModelProvider.Local);

        _preferences.Get(PromptWriterTierKey, -1).Should().Be(LegacyOpus,
            "the fossil is read and left where it is; a store that rewrote a key it no longer owns would "
            + "be writing a value nothing can read back");
    }

    [Fact]
    public void AMissingFossil_LeavesTheRoleOnTheFallbackItsHostAskedFor_AndTheRoleKeepsThatAnswer()
    {
        _sut.LoadLlmProvider(ModelRole.PromptWrite, ModelProvider.OpenRouter).Should().Be(ModelProvider.OpenRouter,
            "nothing was ever picked, so the fallback the host asked for is the answer");

        _sut.LoadLlmProvider(ModelRole.PromptWrite, ModelProvider.Local).Should().Be(ModelProvider.OpenRouter,
            "the role has answered once and for all; a second page arriving with a different fallback must not "
            + "re-decide it, which is how a row could be reopened on somebody else's model");

        // And the retired key was never written on the way past: a store that answered a question and then
        // wrote down the answer it gave would be leaving behind a value nothing can read back.
        _preferences.ContainsKey(PromptWriterTierKey).Should().BeFalse();
    }

    // The stored value is an int with no enum left to name it, so the numbers are written out.
    [Theory]
    [InlineData(LegacySonnet, ModelProvider.Anthropic)]
    [InlineData(LegacyOpus, ModelProvider.Anthropic)]
    [InlineData(LegacyLocal, ModelProvider.Local)]
    public void AFossilNamesItsProviderOnTheFirstRead(int stored, ModelProvider expected)
    {
        _preferences.Seed(PromptWriterTierKey, stored);

        _sut.LoadLlmProvider(ModelRole.PromptWrite, ModelProvider.OpenRouter).Should().Be(expected);
    }

    [Theory]
    [InlineData(-1, "the old never-picked sentinel")]
    [InlineData(99, "a value this app never wrote")]
    public void AFossilThatMeansNothing_LeavesTheRoleOnItsFallback(int stored, string why)
    {
        _preferences.Seed(PromptWriterTierKey, stored);

        _sut.LoadLlmProvider(ModelRole.PromptWrite, ModelProvider.Local).Should().Be(ModelProvider.Local, why);
    }

    [Fact]
    public void AThrowingFossilRead_DoesNotBreakTheRole()
    {
        _preferences.Seed(PromptWriterTierKey, LegacyOpus);
        _preferences.ThrowOnGet = new InvalidOperationException("backend down");

        _sut.LoadLlmProvider(ModelRole.PromptWrite, ModelProvider.Local).Should().Be(ModelProvider.Local);
    }

    // What a tier has to leave behind. A tier named a provider and a model in one word, so carrying over
    // only the provider is half a migration - and the expensive half: "Sonnet" becomes "Anthropic", the
    // model falls to this role's default, and that default is Opus. An app update would otherwise move
    // someone onto the pricier model on a launch where nobody chose anything.

    [Theory]
    [InlineData(LegacySonnet, AnthropicModels.Sonnet)]
    [InlineData(LegacyOpus, AnthropicModels.Opus)]
    public void AWriterFossilCarriesTheModelItNamedAndNotJustItsProvider(int stored, string expectedModel)
    {
        _preferences.Seed(PromptWriterTierKey, stored);

        _sut.LoadLlmProvider(ModelRole.PromptWrite, ModelProvider.Local).Should().Be(ModelProvider.Anthropic);
        _sut.LoadLlmModel(ModelRole.PromptWrite, ModelProvider.Anthropic).Should().Be(expectedModel,
            "the tier named this model, so it is the model this install was already calling");

        _preferences.ContainsKey(PromptWriterTierKey).Should().BeTrue(
            "the read leaves the fossil where it lies; a migration that deletes on sight leaves a later "
            + "build, or a user reporting a wrong model, with nothing to check against");
    }

    [Fact]
    public void AFossilIsAskedOnce_HoweverManyTimesTheRowIsOpened()
    {
        _preferences.Seed(PromptWriterTierKey, LegacyOpus);
        _sut.LoadLlmProvider(ModelRole.PromptWrite, ModelProvider.Local);

        // The way a page is really used: opened again, and again. A first-run read that stayed live would
        // let a retired preference keep outvoting the user long after the user had an opinion.
        _sut.LoadLlmProvider(ModelRole.PromptWrite, ModelProvider.Local);
        _sut.LoadLlmProvider(ModelRole.PromptWrite, ModelProvider.Local).Should().Be(ModelProvider.Anthropic);

        // The user changes their mind, and the answer sticks.
        _sut.PersistLlmProvider(ModelRole.PromptWrite, ModelProvider.Local);
        _sut.LoadLlmProvider(ModelRole.PromptWrite, ModelProvider.Anthropic).Should().Be(ModelProvider.Local);
    }

    [Fact]
    public void AFossilThatSaidLocalPutsNoClaudeModelInTheAnthropicKey()
    {
        _preferences.Seed(PromptWriterTierKey, LegacyLocal);

        _sut.LoadLlmProvider(ModelRole.PromptWrite, ModelProvider.Anthropic).Should().Be(ModelProvider.Local);
        _preferences.ContainsKey("imggen.prompt_writer.anthropic_model").Should().BeFalse(
            "a tier that never named a Claude model has no business writing one under an Anthropic key");
    }

    [Fact]
    public void APickMadeAfterAMigrationOutweighsTheMigration()
    {
        // The legacy tier is adopted first, then the user picks otherwise. A migration that reasserted
        // itself on every read would undo that choice on the next navigation.
        _preferences.Seed(PromptWriterTierKey, LegacyOpus);
        _sut.LoadLlmProvider(ModelRole.PromptWrite, ModelProvider.Local);

        _sut.PersistLlmModel(ModelRole.PromptWrite, ModelProvider.Anthropic, "claude-sonnet-4-6");

        _sut.LoadLlmModel(ModelRole.PromptWrite, ModelProvider.Anthropic).Should().Be("claude-sonnet-4-6");
    }

    [Fact]
    public void AModelSomeonePickedIsNotRewrittenByTheFossilTheyLeftBehind()
    {
        _preferences.Seed(PromptWriterTierKey, LegacySonnet);
        _sut.PersistLlmModel(ModelRole.PromptWrite, ModelProvider.Anthropic, "claude-haiku-4-5");

        _sut.LoadLlmProvider(ModelRole.PromptWrite, ModelProvider.Local);

        _sut.LoadLlmModel(ModelRole.PromptWrite, ModelProvider.Anthropic).Should().Be("claude-haiku-4-5",
            "the inheritance happens once, on the first read after the split, and a written model is not that");
    }

    [Fact]
    public void OnceTheRoleHasAnswered_TheFossilStopsBeingAsked()
    {
        _preferences.Seed(PromptWriterTierKey, LegacyOpus);
        _sut.PersistLlmProvider(ModelRole.PromptWrite, ModelProvider.Local);

        _sut.LoadLlmProvider(ModelRole.PromptWrite, ModelProvider.OpenRouter).Should().Be(ModelProvider.Local);
        _preferences.ContainsKey("imggen.prompt_writer.anthropic_model").Should().BeFalse(
            "a role that has already said what it runs on has no unfinished upgrade left to apply");
    }

    // "Describe an idea" BuildJson checkbox: tri-state — null means "never toggled" so the page
    // can default from the active model exactly once, then the stored choice wins.

    [Fact]
    public void LoadIdeaBuildJson_KeyMissing_ReturnsNull()
    {
        _sut.LoadIdeaBuildJson().Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IdeaBuildJson_RoundTripsThroughPreferences(bool value)
    {
        _sut.PersistIdeaBuildJson(value);

        _sut.LoadIdeaBuildJson().Should().Be(value);
    }

    [Fact]
    public void LoadIdeaBuildJson_GetThrows_SwallowedAndReturnsNull()
    {
        _sut.PersistIdeaBuildJson(true);
        _preferences.ThrowOnGet = new InvalidOperationException("backend down");

        _sut.LoadIdeaBuildJson().Should().BeNull();
    }

    // Cached Ollama model list: keeps the pickers populated at launch and while the server is
    // down. The server URL rides inside the value so a cache from another host is discarded.

    [Fact]
    public void LoadOllamaModels_NeverCached_ReturnsEmpty()
    {
        _sut.LoadOllamaModels("http://gpu-box:11434").Should().BeEmpty();
        _sut.LoadOllamaVisionModels("http://gpu-box:11434").Should().BeEmpty();
    }

    [Fact]
    public void OllamaModels_RoundTripThroughPreferences()
    {
        _sut.PersistOllamaModels("http://gpu-box:11434", ["llama3.1", "gemma3:27b"], ["gemma3:27b"]);

        _sut.LoadOllamaModels("http://gpu-box:11434").Should().Equal("llama3.1", "gemma3:27b");
        _sut.LoadOllamaVisionModels("http://gpu-box:11434").Should().Equal("gemma3:27b");
    }

    [Fact]
    public void LoadOllamaModels_DifferentServer_DiscardsTheCache()
    {
        _sut.PersistOllamaModels("http://gpu-box:11434", ["llama3.1"], []);

        _sut.LoadOllamaModels("http://localhost:11434").Should()
            .BeEmpty("another host's models would be a lie about what this one has");
    }

    [Fact]
    public void OllamaModels_EmptyList_RoundTripsWithoutInventingAModel()
    {
        _sut.PersistOllamaModels("http://gpu-box:11434", [], []);

        _sut.LoadOllamaModels("http://gpu-box:11434").Should().BeEmpty();
    }

    [Fact]
    public void LoadOllamaModels_GetThrows_SwallowedAndReturnsEmpty()
    {
        _sut.PersistOllamaModels("http://gpu-box:11434", ["llama3.1"], []);
        _preferences.ThrowOnGet = new InvalidOperationException("backend down");

        _sut.LoadOllamaModels("http://gpu-box:11434").Should().BeEmpty();
    }

    // ---- One Ollama model per LLM role -------------------------------------------------
    // A role that has never had a pick adopts imggen.ollama_model (the generation model) exactly once.

    [Fact]
    public void LoadMutationModel_NeverStored_AdoptsTheGenerationModelOnce()
    {
        _preferences.Seed(OllamaModelKey, "llama3.1");

        _sut.LoadMutationModel().Should().Be("llama3.1");

        // Adopted, not merely returned — writing it down is what makes the borrow one-time.
        _preferences.Get<string>(MutationModelKey, string.Empty).Should().Be("llama3.1");
    }

    [Fact]
    public void LoadPromptWriterModel_OnceItHasItsOwnValue_IgnoresTheGenerationModel()
    {
        _preferences.Seed(OllamaModelKey, "flux-schnell");
        _preferences.Seed(PromptWriterModelKey, "qwen3");

        _sut.LoadPromptWriterModel().Should().Be("qwen3");
        _preferences.Get<string>(OllamaModelKey, string.Empty).Should().Be("flux-schnell");
    }

    [Theory]
    [InlineData(PromptWriterModelKey)]
    [InlineData(MutationModelKey)]
    [InlineData(EnrichModelKey)]
    public void LoadRoleModel_WithNothingStoredAnywhere_HasNoDefault(string key)
    {
        // Which models a server has is per-server, so a defaulted name only ever produced an opaque
        // 404. "Nothing picked" stays nothing, and nothing gets written for it either.
        var sut = _sut;
        var loaded = key switch
        {
            PromptWriterModelKey => sut.LoadPromptWriterModel(),
            MutationModelKey => sut.LoadMutationModel(),
            _ => sut.LoadEnrichModel(),
        };

        loaded.Should().BeNull();
        _preferences.ContainsKey(key).Should().BeFalse();
    }

    [Fact]
    public void LoadEnrichModel_AfterThePickWasCleared_StaysUnset()
    {
        // A role cleared because its model left the server must not quietly re-adopt the generation
        // model on the next launch. LoadString reports "" as null, so the distinction lives in
        // whether the key exists at all.
        _preferences.Seed(OllamaModelKey, "llama3.1");
        _sut.PersistEnrichModel(string.Empty);

        _sut.LoadEnrichModel().Should().BeNullOrEmpty();
    }

    [Fact]
    public void PersistMutationModel_WritesOnlyItsOwnKey()
    {
        _sut.PersistMutationModel("llama3.1");

        _preferences.Get<string>(MutationModelKey, string.Empty).Should().Be("llama3.1");
        _preferences.ContainsKey(OllamaModelKey).Should().BeFalse(
            "the mutation pick must never reach the key the generate button reads");
    }

    // ---- Which role writes which key --------------------------------------------------------
    //
    // Every page-level test of per-role model memory runs against a mocked store, so the mapping
    // underneath them — the thing that decides whether four pages remember four choices or one choice
    // four times — had no test of its own. These are those tests.

    [Fact]
    public void EachRoleRemembersItsOwnLocalModel()
    {
        _sut.PersistLlmModel(ModelRole.PromptWrite, ModelProvider.Local, "writer-model");
        _sut.PersistLlmModel(ModelRole.Mutate, ModelProvider.Local, "mutation-model");
        _sut.PersistLlmModel(ModelRole.Enrich, ModelProvider.Local, "enrich-model");
        _sut.PersistLlmModel(ModelRole.Observe, ModelProvider.Local, "vision-model");

        _sut.LoadLlmModel(ModelRole.PromptWrite, ModelProvider.Local).Should().Be("writer-model");
        _sut.LoadLlmModel(ModelRole.Mutate, ModelProvider.Local).Should().Be("mutation-model");
        _sut.LoadLlmModel(ModelRole.Enrich, ModelProvider.Local).Should().Be("enrich-model");
        _sut.LoadLlmModel(ModelRole.Observe, ModelProvider.Local).Should().Be("vision-model");

        // The same four facts through the per-role accessors: the roles are views over the same keys,
        // not a second copy of them.
        _sut.LoadPromptWriterModel().Should().Be("writer-model");
        _sut.LoadMutationModel().Should().Be("mutation-model");
        _sut.LoadEnrichModel().Should().Be("enrich-model");
        _preferences.Get(OllamaVisionModelKey, string.Empty).Should().Be("vision-model");
    }

    [Fact]
    public void TheObserverSharesTheKeysTheVisionPickerAlwaysUsed()
    {
        _preferences.Set(OllamaVisionModelKey, "gemma3:27b");
        _preferences.Set(OpenRouterVisionModelKey, "google/gemini-3.1-flash-image");

        _sut.LoadLlmModel(ModelRole.Observe, ModelProvider.Local).Should().Be("gemma3:27b");
        _sut.LoadLlmModel(ModelRole.Observe, ModelProvider.OpenRouter)
            .Should().Be("google/gemini-3.1-flash-image");
    }

    [Fact]
    public void TheObserverWritesNoOtherRolesModelWhenItPicksOne()
    {
        _sut.PersistLlmModel(ModelRole.Observe, ModelProvider.OpenRouter, "google/gemini-3.1-flash-image");

        _preferences.ContainsKey(OpenRouterVisionModelKey).Should().BeTrue();
        _preferences.ContainsKey("imggen.prompt_writer.openrouter_model").Should().BeFalse(
            "the writer's OpenRouter pick belongs to the page that shows the writer");
        _preferences.ContainsKey(MutationModelKey).Should().BeFalse();
        _preferences.ContainsKey(OllamaModelKey).Should().BeFalse(
            "the observer picks a model that reads pictures; the generate button's tag is not its key to write");
    }

    [Fact]
    public void TheObserverRemembersWhichProviderItWasPointedAt()
    {
        // First run adopts the page's fallback and writes it down; every later launch reads back what
        // the user last chose.
        _sut.LoadLlmProvider(ModelRole.Observe, ModelProvider.Local).Should().Be(ModelProvider.Local);

        _sut.PersistLlmProvider(ModelRole.Observe, ModelProvider.OpenRouter);
        _preferences.Get<string>(ObserveProviderKey, string.Empty).Should().Be("OpenRouter");

        var again = new UiStateStore(NullLogger<UiStateStore>.Instance, _preferences, PromptDebounce);
        again.LoadLlmProvider(ModelRole.Observe, ModelProvider.Local).Should().Be(ModelProvider.OpenRouter);
    }

    [Fact]
    public void TheObserverHasNoAnthropicModelAndSaysSoInsteadOfWritingSomewhereElse()
    {
        // Nothing in this build can send an image to Claude. A key invented for that case would be a
        // pref nobody wrote and nobody can clear; an unlisted role landing on another role's keys is the
        // failure this file exists to catch.
        var persist = () => _sut.PersistLlmModel(ModelRole.Observe, ModelProvider.Anthropic, "claude-sonnet-4-6");
        var load = () => _sut.LoadLlmModel(ModelRole.Observe, ModelProvider.Anthropic);

        persist.Should().Throw<ArgumentOutOfRangeException>();
        load.Should().Throw<ArgumentOutOfRangeException>();
    }
}
