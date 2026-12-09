using ImageGenerator.MAUI.Core.Application.Interfaces;
using ImageGenerator.MAUI.Core.Application.Services;
using ImageGenerator.MAUI.Core.Domain.Descriptors;
using ImageGenerator.MAUI.Extensions;
using ImageGenerator.MAUI.Infrastructure.Diagnostics;
using ImageGenerator.MAUI.Infrastructure.External;
using ImageGenerator.MAUI.Infrastructure.External.Anthropic;
using ImageGenerator.MAUI.Infrastructure.External.Civitai;
using ImageGenerator.MAUI.Infrastructure.External.ComfyUi;
using ImageGenerator.MAUI.Infrastructure.External.Mutation;
using ImageGenerator.MAUI.Infrastructure.External.Ollama;
using ImageGenerator.MAUI.Infrastructure.External.Pollinations;
using ImageGenerator.MAUI.Infrastructure.External.Replicate;
using ImageGenerator.MAUI.Infrastructure.External.Replicate.Interfaces;
using ImageGenerator.MAUI.Infrastructure.External.Vision;
using ImageGenerator.MAUI.Infrastructure.Interfaces;
using ImageGenerator.MAUI.Infrastructure.Services;
using ImageGenerator.MAUI.Presentation.ViewModels;
using ImageGenerator.MAUI.Presentation.Views;
using Microsoft.Extensions.Logging;
using NLog.Extensions.Logging;

namespace ImageGenerator.MAUI;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        // Install before anything else so a DI/builder failure during the rest of this
        // method has a place to land. The wrapping try/catch below relies on this.
        CrashLogger.Install();

        try
        {
            return BuildApp();
        }
        catch (Exception ex)
        {
            CrashLogger.Log("MauiProgram.CreateMauiApp", ex);
            throw;
        }
    }

    private static MauiApp BuildApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder
            .UseMauiApp<App>()
            .ConfigureFonts(fonts =>
            {
                fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
                fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold");
            });

#if WINDOWS
        // Swap every Picker's native WinUI ComboBox for one that ignores the mouse wheel while closed,
        // so scrolling the (tall) pages over a Picker can't silently change its value — notably the
        // free Local model flipping to a paid tier. See WheelGuardPickerHandler.
        builder.ConfigureMauiHandlers(handlers =>
            handlers.AddHandler<Picker,
                Platforms.Windows.Handlers.WheelGuardPickerHandler>());
