using System.Globalization;
using ImageGenerator.MAUI.Core.Domain.Descriptors;
using ImageGenerator.MAUI.Core.Domain.Enums;
using ImageGenerator.MAUI.Infrastructure.Imaging;
using ImageGenerator.MAUI.Infrastructure.Interfaces;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Png.Chunks;
using SixLabors.ImageSharp.Metadata.Profiles.Exif;
using SixLabors.ImageSharp.PixelFormats;
using ImageGenerationParameters = ImageGenerator.MAUI.Core.Domain.Entities.ImageGenerationParameters;

namespace ImageGenerator.MAUI.Infrastructure.Services;

public sealed class ImageFileService : IImageFileService
{
    private readonly IImageEncoderProvider _encoderProvider;
    private readonly IModelDescriptorRegistry _registry;
    private readonly Func<DateTime> _clock;

    public ImageFileService(IImageEncoderProvider encoderProvider, IModelDescriptorRegistry registry, Func<DateTime>? clock = null)
    {
        _encoderProvider = encoderProvider;
        _registry = registry;
        // Injectable so tests can freeze time — BuildFileName uses a second-granularity
        // timestamp, and wall-clock-driven collision tests are otherwise flaky on slow CI.
        _clock = clock ?? (() => DateTime.Now);
    }

    public async Task SaveImageWithMetadataAsync(string imagePath, byte[] imageBytes, ImageGenerationParameters parameters)
    {
        // Snapshot the few non-model-specific parameter reads we still need locally. The
        // model-specific extras come from registry.MetadataFor(...).Lines(parameters), which
        // captures everything else internally.
        var prompt = parameters.Prompt;
        var model = parameters.Model;
        var seed = parameters.Seed;
        var aspectRatio = parameters.AspectRatio;
        var outputFormat = parameters.OutputFormat;
        var outputQuality = parameters.OutputQuality;

        // Fast path: when the requested format is PNG and the API already handed us PNG bytes,
        // splice the Comment chunk straight into the original stream — no decode, no re-encode,
        // so the saved pixels stay byte-identical to the provider's output (and CivitAI uploads,
        // which read these bytes off disk, get the exact original image). Falls through to the
        // decode+re-encode path below for JPG/WebP, or when a PNG request yielded non-PNG bytes
        // (a provider returning JPEG/WebP) that genuinely need transcoding.
        var isPngFastPath = outputFormat == ImageOutputFormat.Png && PngTextChunkWriter.IsPng(imageBytes);

        // Dimensions for the metadata line: IdentifyAsync reads only the header blocks (no pixel
        // decode, no SIMD working buffers) on the fast path. On the fallback path we still need a
        // full decode to transcode, so we reuse that decoded image for dimensions instead.
        // ImageSharp does not dispose streams it didn't own — wrap explicitly so a 4-15 MB image
        // buffer isn't held until the next GC2 (matters under the concurrent queue).
        using var ms = new MemoryStream(imageBytes);
        Image<Rgba32>? image = null;
        try
        {
            int width;
            int height;
            if (isPngFastPath)
            {
                var info = await SixLabors.ImageSharp.Image.IdentifyAsync(ms);
                (width, height) = (info.Width, info.Height);
            }
            else
            {
                image = await SixLabors.ImageSharp.Image.LoadAsync<Rgba32>(ms);
                (width, height) = (image.Width, image.Height);
            }

            // Actual pixel dimensions — Parameters.Width/Height are only meaningful for models
            // that size via explicit width/height (Flux with custom dimensions). For aspect_ratio
            // models (gpt-image-*, nano-banana, Flux presets) they reflect the UI control, not the
            // produced image, and would be misleading.
            //
            // Seed and AspectRatio describe REQUEST fields, so they are only written when the
            // descriptor advertises them. A model this build has no field list for sends neither,
            // and stamping them anyway makes the saved file claim a control the provider never
            // received — the aspect ratio then contradicts the square pixels next to it, and the
            // reader has no way to tell which one was real. CivitaiMetaBuilder reads these lines
            // back with null checks, so an absent line simply goes unreported.
            var caps = _registry.CapabilitiesFor(model).Capabilities;
            var lines = new List<string>
            {
                $"Prompt: {prompt}",
                $"ModelName: {model}",
            };
            if (caps.Seed) lines.Add($"Seed: {seed}");
            if (caps.AspectRatio && parameters.AspectRatioApplied) lines.Add($"AspectRatio: {aspectRatio}");
            lines.AddRange(
            (string[])[
                $"Dimensions: {width}x{height}",
                $"Format: {outputFormat}",
                $"Quality: {outputQuality}",
            ]);

            // Per-model metadata extras (Upsampling for Flux Pro, Raw/ImagePromptStrength for
            // Ultra, GPT knobs, NanoBanana resolution, ...) come from each model's IMetadataDescriber.
            // Unknown models contribute no extras (registry returns null).
            var extras = _registry.MetadataFor(model)?.Lines(parameters);
            if (extras != null) lines.AddRange(extras);

            var metadataText = string.Join(Environment.NewLine, lines);

            if (isPngFastPath)
            {
                var spliced = PngTextChunkWriter.WriteComment(imageBytes, "Comment", metadataText);
                await File.WriteAllBytesAsync(imagePath, spliced);
                return;
            }

            // Use each format's native metadata mechanism and drop anything the API source
            // may have embedded, so the prompt never shows up twice in a viewer.
            if (outputFormat == ImageOutputFormat.Png)
            {
                image!.Metadata.ExifProfile = null;
                var pngMeta = image.Metadata.GetPngMetadata();
                pngMeta.TextData.Clear();
                pngMeta.TextData.Add(new PngTextData("Comment", metadataText, "en", string.Empty));
            }
            else
            {
                // EncodedString writes the 8-byte UNICODE\0 charset prefix required by the EXIF 2.3 spec
                // so third-party readers (IrfanView, Explorer Properties) see a proper UTF-16 string.
                // ImageSharp refuses an empty profile, so fill it before assigning it.
                var exif = new ExifProfile();
                exif.SetValue(
                    ExifTag.UserComment,
                    new EncodedString(EncodedString.CharacterCode.Unicode, metadataText));
                image!.Metadata.ExifProfile = exif;
            }

            var encoder = _encoderProvider.GetImageEncoder(outputFormat, outputQuality);
            await image.SaveAsync(imagePath, encoder);
        }
        finally
        {
            image?.Dispose();
        }
    }

