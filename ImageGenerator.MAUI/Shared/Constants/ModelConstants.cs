namespace ImageGenerator.MAUI.Shared.Constants;

public static class ModelConstants
{
    public static class OpenAI
    {
        public const string GptImage15OnReplicate = "openai/gpt-image-1.5";
        public const string GptImage2OnReplicate = "openai/gpt-image-2";
        public const string GptImage26SunburstOnReplicate = "openai/gpt-image-2.6-sunburst";
    }

    public static class Flux
    {
        public const string Pro11 = "black-forest-labs/flux-1.1-pro";
        public const string Pro11Ultra = "black-forest-labs/flux-1.1-pro-ultra";

        public const string Klein4b = "black-forest-labs/flux-2-klein-4b";
        public const string Flex2 = "black-forest-labs/flux-2-flex";
        public const string Pro2 = "black-forest-labs/flux-2-pro";
        public const string Max2 = "black-forest-labs/flux-2-max";
    }

    public static class Google
    {
        public const string NanoBanana2 = "google/nano-banana-2";
    }

    public static class Ideogram
    {
        // The V4 family is not in Replicate's curated text-to-image collection, so these are
        // pinned as seeds (IdeogramV4Descriptors) rather than surfaced by Refresh Models.
        public const string V4Balanced = "ideogram-ai/ideogram-v4-balanced";
        public const string V4Turbo = "ideogram-ai/ideogram-v4-turbo";
        public const string V4Quality = "ideogram-ai/ideogram-v4-quality";
    }

    public static class Pollinations
    {
        public const string PrefixSlash = "pollinations/";

        // Seed list: the image-producing models the user actually generates with, so they stay
        // in the picker when the live fetch fails. QwenImage is paid_only upstream — its seed
        // label says so. Live catalog fetch surfaces the rest of gen.pollinations.ai's roster.
        public const string Flux = "pollinations/flux";
        public const string Zimage = "pollinations/zimage";
        public const string QwenImage = "pollinations/qwen-image";

        // The gptimage family is seeded explicitly (rather than left to the fallback descriptor)
        // because these three are the only Pollinations models that accept a `quality` tier, and
        // capabilities are resolved per descriptor rather than per request.
        public const string GptImage = "pollinations/gptimage";
        public const string GptImageLarge = "pollinations/gptimage-large";
        public const string GptImage2 = "pollinations/gpt-image-2";

        public static bool IsId(string? modelId) =>
            !string.IsNullOrEmpty(modelId)
            && modelId.StartsWith(PrefixSlash, StringComparison.Ordinal);
    }

    public static class ComfyUi
    {
        // "comfyui/<workflow-file-stem>" — the stem round-trips to an API-format workflow
        // export in OutputPaths.ComfyWorkflowsDirectory; there is no remote model catalog.
        public const string PrefixSlash = "comfyui/";

        // ComfyUI's own default bind. A LAN instance (started with --listen) or a proxied
        // https endpoint is configured per-user via the ComfyUI server setting.
        public const string DefaultBaseUrl = "http://127.0.0.1:8188";

        /// <inheritdoc cref="Ollama.ResolveBaseUrl"/>
        public static string ResolveBaseUrl(string? baseUrl) =>
            string.IsNullOrWhiteSpace(baseUrl) ? DefaultBaseUrl : baseUrl.Trim();

        public static bool IsId(string? modelId) =>
            !string.IsNullOrEmpty(modelId)
            && modelId.StartsWith(PrefixSlash, StringComparison.Ordinal);

        public static string WorkflowName(string modelId) =>
            IsId(modelId) ? modelId[PrefixSlash.Length..] : modelId;
    }

    public static class Ollama
    {
        // The Ollama server the free "Local" tier talks to: Ollama's standard address on this PC, like
        // the ComfyUI default. A GPU server elsewhere on the LAN is set in Settings.
        public const string DefaultBaseUrl = "http://127.0.0.1:11434";

        // There is deliberately NO default model. A hardcoded fallback ("qwen2.5") only looked like
        // a sensible default: the tier works with any installed json-schema-capable model, and which
        // ones exist is per-server, so the guess was wrong on most hosts and surfaced as an opaque
        // Ollama 404 at request time. Callers must resolve a user-picked model and fail with a
        // "pick a model first" message when there isn't one — same contract as the OpenRouter tier.

        /// <summary>The one place "no URL typed means the default host" is decided. A blank setting is
        /// not an endpoint, and spaces around a pasted address are not part of it.</summary>
        public static string ResolveBaseUrl(string? baseUrl) =>
            string.IsNullOrWhiteSpace(baseUrl) ? DefaultBaseUrl : baseUrl.Trim();
    }
}
