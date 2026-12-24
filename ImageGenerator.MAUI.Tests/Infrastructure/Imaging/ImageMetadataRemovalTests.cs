using System.Buffers.Binary;
using System.Text;
using FluentAssertions;
using ImageGenerator.MAUI.Infrastructure.Imaging;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Metadata.Profiles.Exif;
using SixLabors.ImageSharp.Metadata.Profiles.Icc;
using SixLabors.ImageSharp.Metadata.Profiles.Iptc;
using SixLabors.ImageSharp.Metadata.Profiles.Xmp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Png.Chunks;
using SixLabors.ImageSharp.PixelFormats;

namespace ImageGenerator.MAUI.Tests.Infrastructure.Imaging;

/// <summary>
/// What an image still says about its owner when it leaves for a remote service: nothing. And what
/// it must keep: its pixels and its color profile. Local destinations get the file as it is.
/// </summary>
public class ImageMetadataRemovalTests
{
    private const string Secret = "SECRET-RECIPE";

    // Searched for as bytes, so a leak is found wherever in the file it hides.
    private static bool ContainsSecret(byte[] bytes) =>
        bytes.AsSpan().IndexOf(Encoding.ASCII.GetBytes(Secret)) >= 0
        || bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes(Secret)) >= 0;

    /// <summary>A minimal RGB profile: the header and one copyright tag.</summary>
    private static IccProfile ColorProfile()
    {
        var data = new byte[156];
        BinaryPrimitives.WriteUInt32BigEndian(data, (uint)data.Length);
        data[8] = 4;
        "mntr"u8.CopyTo(data.AsSpan(12));
        "RGB "u8.CopyTo(data.AsSpan(16));
        "XYZ "u8.CopyTo(data.AsSpan(20));
        "acsp"u8.CopyTo(data.AsSpan(36));
        data[131] = 1; // tag count
        "cprt"u8.CopyTo(data.AsSpan(132));
        data[139] = 144; // tag offset
        data[143] = 12; // tag size
        "text"u8.CopyTo(data.AsSpan(144));
        "CC0"u8.CopyTo(data.AsSpan(152));
        return new IccProfile(data);
    }

    private static Image<Rgba32> TaggedImage(int width = 32, int height = 24, ushort orientation = 1, byte alpha = 255)
    {
        var image = new Image<Rgba32>(width, height);
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                image[x, y] = new Rgba32((byte)(x * 7), (byte)(y * 9), 90, alpha);

        var exif = new ExifProfile();
        exif.SetValue(ExifTag.Software, Secret);
        exif.SetValue(ExifTag.UserComment, new EncodedString(EncodedString.CharacterCode.Unicode, Secret));
        exif.SetValue(ExifTag.GPSLatitudeRef, "N");
        exif.SetValue(ExifTag.Orientation, orientation);
        image.Metadata.ExifProfile = exif;
        image.Metadata.XmpProfile = new XmpProfile(Encoding.UTF8.GetBytes(
            $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><a>{Secret}</a></x:xmpmeta>"));
        image.Metadata.IccProfile = ColorProfile();
        return image;
    }

    private static byte[] Jpeg(int width = 32, int height = 24, ushort orientation = 1)
    {
        using var image = TaggedImage(width, height, orientation);
        var iptc = new IptcProfile();
        iptc.SetValue(IptcTag.Caption, Secret);
        image.Metadata.IptcProfile = iptc;
        image.Metadata.GetJpegMetadata().Comments.Add(JpegComData.FromString(Secret));
        using var ms = new MemoryStream();
        image.SaveAsJpeg(ms);
        return ms.ToArray();
    }

    private static byte[] Png(int width = 32, int height = 24, byte alpha = 255, ushort orientation = 1)
    {
        using var image = TaggedImage(width, height, orientation, alpha);
        image.Metadata.GetPngMetadata().TextData.Add(new PngTextData("Comment", Secret, "en", string.Empty));
        using var ms = new MemoryStream();
        image.SaveAsPng(ms);
        return ms.ToArray();
    }

    private static byte[] Webp()
    {
        using var image = TaggedImage();
        using var ms = new MemoryStream();
        image.SaveAsWebp(ms);
        return ms.ToArray();
    }

    private static byte[] Tagged(string format) => format switch
    {
        "jpeg" => Jpeg(),
        "png" => Png(),
        _ => Webp()
    };

    private static void ShouldHaveSamePixels(byte[] actual, byte[] expected)
    {
        using var a = SixLabors.ImageSharp.Image.Load<Rgba32>(actual);
        using var b = SixLabors.ImageSharp.Image.Load<Rgba32>(expected);
        a.Size.Should().Be(b.Size);
        for (var y = 0; y < a.Height; y++)
            for (var x = 0; x < a.Width; x++)
                a[x, y].Should().Be(b[x, y]);
    }

    // ---- The stripper itself --------------------------------------------------------------

    [Theory]
    [InlineData("jpeg")]
    [InlineData("png")]
    [InlineData("webp")]
    public void Strip_RemovesEveryTag_KeepsPixelsAndColorProfile(string format)
    {
        var tagged = Tagged(format);
        ContainsSecret(tagged).Should().BeTrue("otherwise this test proves nothing");

        var stripped = ImageMetadataStripper.Strip(tagged)!;

        ContainsSecret(stripped).Should().BeFalse();
        using var info = SixLabors.ImageSharp.Image.Load(stripped); // Identify skips a PNG's color profile
        info.Metadata.ExifProfile.Should().BeNull();
        info.Metadata.XmpProfile.Should().BeNull();
        info.Metadata.IptcProfile.Should().BeNull();
        info.Metadata.IccProfile.Should().NotBeNull("dropping the profile would shift the colors");
        ShouldHaveSamePixels(stripped, tagged);
        ImageMetadataStripper.Strip(stripped).Should().BeSameAs(stripped, "nothing is left to remove");
    }

    [Theory]
    [InlineData("jpeg")]
    [InlineData("png")]
    [InlineData("webp")]
    public void Strip_DropsWhatIsAppendedAfterTheImage(string format)
    {
        // Motion photos append a video, with a GPS position of its own.
        var clean = ImageMetadataStripper.Strip(Tagged(format))!;
        byte[] appended = [.. clean, .. Encoding.ASCII.GetBytes(Secret)];

        ImageMetadataStripper.Strip(appended).Should().Equal(clean);
    }

    [Theory]
    [InlineData("jpeg")]
    [InlineData("png")]
    [InlineData("webp")]
    public void Strip_TruncatedFile_ReturnsNullAtAnyLength(string format)
    {
        var tagged = Tagged(format);

        for (var length = 0; length < tagged.Length; length++)
            ImageMetadataStripper.Strip(tagged[..length]).Should().BeNull($"{length} of {tagged.Length} bytes are no image");
    }

    [Fact]
    public void Strip_ProgressiveJpegWithSeveralScans_KeepsItsPixels()
    {
        using var image = TaggedImage(120, 90);
        using var ms = new MemoryStream();
        image.Save(ms, new JpegEncoder { Progressive = true, Quality = 90 });
        var tagged = ms.ToArray();

        var stripped = ImageMetadataStripper.Strip(tagged)!;

        ContainsSecret(stripped).Should().BeFalse();
        ShouldHaveSamePixels(stripped, tagged);
    }

    [Fact]
    public void Strip_KeepsAdobesColorTransformSegment()
    {
        // Cut in after the SOI marker: length 14, "Adobe", version, flags, transform.
        byte[] adobe = [0xFF, 0xEE, 0, 14, .. "Adobe"u8, 0, 100, 0, 0, 0, 0, 1];
        var jpeg = Jpeg();

        var stripped = ImageMetadataStripper.Strip([.. jpeg[..2], .. adobe, .. jpeg[2..]])!;

        stripped.AsSpan().IndexOf(adobe).Should().Be(2);
    }

    // ---- Which destination gets what ------------------------------------------------------

    public static TheoryData<string, ImagePayloadLimits> RemoteDestinations => new()
    {
        { "jpeg", ImagePayloadLimits.ModelInput },
        { "png", ImagePayloadLimits.ModelInput },
        { "webp", ImagePayloadLimits.ModelInput },
        { "jpeg", ImagePayloadLimits.CloudVision },
        { "png", ImagePayloadLimits.CloudVision },
        { "jpeg", ImagePayloadLimits.CivitAiUpload },
        { "png", ImagePayloadLimits.CivitAiUpload },
        { "webp", ImagePayloadLimits.CivitAiUpload },
    };

    [Theory]
    [MemberData(nameof(RemoteDestinations))]
    public void RemoteDestination_NeverGetsMetadata(string format, ImagePayloadLimits limits)
    {
        var (bytes, _, error) = ImagePayloadNormalizer.Prepare(Tagged(format), limits);

        error.Should().BeNull();
        ContainsSecret(bytes!).Should().BeFalse();
        using var sent = SixLabors.ImageSharp.Image.Load(bytes!);
        sent.Metadata.IccProfile.Should().NotBeNull();
    }

    [Theory]
    [InlineData("jpeg")]
    [InlineData("png")]
    public void LocalDestination_GetsTheFileAsItIs(string format)
    {
        var tagged = Tagged(format);

        ImagePayloadNormalizer.Prepare(tagged, ImagePayloadLimits.ComfyUiInput).Bytes.Should().BeSameAs(tagged);
        ImagePayloadNormalizer.Prepare(tagged, ImagePayloadLimits.Vision).Bytes.Should().BeSameAs(tagged);
    }

    [Fact]
    public void RemoteDestination_ImageWithoutMetadata_IsNotEvenCopied()
    {
        var clean = ImageMetadataStripper.Strip(Png())!;

        ImagePayloadNormalizer.Prepare(clean, ImagePayloadLimits.CivitAiUpload).Bytes.Should().BeSameAs(clean);
    }

    [Theory]
    [InlineData("jpeg")]
    [InlineData("png")]
    public void RotatedImage_IsStraightenedBeforeItsOrientationTagGoes(string format)
    {
        var rotated = format == "jpeg" ? Jpeg(orientation: 6) : Png(orientation: 6);

        var (bytes, note, error) = ImagePayloadNormalizer.Prepare(rotated, ImagePayloadLimits.CivitAiUpload);

        error.Should().BeNull();
        note.Should().NotBeNull("the pixels were rewritten");
        var info = SixLabors.ImageSharp.Image.Identify(bytes!);
        (info.Width, info.Height).Should().Be((24, 32));
        info.Metadata.ExifProfile.Should().BeNull();
        ContainsSecret(bytes!).Should().BeFalse();
    }

    [Fact]
    public void RotatedPng_WithItsTagAfterThePixels_IsStraightenedToo()
    {
        var png = Png(orientation: 6);
        var chunks = new List<(string Type, byte[] Bytes)>();
        for (var offset = 8; offset < png.Length;)
        {
            var total = 12 + (int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(offset));
            chunks.Add((Encoding.ASCII.GetString(png, offset + 4, 4), png[offset..(offset + total)]));
            offset += total;
        }
        var exif = chunks.Single(c => c.Type == "eXIf");
        chunks.Remove(exif);
        chunks.Insert(chunks.Count - 1, exif);
        byte[] reordered = [.. png[..8], .. chunks.SelectMany(c => c.Bytes)];

        var (bytes, _, error) = ImagePayloadNormalizer.Prepare(reordered, ImagePayloadLimits.CivitAiUpload);

        error.Should().BeNull();
        var info = SixLabors.ImageSharp.Image.Identify(bytes!);
        info.Width.Should().Be(24);
        info.Height.Should().Be(32);
    }

    [Theory]
    [InlineData("jpeg", 255)]
    [InlineData("png", 128)] // transparent, so it is written as PNG again
    public void ReEncodedImage_LosesEveryTag_AndKeepsTheColorProfile(string format, byte alpha)
    {
        var large = format == "jpeg" ? Jpeg(1200, 300) : Png(1200, 300, alpha);
        ContainsSecret(large).Should().BeTrue();

        // Vision is local: re-encoding drops metadata whatever the destination.
        var (bytes, note, error) = ImagePayloadNormalizer.Prepare(large, ImagePayloadLimits.Vision);

        error.Should().BeNull();
        note.Should().NotBeNull();
        ContainsSecret(bytes!).Should().BeFalse();
        using var info = SixLabors.ImageSharp.Image.Load(bytes!);
        info.Metadata.IptcProfile.Should().BeNull();
        info.Metadata.GetPngMetadata().TextData.Should().BeEmpty();
        info.Metadata.IccProfile.Should().NotBeNull();
    }

    [Fact]
    public void CivitAi_AnimatedGif_StillGoesOutAsItIs()
    {
        using var image = new Image<Rgba32>(8, 8);
        image.Frames.AddFrame(image.Frames.RootFrame);
        using var ms = new MemoryStream();
        image.SaveAsGif(ms);
        var gif = ms.ToArray();

        ImagePayloadNormalizer.Prepare(gif, ImagePayloadLimits.CivitAiUpload).Bytes.Should().BeSameAs(gif);
    }

    private static byte[] Animated(string format, ushort orientation = 1)
    {
        using var image = TaggedImage(orientation: orientation);
        using var second = new Image<Rgba32>(image.Width, image.Height, new Rgba32(200, 10, 10));
        image.Frames.AddFrame(second.Frames.RootFrame);
        using var ms = new MemoryStream();
        if (format == "png") image.SaveAsPng(ms); else image.SaveAsWebp(ms);
        return ms.ToArray();
    }

    [Theory]
    [InlineData("png")]
    [InlineData("webp")]
    public void CivitAi_Animation_KeepsItsFramesAndLosesItsTags(string format)
    {
        var (bytes, note, error) = ImagePayloadNormalizer.Prepare(Animated(format), ImagePayloadLimits.CivitAiUpload);

        error.Should().BeNull();
        note.Should().BeNull();
        ContainsSecret(bytes!).Should().BeFalse();
        using var sent = SixLabors.ImageSharp.Image.Load(bytes!);
        sent.Frames.Count.Should().Be(2);
    }

    [Theory]
    [InlineData("png")]
    [InlineData("webp")]
    public void CivitAi_RotatedAnimation_IsRefusedInsteadOfFlattened(string format)
    {
        var (bytes, _, error) = ImagePayloadNormalizer.Prepare(Animated(format, orientation: 6), ImagePayloadLimits.CivitAiUpload);

        bytes.Should().BeNull();
        error.Should().Contain("animat");
    }

    [Fact]
    public void CivitAi_DamagedAnimation_IsRefusedInsteadOfFlattened()
    {
        // A size field larger than the file: decoders accept it, the stripper does not.
        var webp = Animated("webp");
        BinaryPrimitives.WriteUInt32LittleEndian(webp.AsSpan(4), (uint)webp.Length + 100);

        var (bytes, _, error) = ImagePayloadNormalizer.Prepare(webp, ImagePayloadLimits.CivitAiUpload);

        bytes.Should().BeNull();
        error.Should().Contain("animat");
    }

    [Fact]
    public void CivitAi_AnimationOverTheByteBudget_IsRefusedInsteadOfFlattened()
    {
        var webp = Animated("webp");

        var (bytes, _, error) = ImagePayloadNormalizer.Prepare(
            webp, ImagePayloadLimits.CivitAiUpload with { MaxBytes = ImageMetadataStripper.Strip(webp)!.Length - 1 });

        bytes.Should().BeNull();
        error.Should().Contain("animat").And.Contain("allowed");
    }

    [Theory]
    [InlineData("png")]
    [InlineData("webp")]
    public void CivitAi_FileOverTheBudgetOnlyBecauseOfItsTags_KeepsItsPixels(string format)
    {
        var animation = Animated(format);
        var stripped = ImageMetadataStripper.Strip(animation)!;

        var (bytes, note, error) = ImagePayloadNormalizer.Prepare(
            animation, ImagePayloadLimits.CivitAiUpload with { MaxBytes = stripped.Length });

        error.Should().BeNull();
        note.Should().BeNull();
        bytes.Should().Equal(stripped);
    }

    private static byte[] NoisyImage(int width, int height, int noise, Action<Image<Rgba32>, Stream> save)
    {
        var random = new Random(7);
        using var image = new Image<Rgba32>(width, height);
        image.ProcessPixelRows(rows =>
        {
            for (var y = 0; y < rows.Height; y++)
            {
                var row = rows.GetRowSpan(y);
                for (var x = 0; x < row.Length; x++)
                {
                    var v = (byte)(100 + random.Next(noise));
                    row[x] = new Rgba32(v, v, v);
                }
            }
        });
        using var ms = new MemoryStream();
        save(image, ms);
        return ms.ToArray();
    }

    [Fact]
    public void CivitAi_16MegapixelRender_FitsAtFullSizeWithLowerJpegQuality()
    {
        var png = NoisyImage(4096, 4096, 24, (image, ms) =>
            image.Save(ms, new PngEncoder { CompressionLevel = PngCompressionLevel.BestSpeed }));
        ImagePayloadLimits.CivitAiUpload.MaxBytes.Should().BeLessThan(png.Length);

        var (bytes, note, error) = ImagePayloadNormalizer.Prepare(png, ImagePayloadLimits.CivitAiUpload);

        error.Should().BeNull();
        note.Should().Contain("quality", "the log says how far the quality went down");
        bytes!.Length.Should().BeLessThanOrEqualTo(ImagePayloadLimits.CivitAiUpload.MaxBytes);
        var info = SixLabors.ImageSharp.Image.Identify(bytes);
        info.Width.Should().Be(4096);
        info.Height.Should().Be(4096);
    }

    [Fact]
    public void CivitAi_RotatedPhotoJustUnderTheLimit_StillFitsAfterStraightening()
    {
        var photo = NoisyImage(400, 300, 60, (image, ms) =>
        {
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.Orientation, (ushort)6);
            image.Metadata.ExifProfile = exif;
            image.Save(ms, new JpegEncoder { Quality = 80 });
        });

        var (bytes, _, error) = ImagePayloadNormalizer.Prepare(
            photo, ImagePayloadLimits.CivitAiUpload with { MaxBytes = photo.Length + 100 });

        error.Should().BeNull();
        SixLabors.ImageSharp.Image.Identify(bytes!).Width.Should().Be(300);
    }

    [Fact]
    public void DamagedJpeg_IsReEncodedInsteadOfSentWithItsTags()
    {
        // No end marker: decoders accept it, the stripper does not.
        var damaged = Jpeg()[..^2];

        var (bytes, note, error) = ImagePayloadNormalizer.Prepare(damaged, ImagePayloadLimits.ModelInput);

        error.Should().BeNull();
        note.Should().NotBeNull();
        ContainsSecret(bytes!).Should().BeFalse();
    }
}
