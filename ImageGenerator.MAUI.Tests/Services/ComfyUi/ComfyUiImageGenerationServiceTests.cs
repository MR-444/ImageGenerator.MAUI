using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using ImageGenerator.MAUI.Core.Domain.Descriptors;
using ImageGenerator.MAUI.Core.Domain.Entities;
using ImageGenerator.MAUI.Infrastructure.External.ComfyUi;
using ImageGenerator.MAUI.Infrastructure.Interfaces;
using ImageGenerator.MAUI.Tests.TestSupport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Moq.Protected;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Processing;

namespace ImageGenerator.MAUI.Tests.Services.ComfyUi;

public sealed class ComfyUiImageGenerationServiceTests : IDisposable
{
    private const string PromptId = "abc-123";

    private const string Template =
        """
        {
          "4":   { "class_type": "CheckpointLoaderSimple", "inputs": { "ckpt_name": "baked.safetensors" } },
          "6":   { "class_type": "CLIPTextEncode", "inputs": { "text": "old" } },
          "10":  { "class_type": "ModelConsumer", "inputs": { "model": ["4", 0] } },
          "165": { "class_type": "RandomNoise", "inputs": { "noise_seed": 1 } },
          "179": { "class_type": "Ideogram4PromptBuilderKJ",
                   "inputs": { "import_json": "", "import_mode": "when empty" } }
        }
        """;

    private readonly Mock<HttpMessageHandler> _handler = new(MockBehavior.Loose);
    private readonly Mock<IUiStateStore> _uiState = new();
    private readonly Mock<IComfyUiAuthStore> _authStore = new();
    private readonly List<HttpRequestMessage> _requests = [];
    private readonly List<string> _requestBodies = [];
    // The file part of each POST /upload/image, read as bytes: the string bodies above mangle binary.
    private readonly List<(byte[] Bytes, string? FileName, string? MediaType)> _uploads = [];
    private readonly ListLogger<ComfyUiImageGenerationService> _logger = new();
    private readonly string _workflowDir;
    private readonly ComfyUiImageGenerationService _service;

    // Routed per request path; tests override the entries they care about.
    private Func<HttpResponseMessage> _promptResponse = PromptOk;
    private readonly Queue<Func<HttpResponseMessage>> _historyResponses = new();
    private Func<HttpResponseMessage> _viewResponse = ViewOk;
    private Func<HttpResponseMessage> _queueResponse = QueueEmpty;
    private Func<HttpResponseMessage> _queueDeleteResponse = () => Json("{}");
    // Thrown for GET /system_stats when set: the reachability probe's view of a host that is down.
    private Exception? _probeException;
    private Func<HttpResponseMessage> _probeResponse = () => Json("{}");
    private Func<HttpResponseMessage> _uploadResponse = () =>
        Json("""{ "name": "emberforge_x.png", "subfolder": "", "type": "input" }""");

    public ComfyUiImageGenerationServiceTests()
    {
        _workflowDir = Path.Combine(Path.GetTempPath(), "imggen-comfy-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_workflowDir);
        File.WriteAllText(Path.Combine(_workflowDir, "My Workflow.json"), Template);

        _uiState.Setup(s => s.LoadComfyUiBaseUrl()).Returns("http://test-host:8188");
        _authStore.Setup(s => s.LoadAsync()).ReturnsAsync((string?)null);

        _handler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, _) =>
            {
                _requests.Add(req);
                _requestBodies.Add(req.Content?.ReadAsStringAsync().Result ?? string.Empty);
                if (req.Content is MultipartFormDataContent multipart)
                {
                    var file = multipart.Single(part => part.Headers.ContentDisposition?.Name == "image");
                    _uploads.Add((
                        file.ReadAsByteArrayAsync().Result,
                        file.Headers.ContentDisposition!.FileName,
                        file.Headers.ContentType?.MediaType));
                }
            })
            .ReturnsAsync((HttpRequestMessage req, CancellationToken _) => Route(req));

