using System.Text;
using Erp.Kernel.Application.Documents;

namespace Erp.UnitTests.Tasks;

/// <summary>
/// Slice S1.67a Build item 7 (FR-HRM-TFA-64, R-999): a photograph's metadata, where a phone camera writes the position, is removed before the file is stored; the
/// picture data are copied unchanged. The files are real: a JPEG made with a GPS block (fictional position) and a PNG with a text chunk.
/// </summary>
public sealed class ImageMetadataTests
{
    private static byte[] File_(string name) => File.ReadAllBytes(Path.Combine(TaskStateMachineTests.Root(), "tests/Erp.UnitTests/Tasks/Files", name));

    [Fact]
    public void FR_HRM_TFA_64_a_jpeg_loses_its_exif_and_gps_block_and_keeps_its_picture()
    {
        var original = File_("gps-photo.jpg");
        Assert.Contains("Exif", Encoding.ASCII.GetString(original), StringComparison.Ordinal);
        var stripped = ImageMetadata.Strip("jpeg", original)!;
        Assert.NotNull(stripped);
        Assert.DoesNotContain("Exif", Encoding.ASCII.GetString(stripped), StringComparison.Ordinal);
        Assert.DoesNotContain("TestCam", Encoding.ASCII.GetString(stripped), StringComparison.Ordinal);
        Assert.Equal([0xFF, 0xD8], stripped[..2]);
        Assert.Equal([0xFF, 0xD9], stripped[^2..]);
        Assert.True(stripped.Length < original.Length);

        // The scan data and the end of the image are the same bytes (this photograph carries nothing after its first scan).
        static int Sos(byte[] b) => Enumerable.Range(0, b.Length - 1).First(i => b[i] == 0xFF && b[i + 1] == 0xDA);
        Assert.Equal(original[Sos(original)..], stripped[Sos(stripped)..]);
        Assert.Equal(stripped, ImageMetadata.Strip("jpeg", stripped)); // a clean picture stays as it is
    }

    [Fact]
    public void FR_HRM_TFA_64_a_png_loses_its_text_chunks_and_other_kinds_are_left_alone()
    {
        var original = File_("text-photo.png");
        Assert.Contains("tEXt", Encoding.ASCII.GetString(original), StringComparison.Ordinal);
        var stripped = ImageMetadata.Strip("png", original)!;
        Assert.DoesNotContain("tEXt", Encoding.ASCII.GetString(stripped), StringComparison.Ordinal);
        Assert.DoesNotContain("GPS", Encoding.ASCII.GetString(stripped), StringComparison.Ordinal);
        Assert.Contains("IEND", Encoding.ASCII.GetString(stripped), StringComparison.Ordinal);
        var pdf = Encoding.ASCII.GetBytes("%PDF-1.4 test");
        Assert.Same(pdf, ImageMetadata.Strip("pdf", pdf));
    }

    [Fact]
    public void FR_HRM_TFA_64_a_damaged_picture_is_not_passed_through()
    {
        var original = File_("gps-photo.jpg");
        Assert.Null(ImageMetadata.Strip("jpeg", original[..40]));
        Assert.Null(ImageMetadata.Strip("jpeg", [0xFF, 0xD8, 0x00, 0x00]));
        Assert.Null(ImageMetadata.Strip("png", File_("text-photo.png")[..20]));
    }

    // Review S1.67a H1: what follows the start of the picture data is read too.
    private static byte[] Segment(byte marker, string payload)
    {
        var body = Encoding.ASCII.GetBytes(payload);
        var length = body.Length + 2;
        return [0xFF, marker, (byte)(length >> 8), (byte)(length & 0xFF), .. body];
    }

    private static byte[] BeforeEnd(byte[] jpeg, byte[] insert) => [.. jpeg[..^2], .. insert, 0xFF, 0xD9];

    private static string Text(byte[] b) => Encoding.ASCII.GetString(b);

