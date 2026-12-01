using System.Text;
using Xunit;

namespace KeiFlash.Tests;

/// <summary>
/// The image a fast write compares against must be the connected ECM's.
/// Found the hard way: an image written to one ECM was taken as the
/// contents of the next ECM on the cable, and the differential write left
/// a program that failed its checksum.
/// </summary>
public sealed class KnownImageTests
{
    private static byte[] Image(string version)
    {
        byte[] app = new byte[RkRomChecksum.AppSize];
        Encoding.ASCII.GetBytes(version).CopyTo(app, RkFlashImage.VersionOffset);
        return app;
    }

    [Fact]
    public void An_image_from_another_ecm_is_not_trusted()
    {
        byte[] image = Image("37805-RK2-A960");
        Assert.Same(image, KnownImage.For(image, "19UUA9F25CA000001", "19UUA9F25CA000001"));
        Assert.Null(KnownImage.For(image, "19UUA9F25CA000001", "19UUA9F56DA000002"));
    }

    [Fact]
    public void An_image_is_not_trusted_when_either_vin_is_unknown()
    {
        byte[] image = Image("37805-RK2-A960");
        Assert.Null(KnownImage.For(image, null, null));
        Assert.Null(KnownImage.For(image, "19UUA9F25CA000001", null));
        Assert.Null(KnownImage.For(image, "", ""));
        Assert.Null(KnownImage.For(null, "19UUA9F25CA000001", "19UUA9F25CA000001"));
    }

    [Fact]
    public void The_image_must_carry_the_version_the_ecm_reports()
    {
        byte[] image = Image("37805-RK2-A960");
        Assert.True(KnownImage.Matches(image, "37805-RK2-A960"));
        Assert.False(KnownImage.Matches(image, "37805-RK2-3070"));
        Assert.False(KnownImage.Matches(image, null));
        Assert.False(KnownImage.Matches(null, "37805-RK2-A960"));
    }
}
