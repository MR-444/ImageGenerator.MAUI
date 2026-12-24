using ImageGenerator.MAUI.Infrastructure.Interfaces;
using Microsoft.Extensions.Logging;

namespace ImageGenerator.MAUI.Infrastructure.Services;

public sealed class AnthropicTokenStore : IAnthropicTokenStore
{
    private const string TokenStorageKey = "imggen.anthropic_token";
    private static readonly TimeSpan DebounceDelay = TimeSpan.FromMilliseconds(500);

    private readonly ILogger<AnthropicTokenStore> _logger;
    private readonly ISecureStorage _secureStorage;
    private readonly DebouncedSecureStorageWriter _writer;

    public AnthropicTokenStore(ILogger<AnthropicTokenStore> logger, ISecureStorage? secureStorage = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _secureStorage = secureStorage ?? SecureStorage.Default;
        _writer = new DebouncedSecureStorageWriter(
            TokenStorageKey, DebounceDelay, _logger,
            (k, v) => _secureStorage.SetAsync(k, v));
    }

    public async Task<string?> LoadAsync()
    {
        try
        {
            return await _secureStorage.GetAsync(TokenStorageKey);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Anthropic SecureStorage.{Op} failed", "Get");
            return null;
        }
    }

    public void Persist(string value) => _writer.Schedule(value);

    public Task<bool> ForgetAsync() => _writer.RemoveAsync(() => _secureStorage.Remove(TokenStorageKey));

    public void FlushPendingWrites() => _writer.Flush();
}
