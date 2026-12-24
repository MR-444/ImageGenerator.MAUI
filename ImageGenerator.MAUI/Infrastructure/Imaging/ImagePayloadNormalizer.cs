using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Metadata.Profiles.Exif;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using ResizeMode = SixLabors.ImageSharp.Processing.ResizeMode;
// Image is also Microsoft.Maui.Controls.Image, which the project's global usings bring in.
using RgbaImage = SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>;
using Size = SixLabors.ImageSharp.Size;

namespace ImageGenerator.MAUI.Infrastructure.Imaging;

/// <summary>
/// The one place that turns an image into bytes worth putting on the wire. Every image this app
/// sends out — a model's input image, a CivitAI post's media, the reference image pasted on the
/// Idea page — arrives here, because all three had the same failure: an 8000×6000, 36 MB phone
/// photo goes out as-is, base64 turns it into a ~48 MB body, and the endpoint answers with an
/// HTTP 413, a dropped connection or a timeout that looks like nothing in particular.
///
/// What it does, in order:
///  - empty input is an error;
///  - a file already inside <see cref="ImagePayloadLimits.MaxBytes"/> and
///    <see cref="ImagePayloadLimits.MaxDimension"/>, upright (no non-default EXIF orientation),
///    single-frame, and in a format the destination is known to take, keeps its exact pixels: no
///    decode, no second lossy generation. What happens to its metadata depends on where it goes:
///      - local destinations (ComfyUI, Ollama, thumbnails) get the file byte-identical, metadata
///        included;
///      - remote ones (Replicate, CivitAI, cloud vision models — those with
///        <see cref="ImagePayloadLimits.StripMetadata"/>) get it through
///        <see cref="ImageMetadataStripper"/>: GPS position, device details and embedded prompts are
///        cut out of the file, the color profile stays;
///  - anything else is decoded (downsampled at decode time when over the dimension cap, and
///    capped to its first frame), straightened (plenty of endpoints read the pixels and ignore the
///    EXIF orientation tag, which sends the model a sideways photo), stripped of EXIF, XMP, IPTC,
///    text and comments for every destination (the color profile stays), and re-encoded to fit —
///    PNG while the image has a pixel that is not fully opaque, JPEG otherwise, because
///    flattening transparency onto a JPEG's black background invents content the user never had.
///    A destination with <see cref="ImagePayloadLimits.PreserveLossless"/> keeps every source
///    that is not a JPEG in PNG, so a lossless file never picks up compression artefacts;
///  - resolution is given up before anything else is thrown away, and when even the smallest step
///    cannot reach the budget the caller is told so in words it can act on, rather than sending
///    something the endpoint will reject.
///
/// Animated sources are reduced to their first frame, which is what a single-frame encoder and
/// every receiving model would show anyway. A file nothing can decode is refused rather than sent
/// off to fail somewhere less legible — unless the destination reads more formats than this app
/// does, in which case a small one of its own kind is still worth uploading. Such a file, and any
/// format other than PNG, JPEG and WebP, goes to that destination (CivitAI) with its metadata: the
/// app cannot cut it out without re-encoding or breaking the file.
///
/// Bytes are counted before base64, which adds about a third on top.
/// </summary>
public static class ImagePayloadNormalizer
{
    /// <summary>Message for bytes nothing can decode. Names what the app can take, in plain words.</summary>
    private const string UndecodableMessage =
        "Unsupported image format — use PNG, JPEG, WebP, GIF, BMP, or TIFF.";

    private const string OutOfMemoryMessage =
        "The image is too large to process in memory — resize it before importing.";

    /// <summary>
    /// Long edges tried after the limit's own, biggest first, down to the smallest that still
    /// carries an image a model can read. Nothing smaller is attempted: a file that still does not
    /// fit is reported, not ground into something the user did not ask for.
    /// </summary>
    private static readonly int[] ShrinkSteps = [1536, 1024, 768];

    /// <summary>
    /// <see cref="Prepare"/> off the UI thread: decoding a 36 MB photo and re-encoding it is real
    /// work, and it lands exactly when the user drops or pastes a file.
    /// </summary>
    public static Task<ImagePayload> PrepareAsync(
        byte[] bytes,
        ImagePayloadLimits limits,
        CancellationToken cancellationToken = default)
        => Task.Run(() => Prepare(bytes, limits, cancellationToken), cancellationToken);

