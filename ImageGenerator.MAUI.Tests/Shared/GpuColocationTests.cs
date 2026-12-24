using FluentAssertions;
using ImageGenerator.MAUI.Shared.Constants;

namespace ImageGenerator.MAUI.Tests.Shared;

/// <summary>
/// The "do ComfyUI and Ollama share one box?" decision that gates GPU serialization. Must be
/// case-insensitive (hosts typed with different case, e.g. "GPU-Box" and "gpu-box") and port-blind.
/// </summary>
public class GpuColocationTests
{
    [Theory]
    [InlineData("http://GPU-Box:8188", "http://gpu-box:11434", true)]    // same host, different case + port
    [InlineData("http://127.0.0.1:8188", "http://127.0.0.1:11434", true)]
    [InlineData("http://gpu-box:8188", "http://localhost:11434", false)]    // different hosts
    [InlineData("http://192.168.1.10:8188", "http://192.168.1.11:11434", false)]
    public void SameHost_ComparesHostCaseInsensitively_IgnoringPort(string comfy, string ollama, bool expected) =>
        GpuColocation.SameHost(comfy, ollama).Should().Be(expected);

    [Fact]
    public void SameHost_NullOrBlank_FallsBackToConfiguredDefaults()
    {
        // Both unset ⇒ both default to 127.0.0.1 ⇒ colocated.
        GpuColocation.SameHost(null, null).Should().BeTrue();
        GpuColocation.SameHost("", "http://127.0.0.1:11434").Should().BeTrue();
        GpuColocation.SameHost(" ", "http://127.0.0.1:11434").Should().BeTrue();
        GpuColocation.SameHost("http://127.0.0.1:8188", " ").Should().BeTrue();
        // ComfyUI on a GPU server, Ollama blank ⇒ default 127.0.0.1 ⇒ not colocated.
        GpuColocation.SameHost("http://GPU-Box:8188", null).Should().BeFalse();
        GpuColocation.SameHost("", "http://gpu-box:11434").Should().BeFalse();
    }

    [Fact]
    public void SameHost_UnparseableUrl_IsNotColocated() =>
        GpuColocation.SameHost("not a url", "http://gpu-box:11434").Should().BeFalse();
}
