using CommunityToolkit.Mvvm.ComponentModel;
using ImageGenerator.MAUI.Infrastructure.Interfaces;

namespace ImageGenerator.MAUI.Presentation.ViewModels;

/// <summary>
/// One row in the API-tokens picker. Owns load / debounced-persist / forget for a single
/// provider, and forwards every value change through the supplied callback. Adding a provider
/// is one new row in <see cref="TokenCoordinator.Providers"/>; no XAML edits needed.
/// </summary>
public sealed partial class TokenProviderViewModel : ObservableObject
{
    public string Key { get; }
    public string DisplayName { get; }
    public string Placeholder { get; }
    public string HelperText { get; }
    public string ForgetButtonText => $"Forget {DisplayName} token";

    private readonly ITokenStore _store;
    private readonly Action<string> _syncToParameters;

    // Suspends OnValueChanged side-effects during programmatic writes (Load / Forget) so the
    // store isn't asked to persist what it just gave us back.
    private bool _suspendCallbacks;

    [ObservableProperty]
    private string _value = string.Empty;

    public TokenProviderViewModel(
        string key,
        string displayName,
        string placeholder,
        string helperText,
        ITokenStore store,
        Action<string> syncToParameters)
    {
        Key = key ?? throw new ArgumentNullException(nameof(key));
        DisplayName = displayName ?? throw new ArgumentNullException(nameof(displayName));
        Placeholder = placeholder ?? throw new ArgumentNullException(nameof(placeholder));
        HelperText = helperText ?? throw new ArgumentNullException(nameof(helperText));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _syncToParameters = syncToParameters ?? throw new ArgumentNullException(nameof(syncToParameters));
    }

    partial void OnValueChanged(string value)
    {
        if (_suspendCallbacks) return;
        _syncToParameters(value);
        _store.Persist(value);
    }

    public async Task LoadAsync()
    {
        var saved = await _store.LoadAsync();
        if (string.IsNullOrEmpty(saved)) return;
        _suspendCallbacks = true;
        try
        {
            Value = saved;
            // Property setter is short-circuited above, so push to parameters explicitly.
            _syncToParameters(saved);
        }
        finally
        {
            _suspendCallbacks = false;
        }
    }

    /// <summary>
    /// Deletes the stored token and clears the row. False when storage refused: the row then keeps the
    /// token, which is still stored, so Forget can be tried again.
    /// </summary>
    public async Task<bool> ForgetAsync()
    {
        var forgotten = Value;
        if (!await _store.ForgetAsync()) return false;
        // A token pasted while the deletion ran is a new one, not the one to forget.
        if (Value != forgotten) return true;

        _suspendCallbacks = true;
        try
        {
            Value = string.Empty;
            _syncToParameters(string.Empty);
        }
        finally
        {
            _suspendCallbacks = false;
        }
        return true;
    }

    /// <summary>
    /// Re-applies the current value to the host without touching secure storage. Called by the host
    /// when it replaces the whole parameters object: the row still shows this value (and the user
    /// expects it to be in force), so the new instance has to carry it — otherwise the slot is
    /// empty, generation refuses with "API Token missing", and nothing pushes again until the user
    /// re-pastes a token they already pasted.
    /// </summary>
    public void PushToParameters() => _syncToParameters(Value);
}
