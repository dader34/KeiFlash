using System;
using System.Text;

namespace KeiFlash;

/// <summary>
/// Whether an image this session read or wrote may be taken as what the
/// connected ECM holds now. A fast write sends only the blocks that differ
/// from that image, so trusting it for the wrong ECM leaves a program made
/// of two images: it must belong to this ECM (same VIN, both known) and
/// carry the version the ECM itself reports.
/// </summary>
public static class KnownImage
{
    /// <summary>The image, or null when it was learned from another ECM or the ECM cannot be told apart.</summary>
    public static byte[] For(byte[] image, string imageVin, string ecmVin) =>
        image is not null && !string.IsNullOrEmpty(imageVin) && imageVin == ecmVin ? image : null;

    /// <summary>True when the image's own version text is the version the ECM reports.</summary>
    public static bool Matches(byte[] image, string ecmVersion)
    {
        if (image is null || string.IsNullOrEmpty(ecmVersion) || image.Length < RkFlashImage.VersionOffset + 14)
            return false;
        string own = Encoding.ASCII.GetString(image, RkFlashImage.VersionOffset, 14).TrimEnd('\0', ' ');
        return own == ecmVersion.TrimEnd('\0', ' ');
    }
}
