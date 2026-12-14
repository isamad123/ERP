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

        // Everything from the start of the scan on is the same bytes.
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
}
