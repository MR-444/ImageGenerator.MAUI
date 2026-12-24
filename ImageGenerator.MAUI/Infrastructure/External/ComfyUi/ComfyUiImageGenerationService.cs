using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ImageGenerator.MAUI.Core.Application.Interfaces;
using ImageGenerator.MAUI.Core.Domain.ComfyUi;
using ImageGenerator.MAUI.Core.Domain.Descriptors;
using ImageGenerator.MAUI.Core.Domain.Entities;
using ImageGenerator.MAUI.Core.Domain.ValueObjects;
using ImageGenerator.MAUI.Core.Domain.ValueObjects.ComfyUi;
using ImageGenerator.MAUI.Infrastructure.Imaging;
using ImageGenerator.MAUI.Infrastructure.Interfaces;
using ImageGenerator.MAUI.Shared.Constants;
using Microsoft.Extensions.Logging;

namespace ImageGenerator.MAUI.Infrastructure.External.ComfyUi;

/// <summary>
/// Talks to a user-operated ComfyUI instance over its built-in HTTP API: loads the workflow
/// template named by the model id, patches it (ComfyUiWorkflowPatcher), queues it via
/// POST /prompt, polls GET /history/{id} until terminal, and downloads the first
/// SaveImage output via GET /view. Create→poll shape mirrors Replicate; error/cancel
/// conventions mirror PollinationsImageGenerationService. No token — the server is the
/// user's own machine; the base URL comes from IUiStateStore per request.
/// </summary>
public sealed class ComfyUiImageGenerationService : IImageGenerationService
{
    internal const string HttpClientName = "comfyui";

    // No retry policy on this one: the reachability probe must give up fast.
    internal const string ProbeHttpClientName = "comfyui-probe";