    public string BuildFileName(ImageGenerationParameters parameters)
    {
        var timestamp = _clock().ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        var invalidChars = Path.GetInvalidFileNameChars();
        var safePrompt = new string(parameters.Prompt.Select(ch => invalidChars.Contains(ch) ? '_' : ch).ToArray())
            .Replace(" ", "_")
            .Replace("__", "_");
        safePrompt = safePrompt.Length > 30 ? safePrompt[..30] : safePrompt;
        var fileExtension = parameters.OutputFormat.ToString().ToLowerInvariant();
        return $"{timestamp}_{safePrompt}_{parameters.Seed}.{fileExtension}";
    }

    public string GetUniqueSavePath(string directory, ImageGenerationParameters parameters)
    {
        var baseName = BuildFileName(parameters);
        var candidate = Path.Combine(directory, baseName);
        if (!File.Exists(candidate)) return candidate;

        var stem = Path.GetFileNameWithoutExtension(baseName);
        var ext = Path.GetExtension(baseName);

        // One directory enumeration vs. up to 10k File.Exists syscalls. BuildFileName strips
        // invalid filename chars and only keeps timestamp digits / sanitised prompt / seed digits,
        // so the stem is glob-safe (no `*` or `?`).
        var taken = new HashSet<string>(
            Directory.EnumerateFiles(directory, $"{stem}_*{ext}").Select(Path.GetFileName)!,
            StringComparer.OrdinalIgnoreCase);

        for (var i = 1; i < 100; i++)
        {
            var next = $"{stem}_{i}{ext}";
            if (!taken.Contains(next)) return Path.Combine(directory, next);
        }
        throw new IOException($"Could not find an unused filename for '{baseName}' in '{directory}' after 100 attempts.");
    }
}
