using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using ImageGenerator.MAUI.Infrastructure.Diagnostics;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;
using Polly;
using Refit;

namespace ImageGenerator.MAUI.Extensions;

public static class RefitServiceExtensions
{
    // Replicate holds connections up to ~60s on `Prefer: wait`; OpenAI generations are typically <30s
    // but occasionally slow. Pick attempt/total timeouts that accommodate the longer of the two.
    private static readonly TimeSpan RefitPerAttemptTimeout = TimeSpan.FromSeconds(75);
    private static readonly TimeSpan RefitTotalRequestTimeout = TimeSpan.FromMinutes(5);

    // Replicate rejects payloads that send optional fields as `null` (HTTP 422 "expected string, given null").
    // Skip nulls globally so every DTO's optional properties drop out of the wire format.
    // `WhenWritingNull` handles POCO properties; `NullSkippingDictionaryConverter` handles
    // `Dictionary<string, object?>` payloads (the factory uses these for Flux 2 / gpt-image-1.5 / fallback).
    public static JsonSerializerOptions CreateContentSerializerOptions() =>
        // Web defaults give us camelCase naming + case-insensitive property matching —
        // matches Refit's built-in default so unattributed properties (like
        // ReplicatePredictionRequest.Input) serialize as "input" not "Input".
        new(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new NullSkippingDictionaryConverter() },
            // Refit 17 change for hand-built options
            TypeInfoResolver = new DefaultJsonTypeInfoResolver()
        };

    /// <summary>
    /// The largest response body read. A Replicate prediction carries its own input, inline images
    /// included: 14 images of 2 MiB are about 37 MiB as base64. Refit's default of 16 MiB could
    /// refuse the answer to a prediction that is already billed.
    /// </summary>
    internal const int MaxResponseBytes = 64 * 1024 * 1024;

    private static readonly RefitSettings SharedRefitSettings = new()
    {
        MaxResponseContentLength = MaxResponseBytes,
        ContentSerializer = new SystemTextJsonContentSerializer(CreateContentSerializerOptions())
    };

    private sealed class NullSkippingDictionaryConverter : JsonConverter<Dictionary<string, object?>>
    {
        public override Dictionary<string, object?>? Read(
            ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => JsonSerializer.Deserialize<Dictionary<string, object?>>(ref reader, WithoutSelf(options));

        public override void Write(
            Utf8JsonWriter writer, Dictionary<string, object?> value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            foreach (var kvp in value)
            {
                if (kvp.Value is null) continue;
                writer.WritePropertyName(kvp.Key);
                JsonSerializer.Serialize(writer, kvp.Value, options);
            }
            writer.WriteEndObject();
        }

        // Deserialize without this converter in the chain to avoid recursion.
        private static JsonSerializerOptions WithoutSelf(JsonSerializerOptions options)
        {
            var copy = new JsonSerializerOptions(options);
            for (var i = copy.Converters.Count - 1; i >= 0; i--)
            {
                if (copy.Converters[i] is NullSkippingDictionaryConverter) copy.Converters.RemoveAt(i);
            }
            return copy;
        }
    }

    public static IHttpClientBuilder AddRefitClient<T>(
        this IServiceCollection services,
        string baseAddress,
        TimeSpan? retryDelay = null,
        bool logRequestBody = false) where T : class
    {
        return services
            .AddRefitGeneratedClient<T>(SharedRefitSettings)
            .ConfigureHttpClient(client => client.BaseAddress = new Uri(baseAddress))
            .ConfigureStandardResilience(RefitPerAttemptTimeout, RefitTotalRequestTimeout, retryDelay)
            .AddRemoteHttpLogging(typeof(T).Name, logRequestBody);
    }

    extension(IHttpClientBuilder builder)
    {
        public IHttpClientBuilder AddRemoteHttpLogging(string clientName, bool logRequestBody = false) =>
            builder.AddHttpMessageHandler(sp =>
                new RemoteHttpLoggingHandler(
                    sp.GetRequiredService<ILogger<RemoteHttpLoggingHandler>>(),
                    clientName,
                    logRequestBody));

        /// <summary>
        /// Apply the project's standard outbound-HTTP pipeline to a named or typed client:
        /// auto-decompression on the primary handler, Polly-owned timeouts (HttpClient.Timeout
        /// opts out), and a TotalTimeout → Retry → PerAttemptTimeout resilience stack.
        /// </summary>
        public IHttpClientBuilder ConfigureStandardResilience(TimeSpan perAttemptTimeout,
            TimeSpan totalTimeout,
            TimeSpan? retryDelay = null)
        {
            var delay = retryDelay ?? TimeSpan.FromSeconds(2);

            builder
                .ConfigureHttpClient(client =>
                {
                    // Polly owns timeouts (per-attempt + total). Opt out of HttpClient's per-request
                    // default (100s) so two ceilings can't compete or surface as TaskCanceledException
                    // instead of Polly's TimeoutRejectedException.
                    client.Timeout = Timeout.InfiniteTimeSpan;
                })
                // Replicate/OpenAI send gzip/brotli-compressed JSON responses. Without automatic
                // decompression on the primary handler, Refit reads raw bytes that fail to
                // deserialize, surfacing as "HTTP 2xx: (no body)" ApiExceptions. Harmless on
                // non-compressed responses (Pollinations image bytes, CDN downloads).
                .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
                {
                    AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
                });

            // Resilience strategies wrap outside-in in registration order: outer TotalTimeout
            // wraps Retry wraps inner PerAttemptTimeout. Up to 4 attempts (1 + 3 retries) are
            // bounded by the total; each attempt is bounded by per-attempt. Reordering silently
            // breaks the contract — e.g. PerAttempt first would make it the only effective ceiling.
            builder.AddResilienceHandler("standard", pipeline =>
            {
                pipeline.AddTimeout(new HttpTimeoutStrategyOptions
                {
                    Timeout = totalTimeout,
                    Name = "TotalRequestTimeout"
                });

                pipeline.AddRetry(new HttpRetryStrategyOptions
                {
                    MaxRetryAttempts = 3,
                    BackoffType = DelayBackoffType.Exponential,
                    UseJitter = true,
                    Delay = delay,
                    ShouldHandle = new PredicateBuilder<HttpResponseMessage>()
                        .Handle<HttpRequestException>()
                        .Handle<TimeoutException>()
                        .HandleResult(response =>
                            response.StatusCode == HttpStatusCode.RequestTimeout ||
                            response.StatusCode == HttpStatusCode.TooManyRequests ||
                            (int)response.StatusCode >= 500)
                });

                pipeline.AddTimeout(new HttpTimeoutStrategyOptions
                {
                    Timeout = perAttemptTimeout,
                    Name = "PerAttemptTimeout"
                });
            });

            return builder;
        }
    }
}