    /// <summary>
    /// <see cref="PrepareAsync"/> for an input image as a job carries it: base64, optionally as a
    /// data URI. Bad base64 is an error like an undecodable image, not an exception.
    /// </summary>
    public static Task<ImagePayload> PrepareBase64Async(
        string base64,
        ImagePayloadLimits limits,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(base64);
        var comma = base64.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? base64.IndexOf(',') : -1;
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(comma >= 0 ? base64[(comma + 1)..] : base64);
        }
        catch (FormatException)
        {
            return Task.FromResult(ImagePayload.Fail("The input image is not valid base64 — re-add it and try again."));
        }

        return PrepareAsync(bytes, limits, cancellationToken);
    }

    /// <summary>
    /// Returns the bytes to send with a one-line note saying what was done to them (null when
    /// the pixels are untouched), or an error. Exactly one of Bytes/Error on the result is non-null.
    /// </summary>
    public static ImagePayload Prepare(
        byte[] bytes,
        ImagePayloadLimits limits,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (limits.MaxBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limits), "MaxBytes must be positive.");
        }

        if (bytes.Length == 0)
        {
            return ImagePayload.Fail("The image was empty.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        // The destination decodes formats this app does not, so a file that cannot be read here is
        // still worth sending as it is, metadata included: rejecting it would break a valid upload.
        var mayPassUnread = !limits.RequiresKnownFormat && bytes.Length <= limits.MaxBytes;

        ImageInfo? info;
        try
        {
            info = SixLabors.ImageSharp.Image.Identify(bytes);
        }
        catch (Exception ex) when (ex is UnknownImageFormatException
                                   or InvalidImageContentException
                                   or ImageProcessingException)
        {
            return mayPassUnread ? ImagePayload.Passthrough(bytes) : ImagePayload.Fail(UndecodableMessage);
        }
        catch (OutOfMemoryException)
        {
            return ImagePayload.Fail(OutOfMemoryMessage);
        }

        var orientation = ReadExifOrientation(info);
        var (sourceWidth, sourceHeight) = SwapsAxes(orientation)
            ? (info.Height, info.Width)
            : (info.Width, info.Height);

        var overDimensionCap = limits.MaxDimension is { } cap && (sourceWidth > cap || sourceHeight > cap);
        // A destination that reads more formats than this app shows animations too.
        var needsTransform = NeedsOrientation(orientation) || (info.FrameCount > 1 && limits.RequiresKnownFormat);
        var isKnownPassableFormat =
            info.Metadata.DecodedImageFormat is PngFormat or JpegFormat
            || PngTextChunkWriter.IsPng(bytes)
            || IsJpeg(bytes);

        // Pass-through: under the byte budget, under the dimension cap, upright, single-frame, and
        // in a format the destination is known to take. Keeps the exact pixels.
        // The budget counts what is sent, so metadata goes first.
        if (!overDimensionCap && !needsTransform && (isKnownPassableFormat || !limits.RequiresKnownFormat))
        {
            // GIF, TIFF and the like have no lossless stripper here; only CivitAI gets those. Null is
            // a PNG, JPEG or WebP with a damaged structure: re-encoding is the way to clean it.
            var sendable = limits.StripMetadata && ImageMetadataStripper.Supports(bytes)
                ? ImageMetadataStripper.Strip(bytes)
                : bytes;
            if (sendable is not null && sendable.Length <= limits.MaxBytes) return ImagePayload.Passthrough(sendable);
        }

        // Re-encoding keeps only the first frame, and a destination that shows animations must not
        // get a still image in place of one.
        if (info.FrameCount > 1 && !limits.RequiresKnownFormat)
        {
            return ImagePayload.Fail(bytes.Length > limits.MaxBytes
                ? $"The animated image is {SizeOf(bytes.Length)}, over the {SizeOf(limits.MaxBytes)} allowed, " +
                  "and shrinking it would lose the animation — export a smaller one."
                : "The animated image is rotated by a tag or slightly damaged, and fixing that would lose " +
                  "the animation — export it again from an image editor.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            // Ask decoders to stop after frame 1 and downsample directly during decode when the
            // image exceeds MaxDimension. Only set TargetSize when strictly larger than the cap:
            // TargetSize behaves like ResizeMode.Max and would otherwise upscale small images.
            var decoderOptions = new DecoderOptions
            {
                MaxFrames = 1,
                TargetSize = overDimensionCap && limits.MaxDimension is { } targetCap
                    ? new Size(targetCap, targetCap)
                    : null
            };

            using var image = SixLabors.ImageSharp.Image.Load<Rgba32>(decoderOptions, bytes);

            // Belt-and-suspenders: DecoderOptions.MaxFrames is a hint for decoders that don't
            // honor it natively, so trim any extra frames in place.
            while (image.Frames.Count > 1)
            {
                image.Frames.RemoveFrame(image.Frames.Count - 1);
            }

            image.Mutate(x => x.AutoOrient());
            RemoveMetadata(image);

            // JPEGs cannot represent transparency, so skip the pixel scan when the source is JPEG.
            var isJpegSource = info.Metadata.DecodedImageFormat is JpegFormat;
            var lossless = !isJpegSource && (limits.PreserveLossless || HasTransparency(image));

            byte[]? smallest = null;
            foreach (var (edge, quality) in Rungs(limits, lossless))
            {
                cancellationToken.ThrowIfCancellationRequested();

                var attempt = EncodeInPlace(image, edge, quality, limits, lossless);
                if (attempt.Bytes.Length <= limits.MaxBytes)
                {
                    return ImagePayload.Reencoded(attempt.Bytes, Note(sourceWidth, sourceHeight, attempt, bytes, limits));
                }

                smallest = attempt.Bytes;
            }

            return ImagePayload.Fail(
                $"{SizeOf(bytes.Length)} is over the {SizeOf(limits.MaxBytes)} allowed, and re-encoding it left " +
                $"{SizeOf(smallest!.Length)} — resize or flatten it first.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (OutOfMemoryException)
        {
            return ImagePayload.Fail(OutOfMemoryMessage);
        }
        catch (Exception ex) when (ex is UnknownImageFormatException
                                   or InvalidImageContentException
                                   or ImageProcessingException)
        {
            return mayPassUnread ? ImagePayload.Passthrough(bytes) : ImagePayload.Fail(UndecodableMessage);
        }
    }

    /// <summary>Clears everything the encoders would write back out, except the color profile.</summary>
    private static void RemoveMetadata(RgbaImage image)
    {
        image.Metadata.ExifProfile = null;
        image.Metadata.XmpProfile = null;
        image.Metadata.IptcProfile = null;
        image.Metadata.GetPngMetadata().TextData.Clear();
        image.Metadata.GetJpegMetadata().Comments.Clear();

        var frame = image.Frames.RootFrame.Metadata;
        frame.ExifProfile = null;
        frame.XmpProfile = null;
        frame.IptcProfile = null;
    }

    private static ushort ReadExifOrientation(ImageInfo info)
    {
        if (info.Metadata.ExifProfile?.TryGetValue(ExifTag.Orientation, out var value) == true)
        {
            return value.Value;
        }

        return 1;
    }

    private static bool NeedsOrientation(ushort orientation) => orientation is >= 2 and <= 8;

    private static bool SwapsAxes(ushort orientation) => orientation is >= 5 and <= 8;

    /// <summary>
    /// The attempts to make, from best to smallest. With a dimension cap the long edge goes down in
    /// strictly decreasing order. Without one (a CivitAI upload, where the resolution is the whole
    /// point of having upscaled) the pixels stay and the JPEG quality goes down instead; a PNG has
    /// no quality to lower, so it gets one attempt.
    /// </summary>
    private static (int? Edge, int Quality)[] Rungs(ImagePayloadLimits limits, bool lossless)
    {
        if (limits.MaxDimension is not { } cap)
        {
            (int? Edge, int Quality) full = (null, limits.JpegQuality);
            return lossless
                ? [full]
                : [full, .. QualitySteps.Where(q => q < limits.JpegQuality).Select(q => ((int?)null, q))];
        }

        return
        [
            (cap, limits.JpegQuality),
            .. ShrinkSteps.Where(step => step < cap).Select(step => ((int?)step, limits.JpegQuality))
        ];
    }

    // Below 60 a render shows visible blocks; it is better to say it does not fit.
    private static readonly int[] QualitySteps = [85, 78, 70, 60];

    /// <summary>What one encode attempt produced, at what size, and in which encoder.</summary>
    private sealed record EncodedPayload(byte[] Bytes, int Width, int Height, bool Lossless, int Quality);

    /// <summary>
    /// Mutates the working image down in place if its longest edge exceeds <paramref name="maxEdge"/>
    /// and encodes it. Safe because rungs are strictly decreasing, and avoids cloning a full
    /// multi-megapixel pixel buffer on every shrink step.
    /// </summary>
    private static EncodedPayload EncodeInPlace(
        RgbaImage image,
        int? maxEdge,
        int quality,
        ImagePayloadLimits limits,
        bool lossless)
    {
        // Only resize when strictly larger than the edge: ResizeMode.Max grows a small image to
        // fill the box, and a 2×2 WebP that merely needs to become a PNG must stay 2×2.
        if (maxEdge is { } edge && Math.Max(image.Width, image.Height) > edge)
        {
            image.Mutate(x => x.Resize(new ResizeOptions
            {
                Size = new Size(edge, edge),
                Mode = ResizeMode.Max
            }));
        }

        using var buffer = new MemoryStream(Math.Min(limits.MaxBytes, 64 * 1024));
        image.Save(buffer, lossless
            ? new PngEncoder()
            : new JpegEncoder { Quality = quality });
        return new EncodedPayload(buffer.ToArray(), image.Width, image.Height, lossless, quality);
    }

    private static bool HasTransparency(RgbaImage image)
    {
        var found = false;
        image.ProcessPixelRows(accessor =>
        {
            for (var y = 0; y < accessor.Height && !found; y++)
            {
                var row = accessor.GetRowSpan(y);
                for (var x = 0; x < row.Length; x++)
                {
                    if (row[x].A != byte.MaxValue)
                    {
                        found = true;
                        return;
                    }
                }
            }
        });
        return found;
    }

    /// <summary>
    /// The one line the user gets about their file: what it was, what is going out instead. The
    /// dimensions are only named when they changed, so a file that merely changed container reads
    /// as "1.2 MB → 480 KB JPEG" rather than pretending to have been shrunk. The JPEG quality is
    /// named when it had to go below the destination's own.
    /// </summary>
    private static string Note(
        int sourceWidth, int sourceHeight, EncodedPayload encoded, byte[] sourceBytes, ImagePayloadLimits limits)
    {
        var resized = sourceWidth == encoded.Width && sourceHeight == encoded.Height
            ? string.Empty
            : $"{sourceWidth}×{sourceHeight} → {encoded.Width}×{encoded.Height}, ";
        return $"{resized}{SizeOf(sourceBytes.Length)} → {SizeOf(encoded.Bytes.Length)} " +
               (encoded.Lossless ? "PNG"
                   : encoded.Quality < limits.JpegQuality ? $"JPEG at quality {encoded.Quality}"
                   : "JPEG");
    }

    internal static bool IsJpeg(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF;

    private static string SizeOf(long bytes) => bytes switch
    {
        >= 1024 * 1024 => $"{bytes / (double)(1024 * 1024):0.#} MB",
        >= 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes} B"
    };
}

/// <summary>
/// What "small enough" means for one destination. The budgets differ because what breaks differs;
/// the way a payload reaches them is the same and lives in <see cref="ImagePayloadNormalizer"/>.
/// </summary>
/// <param name="MaxBytes">Encoded budget, counted before base64.</param>
/// <param name="MaxDimension">
/// Longest edge to send. Null keeps every pixel and makes bytes the only budget, which is what a
/// caller wants when the resolution is the point of the image.
/// </param>
/// <param name="JpegQuality">Quality of the lossy re-encode; ignored while the image is lossless.</param>
/// <param name="RequiresKnownFormat">
/// True when the destination understands nothing this class cannot encode, so a file that cannot be
/// decoded is refused here rather than forwarded to fail somewhere less legible. False where the
/// destination decodes more formats than the app does: an unreadable-but-small file is its business,
/// not ours, and only gets refused when it is also over budget — the one case where reading it is
/// the only way to make it smaller.
/// </param>
/// <param name="PreserveLossless">
/// True when re-encoding must not add a lossy generation to a lossless source: anything that is not
/// a JPEG is written as PNG. False writes PNG only while the image has transparency and JPEG
/// otherwise, which is what a tight byte budget needs.
/// </param>
/// <param name="StripMetadata">
/// True when the image leaves the user's own machines: a file that needs no other change still loses
/// its metadata. A re-encoded image never keeps any, whatever this says.
/// </param>
public readonly record struct ImagePayloadLimits(
    int MaxBytes,
    int? MaxDimension = null,
    int JpegQuality = 85,
    bool RequiresKnownFormat = true,
    bool PreserveLossless = false,
    bool StripMetadata = false)
{
    /// <summary>
    /// An image attached to a generation model. Hosted models rescale to 1024–2048px internally,
    /// so the long edge here gives up nothing the model would have used; the byte budget is what
    /// keeps a dozen input images from becoming a dozen megabytes of JSON.
    /// </summary>
    public static readonly ImagePayloadLimits ModelInput =
        new(2 * 1024 * 1024, MaxDimension: 2048, StripMetadata: true);

    /// <summary>
    /// An image uploaded to the user's own ComfyUI server. The upload is a plain multipart file on
    /// the local network with no small size cap, and an edit workflow renders at the size of its
    /// input, so this keeps pixels and quality: up to 4096 px on the long edge, PNG stays PNG, and
    /// a JPEG that must be re-encoded goes out at near-lossless quality. It is also the most
    /// generous of the model destinations, which makes it the limit an input image is held to
    /// while it waits in the list for a model to be picked.
    /// </summary>
    public static readonly ImagePayloadLimits ComfyUiInput =
        new(64 * 1024 * 1024, MaxDimension: 4096, JpegQuality: 95, PreserveLossless: true);

    /// <summary>
    /// The picture of a queued input image on the generator page. Big enough for a 140 px tile on
    /// a high-density screen; small enough that a dozen of them cost nothing to decode.
    /// </summary>
    public static readonly ImagePayloadLimits Thumbnail = new(1024 * 1024, MaxDimension: 512);

    /// <summary>
    /// An image a vision model looks at: half the long edge of <see cref="ModelInput"/>, twice
    /// the bytes. Tighter pixels because a tiled vision model slices the image into billed context
    /// tokens and 1024px keeps even a 2×2 tile grid well inside an 8,192-token window; looser bytes
    /// because it takes them as an inline string, and because Ollama's loader only decodes JPEG and
    /// PNG at all — a browser WebP has to be transcoded before it gets there, and transcode room
    /// has to exist.
    /// </summary>
    public static readonly ImagePayloadLimits Vision = new(4 * 1024 * 1024, MaxDimension: 1024);

    /// <summary>
    /// <see cref="Vision"/> for a model in the cloud. Applied when the request is sent, because the
    /// provider can still change after the image was picked.
    /// </summary>
    public static readonly ImagePayloadLimits CloudVision = Vision with { StripMetadata = true };

    /// <summary>
    /// A CivitAI post's media. CivitAI's upload_image rejects anything whose decoded size passes
    /// 10 MiB (observed: an upscaled PNG at 13,246,392 bytes), and it displays the file at its own
    /// resolution — so this is a byte budget only, never a resize, at a quality that keeps an
    /// upscaled render looking upscaled. It also decodes more than this app does, so a small file
    /// the app cannot read is still worth uploading. Metadata is always cut out, also when the post
    /// includes generation data: that travels in the post request, and CivitAI does not read it from
    /// an uploaded file.
    /// </summary>
    public static readonly ImagePayloadLimits CivitAiUpload =
        new(10 * 1024 * 1024, JpegQuality: 92, RequiresKnownFormat: false, StripMetadata: true);
}

/// <summary>
/// Outcome of <see cref="ImagePayloadNormalizer.Prepare"/>. Exactly one of Bytes/Error is non-null;
/// Note is the user-facing line saying what was done to the picture. It is null when the pixels are
/// untouched, which includes a file that only lost its metadata: always send Bytes, not the original.
/// </summary>
public sealed record ImagePayload(byte[]? Bytes, string? Note, string? Error)
{
    /// <summary>The caller's own file with its pixels untouched.</summary>
    public static ImagePayload Passthrough(byte[] bytes) => new(bytes, null, null);

    /// <summary>Different bytes than went in; Note says how.</summary>
    public static ImagePayload Reencoded(byte[] bytes, string note) => new(bytes, note, null);

    public static ImagePayload Fail(string error) => new(null, null, error);
}