    internal static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);

    // A real PNG out of a sampler is always tens of KB; anything smaller is an error body.
    private const int MinValidImageBytes = 1000;

    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(2);
    // Generous: the GPU run itself is 30-120s, but the server queue may hold earlier jobs.
    private static readonly TimeSpan DefaultMaxPollDuration = TimeSpan.FromMinutes(10);
    // The user's ct is already canceled when the cancel-notify runs, so it gets its own
    // budget — short, because a dead host must not hang the cancel path (the shared
    // resilience pipeline would allow minutes).
    private static readonly TimeSpan CancelNotifyTimeout = TimeSpan.FromSeconds(5);
    // WS connect budget: a proxied/blocked setup must degrade to polling fast, not stall the job.
    private static readonly TimeSpan WsConnectTimeout = TimeSpan.FromSeconds(15);
    // Upper bound for POST /prompt, which does not run on the user's token (see QueuePromptAsync).
    private static readonly TimeSpan DefaultQueueTimeout = TimeSpan.FromMinutes(3);
    // How long a canceled job still waits for POST /prompt to answer with the prompt id.
    private static readonly TimeSpan DefaultQueueCancelGrace = TimeSpan.FromSeconds(5);
    // Least time a GET /history gets, so the last check at the deadline can still be answered.
    private static readonly TimeSpan MinHistoryRequestTimeout = TimeSpan.FromSeconds(15);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IModelDescriptorRegistry _registry;
    private readonly IUiStateStore _uiStateStore;
    private readonly IComfyUiAuthStore _authStore;
    private readonly ILogger<ComfyUiImageGenerationService> _logger;
    private readonly string _workflowsDirectory;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _maxPollDuration;
    private readonly Func<IComfyUiSocket> _socketFactory;
    private readonly TimeSpan _queueTimeout;
    private readonly TimeSpan _queueCancelGrace;

    public ComfyUiImageGenerationService(
        IHttpClientFactory httpClientFactory,
        IModelDescriptorRegistry registry,
        IUiStateStore uiStateStore,
        IComfyUiAuthStore authStore,
        ILogger<ComfyUiImageGenerationService> logger,
        string? workflowsDirectoryOverride = null,
        TimeSpan? pollInterval = null,
        TimeSpan? maxPollDuration = null,
        Func<IComfyUiSocket>? socketFactory = null,
        TimeSpan? queueTimeout = null,
        TimeSpan? queueCancelGrace = null)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _uiStateStore = uiStateStore ?? throw new ArgumentNullException(nameof(uiStateStore));
        _authStore = authStore ?? throw new ArgumentNullException(nameof(authStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _workflowsDirectory = workflowsDirectoryOverride ?? OutputPaths.ComfyWorkflowsDirectory;
        _pollInterval = pollInterval ?? DefaultPollInterval;
        _maxPollDuration = maxPollDuration ?? DefaultMaxPollDuration;
        _socketFactory = socketFactory ?? (() => new ClientWebSocketComfyUiSocket());
        _queueTimeout = queueTimeout ?? DefaultQueueTimeout;
        _queueCancelGrace = queueCancelGrace ?? DefaultQueueCancelGrace;
    }

    public async Task<GeneratedImage> GenerateImageAsync(
        ImageGenerationParameters parameters,
        CancellationToken cancellationToken = default,
        IProgress<JobProgress>? progress = null)
    {
        try
        {
            if (_registry.PayloadFor(parameters.Model).Build(parameters) is not ComfyUiRequest request)
            {
                _logger.LogError("ComfyUI descriptor mismatch Model={Model}", parameters.Model);
                return Fail($"ComfyUI descriptor for '{parameters.Model}' did not return a ComfyUiRequest payload.");
            }

            if (ResolveTemplatePath(request.WorkflowName) is not { } templatePath)
            {
                return Fail($"'{request.WorkflowName}' is not a valid workflow name.");
            }
            if (!File.Exists(templatePath))
            {
                return Fail(
                    $"Workflow '{request.WorkflowName}.json' not found in {_workflowsDirectory}. "
                    + "Export it from ComfyUI via Workflow > Export (API).");
            }
            var template = await File.ReadAllTextAsync(templatePath, cancellationToken);
            var useSageAttention = _uiStateStore.LoadUseSageAttention();

            // A LoadImage-bearing workflow (img2img / upscale) needs its source image uploaded
            // BEFORE patching, so the stored server-side name can be written into the graph.
            // The missing-image check runs first — no HTTP happens for an unusable request.
            var needsInputImage = ComfyUiWorkflowPatcher.HasLoadImageNode(template);
            if (needsInputImage && request.InputImagesBase64.Count == 0)
            {
                return Fail(
                    $"Workflow '{request.WorkflowName}' has a LoadImage input and needs a source "
                    + "image — add one in the Input Image card (e.g. via 'Use as input' on a "
                    + "gallery image).");
            }

            // Reduced to what this server takes before anything touches the network, so an image
            // that cannot be sent is reported without a probe or an upload.
            var inputImages = new List<byte[]>();
            if (needsInputImage)
            {
                for (var i = 0; i < request.InputImagesBase64.Count; i++)
                {
                    var prepared = await ImagePayloadNormalizer.PrepareBase64Async(
                        request.InputImagesBase64[i], ImagePayloadLimits.ComfyUiInput, cancellationToken);
                    if (prepared.Bytes is null)
                    {
                        _logger.LogError("ComfyUI input image {Index} unusable Reason={Reason}", i + 1, prepared.Error);
                        return Fail(request.InputImagesBase64.Count == 1
                            ? $"The input image cannot be sent: {prepared.Error}"
                            : $"Input image {i + 1} cannot be sent: {prepared.Error}");
                    }
                    if (prepared.Note is { } note)
                    {
                        _logger.LogInformation("ComfyUI input image {Index} re-encoded {Change}", i + 1, note);
                    }
                    inputImages.Add(prepared.Bytes);
                }
            }

            if (inputImages.Count > 1 && Ideogram46ReferenceBudget.Applies(template))
            {
                var fitted = await Ideogram46ReferenceBudget.FitAsync(inputImages, cancellationToken);
                if (fitted.Error is not null) return Fail(fitted.Error);
                if (fitted.Note is { } budgetNote)
                {
                    _logger.LogInformation("ComfyUI references scaled down to fit {Change}", budgetNote);
                }
                inputImages = [.. fitted.Images];
            }

            var baseUrl = ModelConstants.ComfyUi.ResolveBaseUrl(_uiStateStore.LoadComfyUiBaseUrl());
            if (!ServerUrl.TryParse(baseUrl, out var baseUri))
            {
                return Fail(
                    $"The ComfyUI server URL '{baseUrl}' is not a valid http(s) URL — it must start with "
                    + "http:// or https://. Fix it in the ComfyUI server setting.");
            }

            // Re-read per run like the base URL — a header edit applies to the next job
            // without a restart. Empty = LAN setup, no header (Apply no-ops).
            var authHeader = await _authStore.LoadAsync();

            // Runs right before the first real request (the upload, or else the queue), so a
            // workflow the patcher rejects is still reported without touching the server.
            // Against a host that is down, the generation client's retry policy would spend
            // minutes on connect timeouts.
            async Task<GeneratedImage?> FailIfUnreachableAsync() =>
                await ProbeServerAsync(baseUri, authHeader, cancellationToken) is { } reason
                    ? Fail($"ComfyUI at {baseUrl} is not reachable ({reason}). Is the server running?")
                    : null;

            using var httpClient = _httpClientFactory.CreateClient(HttpClientName);
            ComfyUiAuthHeader.Apply(httpClient, authHeader);

            var inputImageNames = new List<string>();
            if (needsInputImage)
            {
                if (await FailIfUnreachableAsync() is { } unreachable) return unreachable;
                foreach (var imageBytes in inputImages)
                {
                    var upload = await UploadInputImageAsync(httpClient, baseUri, imageBytes, cancellationToken);
                    if (upload.Error is not null) return Fail(upload.Error);
                    inputImageNames.Add(upload.Name!);
                }
            }

            ComfyUiPatchResult patched;
            try
            {
                patched = ComfyUiWorkflowPatcher.Patch(
                    template, request, useSageAttention: useSageAttention,
                    inputImageNames: inputImageNames);
            }
            catch (Exception ex) when (ex is InvalidOperationException or JsonException)
            {
                _logger.LogError(ex, "ComfyUI patch failed Workflow={Workflow}", request.WorkflowName);
                LogBenchmark(
                    request.WorkflowName, promptId: null, useSageAttention,
                    coveredLoaderCount: 0, outcome: "patch_error", queueToCompleteMs: null);
                return Fail(ex is JsonException
                    ? $"Workflow '{request.WorkflowName}.json' is not valid JSON: {ex.Message}"
                    : ex.Message);
            }
            _logger.LogInformation(
                "ComfyUI patched Workflow={Workflow} Target={Target} SeedNodes={SeedNodes} SageNodes={SageNodes}",
                request.WorkflowName, patched.PromptTargetDescription, string.Join(",", patched.SeedNodeIds),
                string.Join(",", patched.SageAttentionNodeIds));

            if (!needsInputImage && await FailIfUnreachableAsync() is { } unreachableBeforeQueue)
                return unreachableBeforeQueue;

            // The ws connection must exist with the SAME clientId BEFORE the prompt is queued,
            // or the server's early events (execution_start, first progress) are lost.
            var clientId = Guid.NewGuid().ToString("N");
            await using var socket = await TryConnectSocketAsync(baseUri, clientId, authHeader, cancellationToken);

            var benchmark = Stopwatch.StartNew();
            var promptId = await QueuePromptAsync(httpClient, baseUri, patched.GraphJson, clientId, cancellationToken);
            if (promptId.Error is not null)
            {
                benchmark.Stop();
                LogBenchmark(
                    request.WorkflowName, promptId: null, useSageAttention,
                    patched.SageAttentionLoaderIds.Count, "queue_error", benchmark.ElapsedMilliseconds);
                cancellationToken.ThrowIfCancellationRequested();
                return Fail(promptId.Error);
            }

            // The HttpClient/Polly per-request logging is blackholed below Warning
            // (CrashLogger) — these two INFO lines carry the run timeline instead.
            _logger.LogInformation("ComfyUI queued PromptId={PromptId}", promptId.Value);

            // One deadline for the ws wait and the polling together. Monotonic, so a clock
            // correction cannot move it.
            var deadline = Environment.TickCount64 + (long)_maxPollDuration.TotalMilliseconds;

            try
            {
                // Canceled while POST /prompt was in flight: the server has the job by now.
                cancellationToken.ThrowIfCancellationRequested();

                // Live progress + completion signal; on any ws failure this returns silently
                // and the poll below carries the job exactly as before.
                if (socket is not null)
                {
                    await WaitViaWebSocketAsync(socket, promptId.Value!, progress, deadline, cancellationToken);
                }

                // First iteration returns immediately when the ws saw completion; otherwise
                // this is the 2 s polling fallback for whatever time is left.
                var entry = await PollHistoryAsync(httpClient, baseUri, promptId.Value!, deadline, cancellationToken);
                benchmark.Stop();

                if (entry.Status?.StatusStr == "error"
                    || entry.Status is { Completed: false, StatusStr: not null })
                {
                    LogBenchmark(
                        request.WorkflowName, promptId.Value, useSageAttention,
                        patched.SageAttentionLoaderIds.Count, "error", benchmark.ElapsedMilliseconds);
                    var detail = ExtractExecutionError(entry.Status);
                    _logger.LogError("ComfyUI execution failed PromptId={PromptId} Detail={Detail}", promptId.Value, detail);
                    return Fail($"ComfyUI workflow failed: {Truncate(detail)}");
                }

                LogBenchmark(
                    request.WorkflowName, promptId.Value, useSageAttention,
                    patched.SageAttentionLoaderIds.Count, "success", benchmark.ElapsedMilliseconds);

                var image = (entry.Outputs?.Values ?? Enumerable.Empty<ComfyUiNodeOutput>())
                    .SelectMany(o => o.Images ?? [])
                    .Where(i => !string.IsNullOrEmpty(i.Filename))
                    // SaveImage emits "output"; PreviewImage emits "temp" — prefer the saved one.
                    .OrderBy(i => i.Type == "output" ? 0 : 1)
                    .FirstOrDefault();
                if (image is null)
                {
                    return Fail("ComfyUI completed but produced no output images — does the workflow contain a SaveImage node?");
                }

                _logger.LogInformation(
                    "ComfyUI finished PromptId={PromptId}, downloading {Filename}", promptId.Value, image.Filename);

                var bytes = await DownloadImageAsync(httpClient, baseUri, image, cancellationToken);
                if (bytes.Length < MinValidImageBytes)
                {
                    _logger.LogError("ComfyUI undersized image Bytes={Bytes} File={File}", bytes.Length, image.Filename);
                    return Fail($"ComfyUI returned an undersized response ({bytes.Length} bytes) for '{image.Filename}'.");
                }

                return new GeneratedImage
                {
                    Message = $"Image generated by ComfyUI workflow '{request.WorkflowName}'.",
                    ImageData = bytes,
                    AspectRatioApplied = patched.AspectRatioApplied
                };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The prompt is queued (or rendering) server-side — tell the server to stop
                // instead of letting it finish a render nobody will collect.
                await TryCancelServerJobAsync(httpClient, baseUri, promptId.Value!);
                return Fail("Image generation was canceled.");
            }
        }
        catch (OperationCanceledException)
        {
            // Canceled before the server confirmed a prompt id, so there is no job to name in a
            // server-side cancel. Once the id is known, the nested catch above notifies the
            // server first.
            return Fail("Image generation was canceled.");
        }
        catch (TimeoutException ex)
        {
            return Fail(ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ComfyUiImageGenerationService.GenerateImageAsync threw Model={Model}", parameters.Model);
            return Fail(FormatError(ex));
        }
    }

    /// <summary>
    /// The template file for a workflow name, or null when the name is not a plain file name
    /// inside the workflows folder.
    /// </summary>
    private string? ResolveTemplatePath(string workflowName)
    {
        if (workflowName.AsSpan().ContainsAny('/', '\\', '\0')) return null;

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_workflowsDirectory))
                   + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(root, workflowName + ".json"));
        return path.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? path : null;
    }

    private void LogBenchmark(
        string workflow,
        string? promptId,
        bool sageRequested,
        int coveredLoaderCount,
        string outcome,
        long? queueToCompleteMs)
    {
        _logger.LogInformation(
            "ComfyUI benchmark Workflow={Workflow} PromptId={PromptId} "
            + "SageRequested={SageRequested} SageApplied={SageApplied} "
            + "CoveredLoaderCount={CoveredLoaderCount} Outcome={Outcome} "
            + "QueueToCompleteMs={QueueToCompleteMs}",
            workflow,
            promptId ?? "(not queued)",
            sageRequested,
            sageRequested && coveredLoaderCount > 0,
            coveredLoaderCount,
            outcome,
            queueToCompleteMs);
    }

    /// <summary>
    /// Uploads the source image for a LoadImage-bearing workflow: multipart POST /upload/image
    /// (type=input, overwrite=true — same call the browser UI makes). Returns the stored
    /// server-side name, prefixed with the subfolder when the server put it in one, which is
    /// exactly the string a LoadImage node's image input resolves.
    /// </summary>
    private async Task<(string? Name, string? Error)> UploadInputImageAsync(
        HttpClient httpClient, Uri baseUri, byte[] imageBytes, CancellationToken ct)
    {
        // The normalizer hands over a PNG or a JPEG; the name and type say which, so the file
        // on the server is what it claims to be.
        var (extension, mediaType) = ImagePayloadNormalizer.IsJpeg(imageBytes)
            ? ("jpg", "image/jpeg")
            : ("png", "image/png");

        // Unique per run: a fixed name + overwrite would race concurrent jobs on the server.
        var fileName = $"emberforge_{Guid.NewGuid():N}.{extension}";
        using var content = new MultipartFormDataContent();
        var imageContent = new ByteArrayContent(imageBytes);
        imageContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(mediaType);
        content.Add(imageContent, "image", fileName);
        content.Add(new StringContent("input"), "type");
        content.Add(new StringContent("true"), "overwrite");

        using var response = await httpClient.PostAsync(new Uri(baseUri, "upload/image"), content, ct);
        var body = await ReadBodySafeAsync(response, ct);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError(
                "ComfyUI HTTP {StatusCode} {Status} on POST /upload/image Body={Body}",
                (int)response.StatusCode, response.StatusCode, body);
            return (null, $"ComfyUI HTTP {(int)response.StatusCode} {response.StatusCode} uploading the input image: {Truncate(body)}");
        }

        var parsed = TryDeserialize<ComfyUiUploadResponse>(body);
        if (string.IsNullOrEmpty(parsed?.Name))
        {
            _logger.LogError("ComfyUI POST /upload/image returned no name Body={Body}", body);
            return (null, $"ComfyUI accepted the input image but returned no stored name: {Truncate(body)}");
        }

        var storedName = string.IsNullOrEmpty(parsed.Subfolder)
            ? parsed.Name
            : $"{parsed.Subfolder}/{parsed.Name}";
        _logger.LogInformation("ComfyUI input image uploaded Name={Name}", storedName);
        return (storedName, null);
    }

    /// <summary>
    /// Queues the graph. The request does not run on the user's token: a cancel that aborted it
    /// after the server accepted the job would lose the prompt id and leave the render running.
    /// A cancel instead shortens the wait to <see cref="_queueCancelGrace"/>; the caller then
    /// cancels the job by its id. Without a cancel, <see cref="_queueTimeout"/> bounds the call.
    /// </summary>
    private async Task<(string? Value, string? Error)> QueuePromptAsync(
        HttpClient httpClient, Uri baseUri, string graphJson, string clientId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var queueCts = new CancellationTokenSource(_queueTimeout);
        using var onCancel = ct.Register(() => queueCts.CancelAfter(_queueCancelGrace));
        try
        {
            return await SendPromptAsync(httpClient, baseUri, graphJson, clientId, queueCts.Token);
        }
        catch (Exception ex) when (ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "ComfyUI canceled while queueing, no prompt id received — a job may still run on the server");
            throw new OperationCanceledException(ct);
        }
        catch (OperationCanceledException ex)
        {
            throw new TimeoutException(
                "ComfyUI did not answer the queue request in time — the job may still have been queued on the server.", ex);
        }
    }

    private async Task<(string? Value, string? Error)> SendPromptAsync(
        HttpClient httpClient, Uri baseUri, string graphJson, string clientId, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["prompt"] = JsonNode.Parse(graphJson),
            // Same id the ws connected with — that is what routes the progress events to us.
            ["client_id"] = clientId
        };
        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await httpClient.PostAsync(new Uri(baseUri, "prompt"), content, ct);

        var responseBody = await ReadBodySafeAsync(response, ct);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError(
                "ComfyUI HTTP {StatusCode} {Status} on POST /prompt Body={Body}",
                (int)response.StatusCode, response.StatusCode, responseBody);
            return (null, $"ComfyUI HTTP {(int)response.StatusCode} {response.StatusCode}: {Truncate(ExtractValidationError(responseBody))}");
        }

        var parsed = TryDeserialize<ComfyUiPromptResponse>(responseBody);
        if (string.IsNullOrEmpty(parsed?.PromptId))
        {
            _logger.LogError("ComfyUI POST /prompt returned no prompt_id Body={Body}", responseBody);
            return (null, $"ComfyUI accepted the request but returned no prompt id: {Truncate(responseBody)}");
        }
        return (parsed.PromptId, null);
    }

    /// <summary>
    /// One GET /system_stats within <see cref="ProbeTimeout"/>, no retries. Null when the server
    /// answered at all: any status counts, since the real request reports auth or proxy errors
    /// better. Otherwise a short reason. A cancel by the user still throws.
    /// </summary>
    private async Task<string?> ProbeServerAsync(Uri baseUri, string? authHeader, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(ProbeTimeout);
        try
        {
            using var client = _httpClientFactory.CreateClient(ProbeHttpClientName);
            ComfyUiAuthHeader.Apply(client, authHeader);
            using var response = await client.GetAsync(
                new Uri(baseUri, "system_stats"), HttpCompletionOption.ResponseHeadersRead, cts.Token);
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("ComfyUI probe timed out after {Seconds} s BaseUrl={BaseUrl}",
                ProbeTimeout.TotalSeconds, baseUri);
            return $"no answer within {ProbeTimeout.TotalSeconds:0} s";
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "ComfyUI probe failed BaseUrl={BaseUrl}", baseUri);
            return ex.InnerException?.Message ?? ex.Message;
        }
    }

    /// <summary>
    /// Opens the progress WebSocket (ws(s)://host/ws?clientId=…) with a short connect budget.
    /// Null on any failure — the caller silently degrades to /history polling, so proxied or
    /// ws-blocked setups keep working.
    /// </summary>
    private async Task<IComfyUiSocket?> TryConnectSocketAsync(
        Uri baseUri, string clientId, string? authHeader, CancellationToken ct)
    {
        var socket = _socketFactory();
        try
        {
            // Resolve "ws" relative to the base like the HTTP endpoints do, then flip the scheme.
            var wsUri = new UriBuilder(new Uri(baseUri, "ws"))
            {
                Scheme = baseUri.Scheme == Uri.UriSchemeHttps ? "wss" : "ws",
                Query = "clientId=" + clientId
            }.Uri;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(WsConnectTimeout);
            await socket.ConnectAsync(wsUri, authHeader, timeoutCts.Token);

            _logger.LogInformation("ComfyUI ws connected ClientId={ClientId}", clientId);
            return socket;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await socket.DisposeAsync();
            throw;
        }
        catch (Exception ex)
        {
            await socket.DisposeAsync();
            _logger.LogWarning(ex, "ComfyUI ws unavailable — falling back to polling");
            return null;
        }
    }

    /// <summary>
    /// Consumes ws events until OUR prompt completes or fails (history carries the outcome
    /// either way — the caller's /history fetch handles both), reporting sampler progress
    /// along the way. Every event is filtered by prompt id: clientId routing should already
    /// isolate us, but a browser tab on the same server must never confuse the app. Returns
    /// normally on any socket failure so the caller falls back to polling, and at the deadline
    /// so the caller checks /history once: the completion event may have been lost.
    /// </summary>
    private async Task WaitViaWebSocketAsync(
        IComfyUiSocket socket, string promptId, IProgress<JobProgress>? progress, long deadline, CancellationToken ct)
    {
        try
        {
            // The deadline shared with the poll loop, enforced on the receive calls.
            using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadlineCts.CancelAfter(RemainingUntil(deadline));

            while (true)
            {
                string? message;
                try
                {
                    message = await socket.ReceiveTextAsync(deadlineCts.Token);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception) when (deadlineCts.IsCancellationRequested)
                {
                    _logger.LogWarning("ComfyUI ws reported no completion before the deadline — checking /history once");
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "ComfyUI ws connection error — falling back to polling");
                    return;
                }

                if (message is null)
                {
                    _logger.LogWarning("ComfyUI ws closed by server — falling back to polling");
                    return;
                }

                // Isolate parsing: one unhandled/malformed event must NEVER kill the progress stream
                try
                {
                    var ev = ComfyUiWsEvent.TryParse(message);

                    // Terminal events: prompt finished or failed -> exit to let PollHistoryAsync handle outcome
                    if (ev is ComfyUiWsEvent.Completed c && c.PromptId == promptId
                        || ev is ComfyUiWsEvent.Failed f && f.PromptId == promptId)
                    {
                        return;
                    }

                    switch (ev)
                    {
                        case ComfyUiWsEvent.ExecutionStart start when start.PromptId == promptId || start.PromptId is null:
                            progress?.Report(new JobProgress("Rendering…"));
                            break;

                        case ComfyUiWsEvent.Progress step when step.PromptId == promptId || step.PromptId is null:
                            progress?.Report(new JobProgress(
                                $"Rendering… {step.Value}/{step.Max}",
                                step.Max > 0 ? (double)step.Value / step.Max : null));
                            break;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Ignored unparseable ComfyUI ws message");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // user cancel — the caller's cancel path notifies the server
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ComfyUI ws receive failed — falling back to polling");
        }
    }

    /// <summary>Time left until an <see cref="Environment.TickCount64"/> deadline, never negative.</summary>
    private static TimeSpan RemainingUntil(long deadline) =>
        TimeSpan.FromMilliseconds(Math.Max(0, deadline - Environment.TickCount64));

    private string PollTimeoutMessage() =>
        $"ComfyUI did not finish within {_maxPollDuration.TotalMinutes:0} minutes — "
        + "the job may still be queued behind others on the server.";

    /// <summary>
    /// Best-effort server-side cancel, mirroring what ComfyUI's own UI cancel button does:
    /// POST /queue {"delete":[id]} drops the prompt if it is still pending, then — only when
    /// GET /queue shows OUR prompt as the one currently executing — POST /interrupt stops the
    /// render. The running-check matters because /interrupt is GLOBAL: a blind interrupt
    /// would kill whatever is rendering, including a job the user started from the ComfyUI
    /// browser UI while ours sat in the queue. Never throws — the user already canceled, and
    /// a second error on top of that helps nobody.
    /// </summary>
    private async Task TryCancelServerJobAsync(HttpClient httpClient, Uri baseUri, string promptId)
    {
        try
        {
            using var cts = new CancellationTokenSource(CancelNotifyTimeout);

            var deleteBody = new JsonObject { ["delete"] = new JsonArray(promptId) };
            using var deleteContent = new StringContent(deleteBody.ToJsonString(), Encoding.UTF8, "application/json");
            using var deleteResponse = await httpClient.PostAsync(new Uri(baseUri, "queue"), deleteContent, cts.Token);
            _logger.LogInformation(
                "ComfyUI cancel: dequeue requested PromptId={PromptId} (HTTP {StatusCode})",
                promptId, (int)deleteResponse.StatusCode);

            using var queueResponse = await httpClient.GetAsync(new Uri(baseUri, "queue"), cts.Token);
            queueResponse.EnsureSuccessStatusCode();
            await using var stream = await queueResponse.Content.ReadAsStreamAsync(cts.Token);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token);

            if (!IsPromptRunning(doc, promptId))
            {
                _logger.LogInformation(
                    "ComfyUI cancel: PromptId={PromptId} is not the running job — nothing to interrupt", promptId);
                return;
            }

            using var interruptResponse = await httpClient.PostAsync(
                new Uri(baseUri, "interrupt"), content: null, cts.Token);
            _logger.LogInformation(
                "ComfyUI cancel: interrupted running PromptId={PromptId} (HTTP {StatusCode})",
                promptId, (int)interruptResponse.StatusCode);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ComfyUI cancel notify failed PromptId={PromptId}", promptId);
        }
    }

    /// <summary>GET /queue's queue_running entries are arrays whose index [1] is the prompt id.</summary>
    private static bool IsPromptRunning(JsonDocument queueDoc, string promptId) =>
        queueDoc.RootElement.ValueKind == JsonValueKind.Object
        && queueDoc.RootElement.TryGetProperty("queue_running", out var running)
        && running.ValueKind == JsonValueKind.Array
        && running.EnumerateArray().Any(entry =>
            entry.ValueKind == JsonValueKind.Array
            && entry.GetArrayLength() > 1
            && entry[1].ValueKind == JsonValueKind.String
            && entry[1].GetString() == promptId);

    /// <summary>
    /// Polls until the job is in the history or the deadline passes. Always checks at least once,
    /// even past the deadline, so a job that finished while its ws events were lost is collected.
    /// </summary>
    private async Task<ComfyUiHistoryEntry> PollHistoryAsync(
        HttpClient httpClient, Uri baseUri, string promptId, long deadline, CancellationToken ct)
    {
        var historyUri = new Uri(baseUri, $"history/{Uri.EscapeDataString(promptId)}");

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (await FetchHistoryEntryAsync(httpClient, historyUri, promptId, deadline, ct) is { } entry)
            {
                return entry;
            }

            var remaining = RemainingUntil(deadline);
            if (remaining == TimeSpan.Zero)
            {
                throw new TimeoutException(PollTimeoutMessage());
            }
            await Task.Delay(remaining < _pollInterval ? remaining : _pollInterval, ct);
        }
    }

    /// <summary>One GET /history/{id}; null while the job is not in the history yet.</summary>
    private async Task<ComfyUiHistoryEntry?> FetchHistoryEntryAsync(
        HttpClient httpClient, Uri historyUri, string promptId, long deadline, CancellationToken ct)
    {
        var remaining = RemainingUntil(deadline);
        using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        requestCts.CancelAfter(remaining > MinHistoryRequestTimeout ? remaining : MinHistoryRequestTimeout);
        try
        {
            using var response = await httpClient.GetAsync(historyUri, requestCts.Token);
            var body = await ReadBodySafeAsync(response, requestCts.Token);
            if (!response.IsSuccessStatusCode)
            {
                // Transient server hiccup — log and keep polling until the deadline.
                _logger.LogWarning(
                    "ComfyUI HTTP {StatusCode} on GET /history/{PromptId}", (int)response.StatusCode, promptId);
                return null;
            }

            return TryDeserialize<Dictionary<string, ComfyUiHistoryEntry>>(body)?.GetValueOrDefault(promptId);
        }
        catch (OperationCanceledException) when (requestCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException(PollTimeoutMessage());
        }
    }

    private static async Task<byte[]> DownloadImageAsync(
        HttpClient httpClient, Uri baseUri, ComfyUiImageRef image, CancellationToken ct)
    {
        var viewUri = new Uri(baseUri,
            $"view?filename={Uri.EscapeDataString(image.Filename!)}"
            + $"&subfolder={Uri.EscapeDataString(image.Subfolder ?? string.Empty)}"
            + $"&type={Uri.EscapeDataString(image.Type ?? "output")}");
        using var response = await httpClient.GetAsync(viewUri, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    /// <summary>400 bodies carry {"error":{message},"node_errors":{...}} — surface the message
    /// plus the node errors compactly; fall back to the raw body.</summary>
    private static string ExtractValidationError(string body)
    {
        var envelope = TryDeserialize<ComfyUiErrorEnvelope>(body);
        if (envelope?.Error?.Message is not { Length: > 0 } message) return body;

        var nodeErrors = envelope.NodeErrors is { ValueKind: JsonValueKind.Object } ne
                         && ne.EnumerateObject().Any()
            ? $" Node errors: {ne.GetRawText()}"
            : string.Empty;
        return message + nodeErrors;
    }

    private static string ExtractExecutionError(ComfyUiHistoryStatus? status)
    {
        if (status?.Messages is not { ValueKind: JsonValueKind.Array } messages)
        {
            return status?.StatusStr ?? "unknown error";
        }

        // messages = [["execution_error", {exception_message, node_type, ...}], ...] — pick the
        // exception_message when present, otherwise hand back the raw entry.
        foreach (var entry in messages.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Array || entry.GetArrayLength() < 2) continue;
            if (entry[0].GetString() != "execution_error") continue;

            var detail = entry[1];
            if (detail.ValueKind == JsonValueKind.Object
                && detail.TryGetProperty("exception_message", out var msg)
                && msg.GetString() is { Length: > 0 } text)
            {
                var nodeType = detail.TryGetProperty("node_type", out var nt) ? nt.GetString() : null;
                return nodeType is null ? text : $"{nodeType}: {text}";
            }
            return detail.GetRawText();
        }
        return status.StatusStr ?? "unknown error";
    }

    private static T? TryDeserialize<T>(string json) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(json); }
        catch (JsonException) { return null; }
    }

    private static async Task<string> ReadBodySafeAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            return string.IsNullOrWhiteSpace(body) ? "(no body)" : body;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"(body read failed: {ex.Message})";
        }
    }

    private static string Truncate(string text) =>
        text.Length > 500 ? text[..500] + "…" : text;

    private static string FormatError(Exception ex)
    {
        var deepest = ex.GetBaseException();
        return deepest.Message == ex.Message
            ? $"An error occurred: {ex.Message}"
            : $"An error occurred: {ex.Message} ({deepest.Message})";
    }

    private static GeneratedImage Fail(string message) => new() { Message = message, ImageData = null };
}