    [Fact]
    public void FR_HRM_TFA_64_review_H1_the_further_images_of_a_multi_picture_file_and_an_appended_video_are_dropped()
    {
        var photo = File_("gps-photo.jpg");
        var clean = ImageMetadata.Strip("jpeg", photo)!;

        // A multi-picture file: a second complete JPEG, with its own EXIF GPS block, after the first end of image.
        var multi = ImageMetadata.Strip("jpeg", [.. photo, .. photo])!;
        Assert.Equal(clean, multi);
        Assert.DoesNotContain("Exif", Text(multi), StringComparison.Ordinal);

        // A motion photo: a video with a location atom appended after the end of the image.
        byte[] video = [.. Encoding.ASCII.GetBytes("\0\0\0\x18ftypmp42"), 0xA9, .. Encoding.ASCII.GetBytes("xyz+12.3456+045.6789/")];
        var motion = ImageMetadata.Strip("jpeg", [.. photo, .. video])!;
        Assert.Equal(clean, motion);
        Assert.DoesNotContain("xyz+12", Text(motion), StringComparison.Ordinal);
    }

    [Fact]
    public void FR_HRM_TFA_64_review_H1_xmp_after_the_scan_data_is_dropped_and_the_picture_data_are_kept()
    {
        var clean = ImageMetadata.Strip("jpeg", File_("gps-photo.jpg"))!;
        var xmp = Segment(0xE1, "http://ns.adobe.com/xap/1.0/\0<x:xmpmeta exif:GPSLatitude='12,30N'/>");
        var withXmp = BeforeEnd(clean, xmp);
        var stripped = ImageMetadata.Strip("jpeg", withXmp)!;
        Assert.DoesNotContain("xmpmeta", Text(stripped), StringComparison.Ordinal);
        Assert.Equal(clean, stripped);

        // A comment and a second scan header between scans: the comment goes, the scan (with its stuffed bytes and restart markers) stays.
        byte[] secondScan = [.. Segment(0xFE, "GPS 12.3 45.6"), .. Segment(0xDA, "\x01\x01\x00\x00\x3f\x00"), 0x12, 0xFF, 0x00, 0x34, 0xFF, 0xD0, 0x56];
        var progressive = ImageMetadata.Strip("jpeg", BeforeEnd(clean, secondScan))!;
        Assert.DoesNotContain("GPS 12", Text(progressive), StringComparison.Ordinal);
        byte[] expected = [.. clean[..^2], .. Segment(0xDA, "\x01\x01\x00\x00\x3f\x00"), 0x12, 0xFF, 0x00, 0x34, 0xFF, 0xD0, 0x56, 0xFF, 0xD9];
        Assert.Equal(expected, progressive);
    }

    [Fact]
    public void FR_HRM_TFA_64_review_H1_only_a_colour_profile_app2_is_kept_and_a_png_keeps_only_picture_chunks()
    {
        var clean = ImageMetadata.Strip("jpeg", File_("gps-photo.jpg"))!;
        var flashPix = Segment(0xE2, "FPXR\0location 12.3 45.6");
        var profile = Segment(0xE2, "ICC_PROFILE\0\x01\x01colours");
        byte[] withApp2 = [.. clean[..2], .. flashPix, .. profile, .. clean[2..]];
        var stripped = ImageMetadata.Strip("jpeg", withApp2)!;
        Assert.DoesNotContain("FPXR", Text(stripped), StringComparison.Ordinal);
        Assert.Contains("ICC_PROFILE", Text(stripped), StringComparison.Ordinal);
        Assert.Equal([.. clean[..2], .. profile, .. clean[2..]], stripped);

        // A private PNG chunk (content credentials can carry a location) is dropped; the picture chunks stay.
        var png = ImageMetadata.Strip("png", File_("text-photo.png"))!;
        var iend = Text(png).IndexOf("IEND", StringComparison.Ordinal) - 4;
        byte[] cabx = [0, 0, 0, 10, .. Encoding.ASCII.GetBytes("caBXlat 12.345"), 0, 0, 0, 0];
        var withPrivate = ImageMetadata.Strip("png", [.. png[..iend], .. cabx, .. png[iend..]])!;
        Assert.DoesNotContain("caBX", Text(withPrivate), StringComparison.Ordinal);
        Assert.Equal(png, withPrivate);
    }
}
