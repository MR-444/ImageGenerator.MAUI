using System.Net;
using System.Text.Json;
using FluentAssertions;
using ImageGenerator.MAUI.Infrastructure.External;
using ImageGenerator.MAUI.Infrastructure.External.Anthropic;
using ImageGenerator.MAUI.Infrastructure.External.Ollama;
using ImageGenerator.MAUI.Infrastructure.External.OpenRouter;
using ImageGenerator.MAUI.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;

namespace ImageGenerator.MAUI.Tests.Infrastructure;

/// <summary>Models wrap JSON in a markdown fence even when asked for a schema; the fence has to go before parsing.</summary>
public sealed class ModelReplyTextTests
{
    private const string Json = "{\n  \"high_level_description\": \"a fox\"\n}";

    public static TheoryData<string> FencedReplies =>
    [
        "```json\n" + Json + "\n```",
        "```\n" + Json + "\n```",
        "```JSON\r\n" + Json + "\r\n```",
        "\n\n  ```json\n" + Json + "\n```  \n",
        "```json\n" + Json, // cut off before the closing fence
    ];

    [Theory]
    [MemberData(nameof(FencedReplies))]
    public void StripJsonFences_FencedReply_LeavesTheJson(string reply) =>
        ModelReplyText.StripJsonFences(reply).Should().Be(Json);

    [Theory]
    [InlineData("""{"a":1}""", """{"a":1}""")]
    [InlineData("  plain prose \n", "plain prose")]
    [InlineData("""{"desc":"a sign reading ```json"}""", """{"desc":"a sign reading ```json"}""")]
    [InlineData("", "")]
    public void StripJsonFences_NoLeadingFence_OnlyTrims(string reply, string expected) =>
        ModelReplyText.StripJsonFences(reply).Should().Be(expected);

    // Ollama has its own copy of the stripping, so both transports are checked on the wire.

    [Theory]
    [MemberData(nameof(FencedReplies))]
    public async Task OpenRouterChat_ReturnsAFencedReplyAsBareJson(string reply)
    {
        var body = JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = reply } } } });

        var text = await OpenRouterChatTransport.SendAsync(
            Http(body), NullLogger.Instance, "key", "model", "system", [new ChatTurn("user", "hi")], null, CancellationToken.None);

        text.Should().Be(Json);
    }

    [Theory]
    [MemberData(nameof(FencedReplies))]
    public async Task OllamaChat_ReturnsAFencedReplyAsBareJson(string reply)
    {
        var body = JsonSerializer.Serialize(new { message = new { content = reply } });

        var text = await OllamaChatTransport.SendAsync(
            Http(body), NullLogger.Instance, "http://host:11434", "model", "system", [new ChatTurn("user", "hi")], null, CancellationToken.None);

        text.Should().Be(Json);
    }

    private static StubHttpClientFactory Http(string body) => new(new HttpClient(new CannedHandler(HttpStatusCode.OK, body)));
}
