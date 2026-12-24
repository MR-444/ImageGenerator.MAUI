using FluentAssertions;
using ImageGenerator.MAUI.Shared.Constants;

namespace ImageGenerator.MAUI.Tests.Shared;

public class ServerUrlTests
{
    [Theory]
    [InlineData("http://127.0.0.1:8188")]
    [InlineData("https://comfy.example.com/proxy/")]
    [InlineData("HTTP://GPU-Box:8188")]
    [InlineData(" http://localhost:8188 ")]
    [InlineData("http://[::1]:8188")]
    public void HttpUrl_IsValid(string url)
    {
        ServerUrl.Validate(url).Should().BeNull();
        ServerUrl.TryParse(url, out _).Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Blank_IsValid_BecauseItMeansTheDefaultServer(string? url) =>
        ServerUrl.Validate(url).Should().BeNull();

    [Theory]
    [InlineData("localhost:8188")]
    [InlineData("192.168.1.10:8188")]
    [InlineData("gpu-box")]
    public void MissingScheme_IsNamed_WithTheCorrectedUrl(string url)
    {
        ServerUrl.Validate(url).Should().Contain("must start with http:// or https://").And.Contain($"http://{url}");
        ServerUrl.TryParse(url, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("ftp://host:8188")]
    [InlineData("file:///C:/comfy")]
    [InlineData("not a url")]
    public void OtherSchemeOrText_IsFlagged(string url)
    {
        ServerUrl.Validate(url).Should().Be("The URL must start with http:// or https://.");
        ServerUrl.TryParse(url, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("http://")]
    [InlineData("https://")]
    [InlineData("http://localhost:notaport")]
    public void IncompleteHttpUrl_IsFlagged_WithoutBlamingTheScheme(string url)
    {
        ServerUrl.Validate(url).Should().Contain("not a complete URL");
        ServerUrl.TryParse(url, out _).Should().BeFalse();
    }
}