#endif

        // NLog config (file target + the namespace Debug rules) was set up by
        // CrashLogger.Install() above; here we just route MEL through NLog so every
        // ILogger<T> resolved from DI lands in the same physical app.log.
        // SetMinimumLevel(Trace) is required for the Debug rules to ever fire: MEL's own
        // default filter (Information) would drop LogDebug calls before NLog sees them —
        // the NLog rules, not MEL, are the intended filtering layer.
        builder.Logging.ClearProviders().SetMinimumLevel(LogLevel.Trace).AddNLog();
        // 1) Add the Refit client. logRequestBody: a Replicate call's behavior and its price are both
        //    decided by which input fields went out, and neither the URL nor the status code records
        //    that — every "what did we actually send" question has ended in reading descriptor source.
        //    Inline images and token values are stripped before the line is written.
        builder.Services.AddRefitClient<IReplicateApi>(
            "https://api.replicate.com",
            logRequestBody: true);

        // Every named client connects by racing the host's addresses: LAN hosts like the ComfyUI
        // and Ollama boxes can resolve to an unreachable link-local IPv6 address first, which the
        // default connect spends ~21 s on before trying IPv4. The Refit client sets its own handler.
        builder.Services.ConfigureHttpClientDefaults(http =>
            http.ConfigurePrimaryHttpMessageHandler(() => HappyEyeballsConnector.CreateHandler()));

        // 1a) Named HttpClients for the non-Refit outbound paths. Both reuse the project's
        //     standard resilience pipeline (retry on 5xx/408/429, Polly-owned timeouts), like Refit.
        //     "pollinations" is shared by gen + catalog (same host, same retry budget).
        builder.Services.AddHttpClient(ReplicateImageGenerationService.HttpClientName)
            .ConfigureStandardResilience(
                perAttemptTimeout: TimeSpan.FromSeconds(60),
                totalTimeout: TimeSpan.FromMinutes(3))
            .AddRemoteHttpLogging(ReplicateImageGenerationService.HttpClientName);

        builder.Services.AddHttpClient(PollinationsImageGenerationService.HttpClientName, client =>
                client.BaseAddress = new Uri("https://gen.pollinations.ai"))
            .ConfigureStandardResilience(
                perAttemptTimeout: TimeSpan.FromSeconds(60),
                totalTimeout: TimeSpan.FromMinutes(3))
            .AddRemoteHttpLogging(PollinationsImageGenerationService.HttpClientName);

        // No BaseAddress: the ComfyUI server URL is a runtime setting (UiStateStore), so the
        // service composes absolute URIs per request. Timeouts bound each HTTP call only —
        // the service's own poll loop owns the overall generation deadline.
        builder.Services.AddHttpClient(ComfyUiImageGenerationService.HttpClientName)
            .ConfigureStandardResilience(
                perAttemptTimeout: TimeSpan.FromSeconds(60),
                totalTimeout: TimeSpan.FromMinutes(3));

        // The pre-job reachability probe: no retry policy, so a host that is down fails in the
        // probe's own 3 s instead of the generation client's minutes of connect retries.
        builder.Services.AddHttpClient(ComfyUiImageGenerationService.ProbeHttpClientName);

        // The Krea-2 LoRA picker is an interactive catalog read, so an offline LAN host must
        // return control quickly rather than inheriting generation's multi-minute retry budget.
        builder.Services.AddHttpClient(ComfyUiLoraService.HttpClientName, client =>
            client.Timeout = TimeSpan.FromSeconds(10));

        // No BaseAddress: the service talks to two hosts (mcp.civitai.com for upload/whoami,
        // civitai.com for the tRPC post creation). 120 s per attempt because upload_image
        // carries the whole image as base64 (~4-11 MB for a 4 MP PNG). Note the standard
        // retry (5xx/408/429) can in rare cases duplicate a post if create succeeded but the
        // response was lost — accepted: posts publish immediately (user decision), so a
        // duplicate is visible right away and deleted on the site in one click.
        builder.Services.AddHttpClient(CivitaiPostingService.HttpClientName)
            .ConfigureStandardResilience(
                perAttemptTimeout: TimeSpan.FromSeconds(120),
                totalTimeout: TimeSpan.FromMinutes(5))
            .AddRemoteHttpLogging(CivitaiPostingService.HttpClientName);

        // Claude tiers for the prompt builder and AI caption tools talk to api.anthropic.com, and
        // AnthropicModelCatalog reads the model list over the same named client (a 120 s attempt is
        // generous for a GET /v1/models, but two clients with the same base, key header and retry
        // policy would only invite one of them to drift).
        // Adaptive
        // thinking at high effort can run well past the default 60 s, so the per-attempt timeout is
        // generous. These calls have no side effects, so the standard 5xx/429 retry is safe.
        builder.Services.AddHttpClient(AnthropicMessagesTransport.HttpClientName)
            .ConfigureStandardResilience(
                perAttemptTimeout: TimeSpan.FromSeconds(120),
                totalTimeout: TimeSpan.FromMinutes(5))
            .AddRemoteHttpLogging(AnthropicMessagesTransport.HttpClientName);

        // One OpenRouter client, two callers: optional remote vision observation in "Describe an idea"
        // (base64 image data) and `OpenRouterChatTransport`'s text turns for the prompt-writer, mutator
        // and enrich roles. Both need the same generous budget as the other LLM transports.
        builder.Services.AddHttpClient(VisionObservationService.OpenRouterHttpClientName)
            .ConfigureStandardResilience(
                perAttemptTimeout: TimeSpan.FromSeconds(120),
                totalTimeout: TimeSpan.FromMinutes(5))
            .AddRemoteHttpLogging(VisionObservationService.OpenRouterHttpClientName);

        builder.Services.AddHttpClient(ReferenceImageDownloadService.HttpClientName)
            .ConfigureStandardResilience(
                perAttemptTimeout: TimeSpan.FromSeconds(60),
                totalTimeout: TimeSpan.FromMinutes(2))
            .AddRemoteHttpLogging(ReferenceImageDownloadService.HttpClientName);

        // Fast Ollama catalog lookups for Settings / Describe model pickers. If the server is down,
        // Refresh should return control quickly; cold-load generation still uses the long client below.
        builder.Services.AddHttpClient(OllamaModelCatalog.HttpClientName, client =>
            client.Timeout = TimeSpan.FromSeconds(5));

        // No BaseAddress: the Ollama endpoint (e.g. a GPU server on the LAN) is a runtime setting, so
        // the transport composes the absolute URL per request. This is the FREE local path for the prompt
        // builder and AI caption tools. A large local model (e.g. a 27B) cold-loads into VRAM and then
        // generates, which easily exceeds a couple of minutes on the first call, so the per-attempt
        // timeout is very generous. Generating a caption has no side effects, so the 5xx/429 retry is safe.
        builder.Services.AddHttpClient(OllamaChatTransport.HttpClientName)
            .ConfigureStandardResilience(
                perAttemptTimeout: TimeSpan.FromMinutes(5),
                totalTimeout: TimeSpan.FromMinutes(10));

        // 2) Per-model descriptors. Each registers as itself + every narrow interface it
        //    implements, forwarded to the same singleton instance. The set comes from the one
        //    list the tests build their registry from, so app and tests cannot diverge — see
        //    ModelDescriptorRegistry.ProductionDescriptors. Adding a model is one descriptor
        //    file plus one line in that list.
        foreach (var descriptor in ModelDescriptorRegistry.ProductionDescriptors())
            builder.Services.AddModelDescriptor(descriptor.GetType());

        builder.Services.AddSingleton<IModelDescriptorRegistry, ModelDescriptorRegistry>();

        // 3) Register your services and ViewModels
        builder.Services.AddSingleton<IImageEncoderProvider, ImageEncoderProvider>();
        builder.Services.AddSingleton<IImageFileService, ImageFileService>();
        // Per-provider concrete services are registered as themselves so the dispatcher can
        // take both via ctor and route per-call. The dispatcher is what IImageGenerationService
        // resolves to.
        builder.Services.AddSingleton<ReplicateImageGenerationService>();
        builder.Services.AddSingleton<PollinationsImageGenerationService>();
        builder.Services.AddSingleton<ComfyUiImageGenerationService>();
        builder.Services.AddSingleton<IComfyUiVramService, ComfyUiVramService>();
        // One permit shared by ComfyUI renders + local Ollama prompt/AI work: they share the GPU server's
        // VRAM, so only one GPU workload runs at a time (see GpuGate / IGpuGate).
        builder.Services.AddSingleton<IGpuGate, GpuGate>();
        builder.Services.AddSingleton<IImageGenerationService, ImageGenerationDispatcher>();
        builder.Services.AddSingleton<IModelCatalogService, ModelCatalogService>();
        builder.Services.AddSingleton<IPollinationsCatalogService, PollinationsCatalogService>();
        builder.Services.AddSingleton<IComfyUiWorkflowCatalogService, ComfyUiWorkflowCatalogService>();
        builder.Services.AddSingleton<IComfyUiCheckpointService, ComfyUiCheckpointService>();
        builder.Services.AddSingleton<IComfyUiLoraService, ComfyUiLoraService>();
        builder.Services.AddSingleton<IGalleryService>(_ => new GalleryService());
        builder.Services.AddSingleton<IFileLauncher, FileLauncher>();
        builder.Services.AddSingleton<IFolderPicker, FolderPickerService>();
        builder.Services.AddSingleton<IClipboardService, ClipboardService>();
        builder.Services.AddSingleton<IReferenceImageDownloadService, ReferenceImageDownloadService>();
        builder.Services.AddSingleton<IJsonPromptFileService, JsonPromptFileService>();
        builder.Services.AddSingleton<IMutationLibraryService, MutationLibraryService>();
        // Stateless mutation engine over the full built-in operator set; one instance is fine.
        builder.Services.AddSingleton<Core.Domain.Ideogram.Mutation.CaptionMutationEngine>();

        // 3a) VM collaborators carved out of the original god-class GeneratorViewModel (M1).
        builder.Services.AddSingleton<IApiTokenStore, ApiTokenStore>();
        builder.Services.AddSingleton<IPollinationsTokenStore, PollinationsTokenStore>();
        builder.Services.AddSingleton<IComfyUiAuthStore, ComfyUiAuthStore>();
        builder.Services.AddSingleton<ICivitaiTokenStore, CivitaiTokenStore>();
        builder.Services.AddSingleton<ICivitaiPostingService, CivitaiPostingService>();
        builder.Services.AddSingleton<IAnthropicTokenStore, AnthropicTokenStore>();
        builder.Services.AddSingleton<IOpenRouterTokenStore, OpenRouterTokenStore>();
        builder.Services.AddSingleton<IPromptBuilderService, PromptBuilderService>();
        builder.Services.AddSingleton<IVisionObservationService, VisionObservationService>();
        builder.Services.AddSingleton<IEditCaptionService, EditCaptionService>();
        builder.Services.AddSingleton<IOpenRouterModelCatalog, OpenRouterModelCatalog>();
        builder.Services.AddSingleton<IAnthropicModelCatalog, AnthropicModelCatalog>();
        builder.Services.AddSingleton<ICaptionMutationLlmService, CaptionMutationLlmService>();
        builder.Services.AddSingleton<IEnrichRegionsLlmService, EnrichRegionsLlmService>();
        builder.Services.AddSingleton<IOllamaModelCatalog, OllamaModelCatalog>();
        builder.Services.AddSingleton<IUiStateStore, UiStateStore>();
        builder.Services.AddSingleton<IJobRunner, JobRunner>();
        builder.Services.AddSingleton<IModelCatalogCoordinator, ModelCatalogCoordinator>();
        builder.Services.AddSingleton<IPromptBatchParser, PromptBatchParser>();
        // The generator's two coordinators that need nothing from it: SettingsPage and the
        // sibling pages reach them through GeneratorViewModel.Settings / .Tokens.
        builder.Services.AddSingleton<TokenCoordinator>();
        builder.Services.AddSingleton<AppSettingsCoordinator>();
        builder.Services.AddSingleton<EditCaptionCoordinator>();

        // GeneratorViewModel is registered as Singleton because it owns session state
        // (Jobs collection, SelectedImages, IsBatchRunning) that must survive
        // Shell.GoToAsync("//MainPage?addInput=…") navigations from the gallery detail
        // page. Without Singleton, "Use as input" rebuilds the VM and drops the
        // in-flight batch + history. MainPage matches the VM lifetime; it's the root
        // ShellContent (not a pushable route), so Shell never instantiates it twice.
        builder.Services.AddSingleton<GeneratorViewModel>();
        // The gallery detail page reads the live generator state through this narrow facet so
        // "Use as input" can refuse before navigating. Same instance — never a second VM.
        builder.Services.AddSingleton<IInputImageTarget>(sp => sp.GetRequiredService<GeneratorViewModel>());
        builder.Services.AddTransient<GalleryViewModel>();
        builder.Services.AddTransient<GalleryItemDetailViewModel>();
        builder.Services.AddTransient<IdeogramStructureEditorViewModel>();
        // Singleton so the mutation run state (seed, count, axis, slot-tag edits) survives a
        // round-trip to MainPage and back — re-initialized only when a genuinely new base loads
        // (same-base detection in InitializeFrom). The page stays transient and binds this one VM.
        builder.Services.AddSingleton<MutationEngineViewModel>();
        // Singleton so an in-progress idea + status survive a round-trip to MainPage and back; the
        // page stays transient and binds this one VM (mirrors MutationEngineViewModel above).
        builder.Services.AddSingleton<IdeaToPromptViewModel>();

        // 4) Register MainPage so it (and its constructor) can be injected. See the
        //    Singleton rationale above the GeneratorViewModel registration.
        builder.Services.AddSingleton<MainPage>();
        builder.Services.AddTransient<GalleryPage>();
        builder.Services.AddTransient<GalleryItemDetailPage>();
        builder.Services.AddTransient<IdeogramStructureEditorPage>();
        builder.Services.AddTransient<MutationEnginePage>();
        builder.Services.AddTransient<IdeaToPromptPage>();
        // SettingsPage binds the singleton GeneratorViewModel (tokens drive IsValid there);
        // the page itself is cheap to rebuild per navigation.
        builder.Services.AddTransient<SettingsPage>();

        var app = builder.Build();

        // Apply the persisted output-folder setting before any save/gallery use, independent of
        // VM init order. CrashLogger already configured app.log against the fixed default above —
        // intended: the log stays anchored regardless of this setting.
        var savedOutputFolder = app.Services.GetRequiredService<IUiStateStore>().LoadOutputFolder();
        Shared.Constants.OutputPaths.SetRootOverride(savedOutputFolder);

        return app;
    }
}
