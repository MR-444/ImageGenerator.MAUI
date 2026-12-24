using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using ImageGenerator.MAUI.Infrastructure.External.Vision;
using ImageGenerator.MAUI.Infrastructure.Imaging;
using ImageGenerator.MAUI.Infrastructure.Interfaces;
using ImageGenerator.MAUI.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace ImageGenerator.MAUI.Tests.Infrastructure.Services;

/// <summary>Image metadata stays on the user's machines: stripped for OpenRouter, untouched for Ollama.</summary>
public sealed class VisionChatMetadataTests
{
    private static readonly byte[] Clean = CleanPng();
    private static readonly byte[] WithRecipe = PngTextChunkWriter.WriteComment(Clean, "Comment", "my secret prompt");

    [Fact]
    public async Task OpenRouter_GetsTheImageWithoutMetadata()
    {
        using var body = await SendAsync(ModelProvider.OpenRouter);

        body.RootElement.GetProperty("messages")[1].GetProperty("content")[1]
            .GetProperty("image_url").GetProperty("url").GetString()
            .Should().Be("data:image/png;base64," + Convert.ToBase64String(Clean));
    }

    [Fact]
    public async Task Ollama_GetsTheImageAsItIs()
    {
        using var body = await SendAsync(ModelProvider.Local);

        body.RootElement.GetProperty("messages")[1].GetProperty("images")[0].GetString()
            .Should().Be(Convert.ToBase64String(WithRecipe));
    }

    private static async Task<JsonDocument> SendAsync(ModelProvider provider)
    {
        var handler = new RecordingHandler();
        await VisionChat.SendAsync(
            new StubHttpClientFactory(() => new HttpClient(handler, disposeHandler: false)),
            NullLogger.Instance,
            new VisionChatRequest(
                provider, "model", provider == ModelProvider.Local ? "http://127.0.0.1:11434" : "key",
                "system", "look", [Convert.ToBase64String(WithRecipe)], new VisionChatOptions(8192, null, 100), "test"),
            CancellationToken.None);
        return JsonDocument.Parse(handler.Body!);
    }

    private static byte[] CleanPng()
    {
        using var image = new Image<Rgba32>(4, 4, new Rgba32(200, 40, 40));
        using var ms = new MemoryStream();
        image.SaveAsPng(ms);
        return ImageMetadataStripper.Strip(ms.ToArray())!;
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Body = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"message":{"content":"ok"},"choices":[{"message":{"content":"ok"}}]}""",
                    Encoding.UTF8, "application/json")
            };
        }
    }
}
