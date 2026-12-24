using FluentAssertions;
using ImageGenerator.MAUI.Infrastructure.Interfaces;
using ImageGenerator.MAUI.Infrastructure.Services;
using ImageGenerator.MAUI.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;

namespace ImageGenerator.MAUI.Tests.Infrastructure.Services;

/// <summary>
/// What every token store shares. Forget and flush racing a running save is covered once, in
/// <see cref="ApiTokenStoreTests"/>, and the debounce itself in <see cref="DebouncedSecureStorageWriterTests"/>.
/// </summary>
public class ProviderTokenStoreTests
{
    // The storage keys are pinned: a renamed key loses the user's saved token, and a shared one hands
    // one provider's token to another.
    private const string Anthropic = "imggen.anthropic_token";
    private const string Civitai = "imggen.civitai_token";
    private const string ComfyUi = "imggen.comfyui_auth_header";
    private const string OpenRouter = "imggen.openrouter_token";
    private const string Pollinations = "imggen.pollinations_token";
    private const string Replicate = "imggen.api_token";

    private readonly StubSecureStorage _storage = new();

    public static TheoryData<string> Keys => [Anthropic, Civitai, ComfyUi, OpenRouter, Pollinations];

    private ITokenStore Store(string key) => key switch
    {
        Anthropic => new AnthropicTokenStore(NullLogger<AnthropicTokenStore>.Instance, _storage),
        Civitai => new CivitaiTokenStore(NullLogger<CivitaiTokenStore>.Instance, _storage),
        ComfyUi => new ComfyUiAuthStore(NullLogger<ComfyUiAuthStore>.Instance, _storage),
        OpenRouter => new OpenRouterTokenStore(NullLogger<OpenRouterTokenStore>.Instance, _storage),
        Pollinations => new PollinationsTokenStore(NullLogger<PollinationsTokenStore>.Instance, _storage),
        Replicate => new ApiTokenStore(NullLogger<ApiTokenStore>.Instance, _storage),
        _ => throw new ArgumentOutOfRangeException(nameof(key), key, "no store uses this key")
    };

    [Theory]
    [MemberData(nameof(Keys))]
    public async Task LoadAsync_StoredValue_ReturnsValue(string key)
    {
        _storage.Seed(key, "secret");

        (await Store(key).LoadAsync()).Should().Be("secret");
    }

    [Theory]
    [MemberData(nameof(Keys))]
    public async Task LoadAsync_NoStoredValue_ReturnsNull(string key)
    {
        (await Store(key).LoadAsync()).Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(Keys))]
    public async Task LoadAsync_GetThrows_SwallowedAndReturnsNull(string key)
    {
        _storage.ThrowOnGet = new InvalidOperationException("dpapi failure");

        (await Store(key).LoadAsync()).Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(Keys))]
    public async Task Forget_RemovesStoredValue(string key)
    {
        _storage.Seed(key, "secret");

        (await Store(key).ForgetAsync()).Should().BeTrue();

        _storage.Peek(key).Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(Keys))]
    public async Task Forget_RemoveThrows_ReportsTheFailure(string key)
    {
        _storage.ThrowOnRemove = new InvalidOperationException("dpapi failure");

        (await Store(key).ForgetAsync()).Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(Keys))]
    public void FlushPendingWrites_SavesATokenStillInsideTheDebounceWindow(string key)
    {
        var sut = Store(key);
        sut.Persist("typed just before closing");

        sut.FlushPendingWrites();

        _storage.Peek(key).Should().Be("typed just before closing");
    }

    [Fact]
    public async Task Persist_EveryStoreWritesItsOwnKeyAndNoOther()
    {
        // All stores on one storage, as in the app: a store writing to another's key leaves its own
        // empty or overwrites the other's value. One shared wait instead of one per store.
        string[] keys = [Anthropic, Civitai, ComfyUi, OpenRouter, Pollinations, Replicate];
        foreach (var key in keys) Store(key).Persist("token for " + key);

        await Task.Delay(1000); // the stores' own debounce is 500 ms

        foreach (var key in keys) _storage.Peek(key).Should().Be("token for " + key);
    }
}