        _service = new ComfyUiImageGenerationService(
            new StubHttpClientFactory(() => new HttpClient(_handler.Object)),
            ModelDescriptorRegistry.Default(),
            _uiState.Object,
            _authStore.Object,
            _logger,
            workflowsDirectoryOverride: _workflowDir,
            pollInterval: TimeSpan.FromMilliseconds(1),
            maxPollDuration: TimeSpan.FromSeconds(5),
            socketFactory: () => _socket);
    }

    // Default = ws unavailable, so every non-ws test keeps exercising the polling path (and
    // never attempts a real TCP connect to test-host). Ws tests swap in a scripted fake.
    private FakeComfyUiSocket _socket = new() { FailConnect = true };

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => NoopScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));

        private sealed class NoopScope : IDisposable
        {
            public static readonly NoopScope Instance = new();
            public void Dispose() { }
        }
    }

    private sealed class FakeComfyUiSocket : IComfyUiSocket
    {
        private readonly Queue<string?> _messages = new();

        public bool FailConnect { get; init; }
        public Uri? ConnectedUri { get; private set; }
        public string? ConnectedAuthHeader { get; private set; }

        /// <summary>A null entry simulates the server closing the connection.</summary>
        public void Enqueue(params string?[] messages)
        {
            foreach (var m in messages) _messages.Enqueue(m);
        }

        public Task ConnectAsync(Uri uri, string? authorizationHeader, CancellationToken ct)
        {
            if (FailConnect) throw new InvalidOperationException("ws disabled for this test");
            ConnectedUri = uri;
            ConnectedAuthHeader = authorizationHeader;
            return Task.CompletedTask;
        }

        public async Task<string?> ReceiveTextAsync(CancellationToken ct)
        {
            if (_messages.Count > 0) return _messages.Dequeue();
            // Drained: behave like a silent socket — block until the caller's ct fires.
            await Task.Delay(Timeout.Infinite, ct);
            return null;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Progress&lt;T&gt; posts via SynchronizationContext (racy in tests); this reports inline.</summary>
    private sealed class ImmediateProgress : IProgress<ImageGenerator.MAUI.Core.Domain.ValueObjects.JobProgress>
    {
        public List<ImageGenerator.MAUI.Core.Domain.ValueObjects.JobProgress> Reports { get; } = [];
        public void Report(ImageGenerator.MAUI.Core.Domain.ValueObjects.JobProgress value) => Reports.Add(value);
    }

    private static string WsProgress(string promptId, int value, int max) =>
        $$"""{ "type": "progress", "data": { "value": {{value}}, "max": {{max}}, "prompt_id": "{{promptId}}" } }""";

    private static string WsCompleted(string promptId) =>
        $$"""{ "type": "executing", "data": { "node": null, "prompt_id": "{{promptId}}" } }""";

    private static string WsFailed(string promptId) =>
        $$"""{ "type": "execution_error", "data": { "prompt_id": "{{promptId}}" } }""";

    public void Dispose()
    {
        try { Directory.Delete(_workflowDir, recursive: true); } catch { /* best effort */ }
    }

    private HttpResponseMessage Route(HttpRequestMessage req)
    {
        var path = req.RequestUri!.AbsolutePath;
        if (path == "/system_stats") return _probeException is null ? _probeResponse() : throw _probeException;
        if (path == "/upload/image") return _uploadResponse();
        if (path == "/prompt") return _promptResponse();
        if (path.StartsWith("/history/")) return _historyResponses.Count > 0 ? _historyResponses.Dequeue()() : HistoryDone();
        if (path == "/view") return _viewResponse();
        if (path == "/queue") return req.Method == HttpMethod.Get ? _queueResponse() : _queueDeleteResponse();
        if (path == "/interrupt") return new HttpResponseMessage(HttpStatusCode.OK);
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static HttpResponseMessage QueueEmpty() =>
        Json("""{ "queue_running": [], "queue_pending": [] }""");

    private static HttpResponseMessage QueueWithRunning(string promptId) => Json(
        $$"""{ "queue_running": [[0, "{{promptId}}", {}, {}, []]], "queue_pending": [] }""");

    private static HttpResponseMessage PromptOk() => Json($$"""{ "prompt_id": "{{PromptId}}" }""");

    private static HttpResponseMessage HistoryEmpty() => Json("{}");

    private static HttpResponseMessage HistoryDone() => Json(
        $$"""
        {
          "{{PromptId}}": {
            "outputs": {
              "25":  { "images": [ { "filename": "preview.png", "subfolder": "", "type": "temp" } ] },
              "200": { "images": [ { "filename": "Ideogram4_001.png", "subfolder": "2026-06", "type": "output" } ] }
            },
            "status": { "status_str": "success", "completed": true }
          }
        }
        """);

    private static HttpResponseMessage ViewOk() => new()
    {
        StatusCode = HttpStatusCode.OK,
        Content = new ByteArrayContent(new byte[4096])
    };

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) => new()
    {
        StatusCode = status,
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private static ImageGenerationParameters Parameters(bool json = true, string model = "comfyui/My Workflow") => new()
    {
        Model = model,
        Prompt = json ? """{"high_level_description":"x"}""" : "plain prompt",
        UseJsonPrompt = json,
        Seed = 777
    };

    [Fact]
    public async Task SageAttention_Enabled_PostsRuntimePatchAndLogsCoveredLoader()
    {
        _uiState.Setup(s => s.LoadUseSageAttention()).Returns(true);

        var result = await _service.GenerateImageAsync(Parameters());

        result.ImageData.Should().NotBeNull();
        var promptRequestIndex = _requests.FindIndex(r =>
            r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/prompt");
        var graph = JsonNode.Parse(_requestBodies[promptRequestIndex])!["prompt"]!.AsObject();
        var sage = graph.Single(node =>
            node.Value?["class_type"]?.GetValue<string>() == "PathchSageAttentionKJ");

        sage.Value!["inputs"]!["model"]![0]!.GetValue<string>().Should().Be("4");
        sage.Value["inputs"]!["sage_attention"]!.GetValue<string>().Should().Be("auto");
        graph["10"]!["inputs"]!["model"]![0]!.GetValue<string>().Should().Be(sage.Key);
        _logger.Messages.Should().Contain(message =>
            message.Contains("ComfyUI benchmark")
            && message.Contains("SageRequested=True")
            && message.Contains("SageApplied=True")
            && message.Contains("CoveredLoaderCount=1")
            && message.Contains("Outcome=success"));
    }

    [Fact]
    public async Task SageAttention_ExecutionFailure_LogsTaggedErrorWithoutFallback()
    {
        _uiState.Setup(s => s.LoadUseSageAttention()).Returns(true);
        _historyResponses.Enqueue(() => Json(
            $$"""
            {
              "{{PromptId}}": {
                "outputs": {},
                "status": {
                  "status_str": "error", "completed": false,
                  "messages": [ ["execution_error", {
                    "node_type": "PathchSageAttentionKJ",
                    "exception_message": "No module named sageattention" } ] ]
                }
              }
            }
            """));

        var result = await _service.GenerateImageAsync(Parameters());

        result.ImageData.Should().BeNull();
        result.Message.Should().Contain("sageattention");
        _requests.Count(r => r.RequestUri!.AbsolutePath == "/prompt").Should().Be(1,
            "a Sage runtime error must not trigger an unpatched retry");
        _logger.Messages.Should().Contain(message =>
            message.Contains("ComfyUI benchmark")
            && message.Contains("SageRequested=True")
            && message.Contains("SageApplied=True")
            && message.Contains("CoveredLoaderCount=1")
            && message.Contains("Outcome=error"));
    }

    [Fact]
    public async Task Validation400_SurfacesTheNodeErrorMessage()
    {
        _promptResponse = () => Json(
            """{ "error": { "type": "prompt_outputs_failed_validation", "message": "Prompt outputs failed validation" }, "node_errors": { "179": {} } }""",
            HttpStatusCode.BadRequest);

        var result = await _service.GenerateImageAsync(Parameters());

        result.ImageData.Should().BeNull();
        result.Message.Should().Contain("400").And.Contain("Prompt outputs failed validation");
    }

    [Fact]
    public async Task ExecutionError_SurfacesTheExceptionMessageFromHistory()
    {
        _historyResponses.Enqueue(() => Json(
            $$"""
            {
              "{{PromptId}}": {
                "outputs": {},
                "status": {
                  "status_str": "error", "completed": false,
                  "messages": [ ["execution_start", {}],
                                ["execution_error", { "node_type": "KSampler", "exception_message": "CUDA out of memory" }] ]
                }
              }
            }
            """));

        var result = await _service.GenerateImageAsync(Parameters());

        result.ImageData.Should().BeNull();
        result.Message.Should().Contain("KSampler").And.Contain("CUDA out of memory");
    }

    [Fact]
    public async Task NeverFinishing_TimesOutWithQueueAwareMessage()
    {
        var service = new ComfyUiImageGenerationService(
            new StubHttpClientFactory(() => new HttpClient(_handler.Object)),
            ModelDescriptorRegistry.Default(),
            _uiState.Object,
            _authStore.Object,
            NullLogger<ComfyUiImageGenerationService>.Instance,
            workflowsDirectoryOverride: _workflowDir,
            pollInterval: TimeSpan.FromMilliseconds(1),
            maxPollDuration: TimeSpan.FromMilliseconds(20));
        for (var i = 0; i < 1000; i++) _historyResponses.Enqueue(HistoryEmpty);

        var result = await service.GenerateImageAsync(Parameters());

        result.ImageData.Should().BeNull();
        result.Message.Should().Contain("queued");
    }

    [Fact]
    public async Task CanceledMidPoll_ReturnsCanceledMessage()
    {
        using var cts = new CancellationTokenSource();
        _historyResponses.Enqueue(() => { cts.Cancel(); return HistoryEmpty(); });
        for (var i = 0; i < 10; i++) _historyResponses.Enqueue(HistoryEmpty);

        var result = await _service.GenerateImageAsync(Parameters(), cts.Token);

        result.ImageData.Should().BeNull();
        result.Message.Should().Be("Image generation was canceled.");
    }

    // ---- server-side cancel (POST /queue delete + guarded POST /interrupt) ----------------
    // Mirrors ComfyUI's own UI cancel. /interrupt is GLOBAL, so it is only sent when GET
    // /queue shows OUR prompt as the running one — a blind interrupt would kill a render the
    // user started from the ComfyUI browser UI.

    private async Task<GeneratedImage> CancelMidPollAsync()
    {
        using var cts = new CancellationTokenSource();
        _historyResponses.Enqueue(() => { cts.Cancel(); return HistoryEmpty(); });
        for (var i = 0; i < 10; i++) _historyResponses.Enqueue(HistoryEmpty);
        return await _service.GenerateImageAsync(Parameters(), cts.Token);
    }

    [Fact]
    public async Task CanceledMidPoll_DeletesPromptFromServerQueue()
    {
        var result = await CancelMidPollAsync();

        result.Message.Should().Be("Image generation was canceled.");
        var deleteIndex = _requests.FindIndex(r =>
            r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/queue");
        deleteIndex.Should().BeGreaterThan(-1, "cancel must ask the server to drop the pending prompt");
        _requestBodies[deleteIndex].Should().Contain("delete").And.Contain(PromptId);
    }

    [Fact]
    public async Task CanceledMidPoll_OurPromptRunning_PostsInterrupt()
    {
        _queueResponse = () => QueueWithRunning(PromptId);

        await CancelMidPollAsync();

        _requests.Should().Contain(r =>
            r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/interrupt");
    }

    [Fact]
    public async Task CanceledMidPoll_AnotherPromptRunning_DoesNotInterrupt()
    {
        _queueResponse = () => QueueWithRunning("someone-elses-render");

        await CancelMidPollAsync();

        _requests.Should().NotContain(r => r.RequestUri!.AbsolutePath == "/interrupt",
            "a foreign running prompt must never be interrupted — /interrupt is global");
    }

    [Fact]
    public async Task CanceledMidPoll_CancelEndpointsUnreachable_StillReturnsCanceledMessage()
    {
        _queueDeleteResponse = () => throw new HttpRequestException("connection refused");

        var result = await CancelMidPollAsync();

        result.ImageData.Should().BeNull();
        result.Message.Should().Be("Image generation was canceled.",
            "the cancel notify is best-effort and must not surface a second error");
    }

    [Fact]
    public async Task CanceledBeforeQueue_NoServerCancelCalls()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = await _service.GenerateImageAsync(Parameters(), cts.Token);

        result.Message.Should().Be("Image generation was canceled.");
        _requests.Should().NotContain(r => r.RequestUri!.AbsolutePath == "/queue");
        _requests.Should().NotContain(r => r.RequestUri!.AbsolutePath == "/interrupt");
    }

    [Fact]
    public async Task CanceledWhilePromptIsInFlight_StillCancelsTheAcceptedJob()
    {
        using var cts = new CancellationTokenSource();
        _promptResponse = () => { cts.Cancel(); return PromptOk(); };

        var result = await _service.GenerateImageAsync(Parameters(), cts.Token);

        result.Message.Should().Be("Image generation was canceled.");
        var deleteIndex = _requests.FindIndex(r =>
            r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/queue");
        deleteIndex.Should().BeGreaterThan(-1, "the server accepted the job before the cancel");
        _requestBodies[deleteIndex].Should().Contain(PromptId);
        HistoryRequestCount.Should().Be(0);
    }

    [Fact]
    public async Task CanceledWhilePromptStalls_GivesUpAfterTheGracePeriod()
    {
        using var cts = new CancellationTokenSource();
        var service = BuildService(
            new StallingPromptHandler(onPrompt: cts.Cancel), queueCancelGrace: TimeSpan.FromMilliseconds(50));

        var result = await service.GenerateImageAsync(Parameters(), cts.Token).WaitAsync(TimeSpan.FromSeconds(30));

        result.Message.Should().Be("Image generation was canceled.");
    }

    [Fact]
    public async Task PromptStalls_WithoutCancel_EndsAtTheQueueTimeout()
    {
        var service = BuildService(new StallingPromptHandler(), queueTimeout: TimeSpan.FromMilliseconds(50));

        var result = await service.GenerateImageAsync(Parameters()).WaitAsync(TimeSpan.FromSeconds(30));

        result.ImageData.Should().BeNull();
        result.Message.Should().Contain("did not answer the queue request");
    }

    private ComfyUiImageGenerationService BuildService(
        HttpMessageHandler? handler = null,
        string? workflowsDirectory = null,
        TimeSpan? maxPollDuration = null,
        TimeSpan? queueTimeout = null,
        TimeSpan? queueCancelGrace = null) => new(
            new StubHttpClientFactory(() => new HttpClient(handler ?? _handler.Object, disposeHandler: false)),
            ModelDescriptorRegistry.Default(),
            _uiState.Object,
            _authStore.Object,
            _logger,
            workflowsDirectoryOverride: workflowsDirectory ?? _workflowDir,
            pollInterval: TimeSpan.FromMilliseconds(1),
            maxPollDuration: maxPollDuration ?? TimeSpan.FromSeconds(5),
            socketFactory: () => _socket,
            queueTimeout: queueTimeout,
            queueCancelGrace: queueCancelGrace);

    /// <summary>Answers everything except POST /prompt, which hangs until its token fires.</summary>
    private sealed class StallingPromptHandler(Action? onPrompt = null) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath != "/prompt") return Json("{}");
            onPrompt?.Invoke();
            await Task.Delay(Timeout.Infinite, ct);
            return PromptOk();
        }
    }

    // ---- WebSocket progress (ws://host/ws?clientId=…) -------------------------------------
    // The ws is the progress + completion signal; outputs still come from /history (which the
    // poll loop fetches exactly once when the ws already saw completion). Any ws failure
    // degrades silently to the 2 s polling pinned by the older tests above.

    private int HistoryRequestCount => _requests.Count(r => r.RequestUri!.AbsolutePath.StartsWith("/history/"));

    [Fact]
    public async Task Ws_HappyPath_ReportsProgressAndFetchesHistoryOnce()
    {
        _socket = new FakeComfyUiSocket();
        _socket.Enqueue(WsProgress(PromptId, 5, 20), WsCompleted(PromptId));
        var progress = new ImmediateProgress();

        var result = await _service.GenerateImageAsync(Parameters(), progress: progress);

        result.ImageData.Should().NotBeNull();
        HistoryRequestCount.Should().Be(1, "the ws already saw completion — no polling needed");
        progress.Reports.Should().ContainSingle(p => p.Message == "Rendering… 5/20" && p.Percent == 0.25);

        // The ws clientId is what routes events to us — it must match POST /prompt's client_id.
        _socket.ConnectedUri.Should().NotBeNull();
        _socket.ConnectedUri!.Scheme.Should().Be("ws");
        _socket.ConnectedUri.Host.Should().Be("test-host");
        _socket.ConnectedUri.AbsolutePath.Should().Be("/ws");
        var postBody = JsonNode.Parse(_requestBodies[_requests.FindIndex(r => r.Method == HttpMethod.Post)])!;
        _socket.ConnectedUri.Query.Should().Be("?clientId=" + postBody["client_id"]!.GetValue<string>());
    }

    [Fact]
    public async Task Ws_ForeignPromptEvents_AreIgnored()
    {
        _socket = new FakeComfyUiSocket();
        _socket.Enqueue(
            WsCompleted("someone-elses-render"),
            WsProgress("someone-elses-render", 9, 10),
            WsCompleted(PromptId));
        var progress = new ImmediateProgress();

        var result = await _service.GenerateImageAsync(Parameters(), progress: progress);

        result.ImageData.Should().NotBeNull();
        progress.Reports.Should().BeEmpty("foreign progress must never reach our job card");
    }

    [Fact]
    public async Task Ws_ConnectFails_FallsBackToPolling()
    {
        // Fixture default socket refuses to connect.
        _historyResponses.Enqueue(HistoryEmpty);
        _historyResponses.Enqueue(HistoryDone);

        var result = await _service.GenerateImageAsync(Parameters());

        result.ImageData.Should().NotBeNull();
        HistoryRequestCount.Should().BeGreaterThanOrEqualTo(2, "polling carried the job");
    }

    [Fact]
    public async Task Ws_ClosesMidRun_FallsBackToPolling()
    {
        _socket = new FakeComfyUiSocket();
        _socket.Enqueue(WsProgress(PromptId, 5, 20), null); // server closes after one report
        _historyResponses.Enqueue(HistoryEmpty);
        _historyResponses.Enqueue(HistoryDone);

        var result = await _service.GenerateImageAsync(Parameters());

        result.ImageData.Should().NotBeNull();
        HistoryRequestCount.Should().BeGreaterThanOrEqualTo(2);
    }

    [Fact]
    public async Task Ws_ExecutionError_SurfacesHistoryErrorDetail()
    {
        _socket = new FakeComfyUiSocket();
        _socket.Enqueue(WsFailed(PromptId));
        _historyResponses.Enqueue(() => Json(
            $$"""
            {
              "{{PromptId}}": {
                "outputs": {},
                "status": {
                  "status_str": "error", "completed": false,
                  "messages": [ ["execution_error", { "node_type": "KSampler", "exception_message": "CUDA out of memory" }] ]
                }
              }
            }
            """));

        var result = await _service.GenerateImageAsync(Parameters());

        result.ImageData.Should().BeNull();
        result.Message.Should().Contain("CUDA out of memory");
    }

    [Fact]
    public async Task Ws_SilentPastTheDeadline_CollectsAJobThatFinishedAnyway()
    {
        _socket = new FakeComfyUiSocket(); // the completion event was lost
        var service = BuildService(maxPollDuration: TimeSpan.FromMilliseconds(100));

        var result = await service.GenerateImageAsync(Parameters());

        result.ImageData.Should().NotBeNull();
        HistoryRequestCount.Should().Be(1);
    }

    [Fact]
    public async Task Ws_SilentPastTheDeadline_JobUnfinished_TimesOutAfterOneHistoryCheck()
    {
        _socket = new FakeComfyUiSocket();
        for (var i = 0; i < 1000; i++) _historyResponses.Enqueue(HistoryEmpty);
        var service = BuildService(maxPollDuration: TimeSpan.FromMilliseconds(100));

        var result = await service.GenerateImageAsync(Parameters());

        result.ImageData.Should().BeNull();
        result.Message.Should().Contain("did not finish within");
        HistoryRequestCount.Should().Be(1, "the ws wait used up the deadline the polling shares");
    }

    [Fact]
    public async Task Ws_CanceledDuringReceive_StillNotifiesServerCancel()
    {
        _socket = new FakeComfyUiSocket(); // no messages — receive blocks until ct fires
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        var result = await _service.GenerateImageAsync(Parameters(), cts.Token);

        result.Message.Should().Be("Image generation was canceled.");
        _requests.Should().Contain(r =>
            r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/queue",
            "cancel during the ws wait must still tell the server to drop the prompt");
    }

    [Fact]
    public async Task MissingWorkflowFile_NamesTheDirectoryAndExportHint()
    {
        var parameters = Parameters() ;
        parameters.Model = "comfyui/does-not-exist";

        var result = await _service.GenerateImageAsync(parameters);

        result.ImageData.Should().BeNull();
        result.Message.Should().Contain("does-not-exist.json")
            .And.Contain(_workflowDir)
            .And.Contain("Export (API)");
        _requests.Should().BeEmpty("no HTTP traffic before the template loads");
    }

    [Fact]
    public async Task UnreachableServer_FailsFast_WithoutQueueing()
    {
        _probeException = new HttpRequestException("No such host is known.");

        var result = await _service.GenerateImageAsync(Parameters());

        result.ImageData.Should().BeNull();
        result.Message.Should().Contain("http://test-host:8188").And.Contain("not reachable")
            .And.Contain("No such host is known.");
        _requests.Should().ContainSingle("nothing after the failed probe")
            .Which.RequestUri!.AbsolutePath.Should().Be("/system_stats");
    }

    [Fact]
    public async Task ServerThatDoesNotAnswerInTime_FailsFast_WithTheTimeout()
    {
        // What HttpClient throws when the probe's own deadline fires.
        _probeException = new TaskCanceledException("timed out");

        var result = await _service.GenerateImageAsync(Parameters());

        result.Message.Should().Contain("not reachable").And.Contain("no answer within 3 s");
        _requests.Should().NotContain(r => r.RequestUri!.AbsolutePath == "/prompt");
    }

    [Fact]
    public async Task ProbeAnsweredWithAnError_CountsAsReachable()
    {
        // E.g. a proxy that wants auth: the real request reports that better than the probe.
        _probeResponse = () => new HttpResponseMessage(HttpStatusCode.Unauthorized);

        await _service.GenerateImageAsync(Parameters());

        _requests.Should().Contain(r => r.RequestUri!.AbsolutePath == "/prompt");
    }

    [Fact]
    public async Task PatcherRejection_BecomesTheJobMessage_WithoutHttpTraffic()
    {
        File.WriteAllText(Path.Combine(_workflowDir, "ui-format.json"),
            """{ "nodes": [ { "id": 1 } ] }""");
        var parameters = Parameters();
        parameters.Model = "comfyui/ui-format";

        var result = await _service.GenerateImageAsync(parameters);

        result.ImageData.Should().BeNull();
        result.Message.Should().Contain("Export (API)");
        _requests.Should().BeEmpty();
    }

    [Fact]
    public async Task NoOutputImages_ExplainsSaveImageRequirement()
    {
        _historyResponses.Enqueue(() => Json(
            $$"""{ "{{PromptId}}": { "outputs": {}, "status": { "status_str": "success", "completed": true } } }"""));

        var result = await _service.GenerateImageAsync(Parameters());

        result.ImageData.Should().BeNull();
        result.Message.Should().Contain("SaveImage");
    }

    [Fact]
    public async Task UndersizedImage_IsRejected()
    {
        _viewResponse = () => new HttpResponseMessage
        {
            StatusCode = HttpStatusCode.OK,
            Content = new ByteArrayContent(new byte[10])
        };

        var result = await _service.GenerateImageAsync(Parameters());

        result.ImageData.Should().BeNull();
        result.Message.Should().Contain("undersized");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task BlankStoreValue_FallsBackToTheDefaultBaseUrl(string? stored)
    {
        _uiState.Setup(s => s.LoadComfyUiBaseUrl()).Returns(stored);

        await _service.GenerateImageAsync(Parameters());

        _requests.Should().NotBeEmpty();
        _requests[0].RequestUri!.Port.Should().Be(8188);
        _requests[0].RequestUri!.Host.Should().Be("127.0.0.1");
    }

    [Theory]
    [InlineData("""{ "class_type": "ResolutionSelector", "inputs": { "aspect_ratio": "1:1 (Square)", "megapixels": 2.0 } }""", "16:9 (Widescreen)", true)]
    [InlineData("""{ "class_type": "ResolutionSelector", "inputs": { "aspect_ratio": ["179", 0], "megapixels": 2.0 } }""", "16:9 (Widescreen)", false)]
    [InlineData("""{ "class_type": "Note", "inputs": {} }""", "16:9 (Widescreen)", false)]
    [InlineData("""{ "class_type": "ResolutionSelector", "inputs": { "aspect_ratio": "1:1 (Square)", "megapixels": 2.0 } }""", "a ratio of another model", false)]
    public async Task Result_SaysWhetherTheAspectRatioWasApplied(string node, string aspectRatio, bool expected)
    {
        File.WriteAllText(
            Path.Combine(_workflowDir, "My Workflow.json"),
            Template.TrimEnd()[..^1] + $", \"900\": {node} }}");
        var parameters = Parameters();
        parameters.AspectRatio = aspectRatio;

        var result = await _service.GenerateImageAsync(parameters);

        result.ImageData.Should().NotBeNull(result.Message);
        result.AspectRatioApplied.Should().Be(expected);
    }

    [Fact]
    public async Task MalformedBaseUrl_FailsWithSettingGuidance()
    {
        _uiState.Setup(s => s.LoadComfyUiBaseUrl()).Returns("not a url");

        var result = await _service.GenerateImageAsync(Parameters());

        result.ImageData.Should().BeNull();
        result.Message.Should().Contain("not a valid http(s) URL");
        _requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("localhost:8188")] // parses as an absolute URI with the scheme "localhost"
    [InlineData("ftp://test-host:8188")]
    [InlineData("file:///C:/comfy")]
    public async Task BaseUrlWithoutHttpScheme_FailsWithSettingGuidance(string baseUrl)
    {
        _uiState.Setup(s => s.LoadComfyUiBaseUrl()).Returns(baseUrl);

        var result = await _service.GenerateImageAsync(Parameters());

        result.ImageData.Should().BeNull();
        result.Message.Should().Contain(baseUrl).And.Contain("http://");
        _requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("comfyui/../My Workflow")]
    [InlineData(@"comfyui/..\My Workflow")]
    public async Task WorkflowNameOutsideTheFolder_IsRefusedWithoutHttp(string model)
    {
        // The file exists one level up, so only the containment check can refuse it.
        var service = BuildService(workflowsDirectory: Path.Combine(_workflowDir, "sub"));

        var result = await service.GenerateImageAsync(Parameters(model: model));

        result.ImageData.Should().BeNull();
        result.Message.Should().Contain("not a valid workflow name");
        _requests.Should().BeEmpty();
    }

    // ---- optional Authorization header (proxied setups) ------------------------------------
    // One stored value ("Bearer …", "Basic …") applied to the per-run client's default
    // headers, so every endpoint — including the best-effort cancel path — carries it.
    // Empty/unset = the LAN default: no header anywhere.

    private static bool HasAuth(HttpRequestMessage r, string expected) =>
        r.Headers.TryGetValues("Authorization", out var values) && values.Single() == expected;

    [Fact]
    public async Task AuthHeaderSet_EveryHttpRequestCarriesIt()
    {
        _authStore.Setup(s => s.LoadAsync()).ReturnsAsync("Bearer abc123");
        _historyResponses.Enqueue(HistoryEmpty);
        _historyResponses.Enqueue(HistoryDone);

        var result = await _service.GenerateImageAsync(Parameters());

        result.ImageData.Should().NotBeNull();
        _requests.Should().NotBeEmpty()
            .And.OnlyContain(r => HasAuth(r, "Bearer abc123"),
                "/prompt, /history and /view all reuse the one per-run client");
    }

    [Fact]
    public async Task AuthHeaderSet_CancelPathRequestsCarryItToo()
    {
        _authStore.Setup(s => s.LoadAsync()).ReturnsAsync("Bearer abc123");
        _queueResponse = () => QueueWithRunning(PromptId);

        await CancelMidPollAsync();

        var cancelPaths = new[] { "/queue", "/interrupt" };
        var cancelRequests = _requests.Where(r => cancelPaths.Contains(r.RequestUri!.AbsolutePath)).ToList();
        cancelRequests.Should().NotBeEmpty()
            .And.OnlyContain(r => HasAuth(r, "Bearer abc123"),
                "an auth proxy would otherwise reject the dequeue/interrupt and the render would run on");
    }

    [Fact]
    public async Task AuthHeaderUnset_NoRequestCarriesIt()
    {
        await _service.GenerateImageAsync(Parameters());

        _requests.Should().NotBeEmpty()
            .And.OnlyContain(r => !r.Headers.Contains("Authorization"));
    }

    [Fact]
    public async Task AuthHeaderWhitespace_TreatedAsUnset()
    {
        _authStore.Setup(s => s.LoadAsync()).ReturnsAsync("   ");

        await _service.GenerateImageAsync(Parameters());

        _requests.Should().NotBeEmpty()
            .And.OnlyContain(r => !r.Headers.Contains("Authorization"));
    }

    [Fact]
    public async Task AuthHeaderSet_ReachesTheWebSocketConnect()
    {
        _authStore.Setup(s => s.LoadAsync()).ReturnsAsync("Bearer abc123");
        _socket = new FakeComfyUiSocket();
        _socket.Enqueue(WsCompleted(PromptId));

        var result = await _service.GenerateImageAsync(Parameters());

        result.ImageData.Should().NotBeNull();
        _socket.ConnectedAuthHeader.Should().Be("Bearer abc123");
    }

    [Fact]
    public async Task AuthHeaderUnset_WebSocketConnectGetsNull()
    {
        _socket = new FakeComfyUiSocket();
        _socket.Enqueue(WsCompleted(PromptId));

        await _service.GenerateImageAsync(Parameters());

        _socket.ConnectedAuthHeader.Should().BeNull();
    }

    // ---- LoadImage workflows (img2img / upscale) ---------------------------------------------

    private const string UpscaleTemplate =
        """
        {
          "1": { "class_type": "LoadImage", "inputs": { "image": "input.png" } },
          "3": { "class_type": "CLIPTextEncode", "inputs": { "text": "old positive" } },
          "8": { "class_type": "UltimateSDUpscale", "inputs": { "image": ["1", 0], "seed": 0 } },
          "9": { "class_type": "SaveImage", "inputs": { "images": ["8", 0], "filename_prefix": "up" } }
        }
        """;

    private ImageGenerationParameters UpscaleParameters(bool withImage = true, byte[]? image = null)
    {
        File.WriteAllText(Path.Combine(_workflowDir, "Upscale Flow.json"), UpscaleTemplate);
        var parameters = Parameters(json: false, model: "comfyui/Upscale Flow");
        if (withImage) parameters.ImagePrompts.Add(Convert.ToBase64String(image ?? Picture(8, 8, png: true)));
        return parameters;
    }

    private static byte[] Picture(int width, int height, bool png)
    {
        using var image = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>(width, height);
        image.Mutate(x => x.BackgroundColor(SixLabors.ImageSharp.Color.SeaGreen));
        using var ms = new MemoryStream();
        if (png) image.SaveAsPng(ms);
        else image.SaveAsJpeg(ms);
        return ms.ToArray();
    }

    [Fact]
    public async Task LoadImageWorkflow_UploadsA2512PngByteIdentical()
    {
        var png = Picture(2512, 1680, png: true);

        var result = await _service.GenerateImageAsync(UpscaleParameters(image: png));

        result.ImageData.Should().NotBeNull();
        var upload = _uploads.Should().ContainSingle().Subject;
        upload.Bytes.Should().Equal(png, "an edit renders at its input's size; a hosted model's 2048 px cap does not apply here");
        upload.FileName.Should().EndWith(".png");
        upload.MediaType.Should().Be("image/png");
    }

    [Fact]
    public async Task LoadImageWorkflow_ShrinksALargeJpegTo4096_AndUploadsItAsJpeg()
    {
        var result = await _service.GenerateImageAsync(UpscaleParameters(image: Picture(6000, 4000, png: false)));

        result.ImageData.Should().NotBeNull();
        var upload = _uploads.Should().ContainSingle().Subject;
        upload.FileName.Should().EndWith(".jpg");
        upload.MediaType.Should().Be("image/jpeg");
        using var sent = SixLabors.ImageSharp.Image.Load(upload.Bytes);
        sent.Width.Should().Be(4096);
        sent.Height.Should().Be(2731);
    }

    [Fact]
    public async Task TwoSlotWorkflow_UploadsBothImages_AndWiresThemInOrder()
    {
        File.WriteAllText(Path.Combine(_workflowDir, "Two Refs.json"),
            """
            {
              "1": { "class_type": "LoadImage", "inputs": { "image": "a.png" } },
              "2": { "class_type": "LoadImage", "inputs": { "image": "b.png" } },
              "3": { "class_type": "CLIPTextEncode", "inputs": { "text": "old" } },
              "5": { "class_type": "EditConditioning", "inputs": { "image_1": ["2", 0], "image_2": ["1", 0] } },
              "9": { "class_type": "SaveImage", "inputs": { "images": ["5", 0], "filename_prefix": "x" } }
            }
            """);
        var uploads = 0;
        _uploadResponse = () => Json($$"""{ "name": "up{{++uploads}}.png", "subfolder": "", "type": "input" }""");
        var parameters = Parameters(json: false, model: "comfyui/Two Refs");
        var first = Picture(16, 16, png: true);
        var second = Picture(8, 8, png: true);
        parameters.ImagePrompts.Add(Convert.ToBase64String(first));
        parameters.ImagePrompts.Add(Convert.ToBase64String(second));

        var result = await _service.GenerateImageAsync(parameters);

        result.ImageData.Should().NotBeNull();
        _uploads.Select(u => u.Bytes).Should().BeEquivalentTo([first, second], o => o.WithStrictOrdering());
        var promptIndex = _requests.FindIndex(r => r.RequestUri!.AbsolutePath == "/prompt");
        var graph = JsonNode.Parse(_requestBodies[promptIndex])!["prompt"]!;
        graph["2"]!["inputs"]!["image"]!.GetValue<string>().Should().Be("up1.png", "node 2 feeds image_1");
        graph["1"]!["inputs"]!["image"]!.GetValue<string>().Should().Be("up2.png");
    }

    private ImageGenerationParameters Ideogram46EditParameters(params byte[][] images)
    {
        File.WriteAllText(Path.Combine(_workflowDir, "Ideogram46 Edit.json"),
            """
            {
              "1": { "class_type": "LoadImage", "inputs": { "image": "a.png" } },
              "2": { "class_type": "LoadImage", "inputs": { "image": "b.png" } },
              "3": { "class_type": "CLIPTextEncode", "inputs": { "text": "old" } },
              "5": { "class_type": "Ideogram46Conditioning", "inputs": { "image_1": ["1", 0], "image_2": ["2", 0] } },
              "9": { "class_type": "SaveImage", "inputs": { "images": ["5", 0], "filename_prefix": "x" } }
            }
            """);
        var parameters = Parameters(json: false, model: "comfyui/Ideogram46 Edit");
        foreach (var image in images) parameters.ImagePrompts.Add(Convert.ToBase64String(image));
        return parameters;
    }

    [Fact]
    public async Task Ideogram46Edit_OverTheReferenceBudget_UploadsImage1Unchanged_AndTheOtherShrunkToFit()
    {
        var edited = Picture(4096, 4096, png: true);
        var reference = Picture(3000, 2000, png: false);

        var result = await _service.GenerateImageAsync(Ideogram46EditParameters(edited, reference));

        result.ImageData.Should().NotBeNull(because: result.Message);
        _uploads.Should().HaveCount(2);
        _uploads[0].Bytes.AsSpan().SequenceEqual(edited).Should().BeTrue("image 1 is the image being edited");
        _uploads[1].MediaType.Should().Be("image/jpeg");
        var sent = SixLabors.ImageSharp.Image.Identify(_uploads[1].Bytes);
        sent.Width.Should().BeLessThan(3000);
        (Ideogram46ReferenceBudget.Tokens(4096, 4096) + Ideogram46ReferenceBudget.Tokens(sent.Width, sent.Height))
            .Should().BeLessThanOrEqualTo(Ideogram46ReferenceBudget.MaxTokens, "the node rejects the job otherwise");
        _logger.Messages.Should().Contain(m => m.Contains("references scaled down") && m.Contains("image 2 3000x2000->"));
    }

    [Fact]
    public async Task Ideogram46Edit_ReferencesThatCannotFit_FailsBeforeAnyHttp()
    {
        // Image 1 leaves room for 4096 tokens; five strips need 5120 and are already at the 256 px minimum.
        var strip = Picture(4096, 256, png: true);

        var result = await _service.GenerateImageAsync(
            Ideogram46EditParameters(Picture(4096, 4096, png: true), strip, strip, strip, strip, strip));

        result.ImageData.Should().BeNull();
        result.Message.Should().Contain("Use fewer images or a smaller image 1");
        _requests.Should().BeEmpty("a job the node would reject must not upload anything");
    }

    [Fact]
    public async Task LoadImageWorkflow_WithAnImageNothingCanDecode_FailsWithoutAnyHttp()
    {
        var result = await _service.GenerateImageAsync(UpscaleParameters(image: [1, 2, 3]));

        result.ImageData.Should().BeNull();
        result.Message.Should().Contain("input image cannot be sent");
        _requests.Should().BeEmpty("an unusable image must not touch the server");
    }

    [Fact]
    public async Task LoadImageWorkflow_UploadsTheInputImage_ThenQueuesWithThePatchedName()
    {
        _uploadResponse = () =>
            Json("""{ "name": "emberforge_x.png", "subfolder": "sub", "type": "input" }""");

        var result = await _service.GenerateImageAsync(UpscaleParameters());

        result.ImageData.Should().NotBeNull();
        _requests[0].RequestUri!.AbsolutePath.Should().Be("/system_stats", "the reachability probe goes first");
        _requests[1].RequestUri!.AbsolutePath.Should().Be("/upload/image",
            "the image must exist server-side before the graph referencing it is queued");
        _requests[1].Content.Should().BeOfType<MultipartFormDataContent>();

        var promptIndex = _requests.FindIndex(r => r.RequestUri!.AbsolutePath == "/prompt");
        promptIndex.Should().BePositive();
        var graph = JsonNode.Parse(_requestBodies[promptIndex])!["prompt"]!;
        graph["1"]!["inputs"]!["image"]!.GetValue<string>().Should().Be("sub/emberforge_x.png",
            "the server's stored name (subfolder-prefixed) is what LoadImage resolves");
    }

    [Fact]
    public async Task LoadImageWorkflow_WithoutAnInputImage_FailsCleanlyWithoutAnyHttp()
    {
        var result = await _service.GenerateImageAsync(UpscaleParameters(withImage: false));

        result.ImageData.Should().BeNull();
        result.Message.Should().Contain("Input Image card");
        _requests.Should().BeEmpty("an unusable request must not touch the server");
    }

    [Fact]
    public async Task LoadImageWorkflow_UploadFails_SurfacesTheErrorAndNeverQueues()
    {
        _uploadResponse = () => Json("""{ "error": "disk full" }""", HttpStatusCode.InternalServerError);

        var result = await _service.GenerateImageAsync(UpscaleParameters());

        result.ImageData.Should().BeNull();
        result.Message.Should().Contain("500").And.Contain("input image");
        _requests.Select(r => r.RequestUri!.AbsolutePath).Should().Equal(
            ["/system_stats", "/upload/image"], "nothing is queued after the failed upload");
    }
}
