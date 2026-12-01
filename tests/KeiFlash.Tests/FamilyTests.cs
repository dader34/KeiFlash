using Xunit;

namespace KeiFlash.Tests;

public sealed class FamilyTests
{
    [Theory]
    [InlineData("37805-RK2-A960", "Acura TL 3.7 (RK2)", true)]
    [InlineData("37805-RK2-A910\0\0", "Acura TL 3.7 (RK2)", true)]
    [InlineData("37805-RNA-A640", "Honda Civic 1.8 (RNA)", false)]
    [InlineData("37805-RK1-A540", "Acura TL 3.5 (RK1)", false)]
    public void A_version_names_its_family(string version, string name, bool full)
    {
        RkFamily f = RkFamily.Of(version);
        Assert.Equal(name, f.Name);
        Assert.Equal(full, f.Full);
    }

    [Fact]
    public void An_unknown_version_is_limited_and_no_version_is_unknown()
    {
        Assert.False(RkFamily.Of("37805-RRB-A010").Full);
        Assert.Null(RkFamily.Of(null));
        Assert.Null(RkFamily.Of(""));
    }
}
