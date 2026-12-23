using System;

namespace DisplayKitBadApple;

// A double-width clip carries both axes of translation. The painter starts
// at its centre, which coincides with the midpoint of the sloping edge.
internal readonly struct EdgePose
{
    public const int Width = 1440, Height = 1080;
    private const int XScale = 16;
    public readonly float TopPercent, HeightScale, BandPercent, Degrees;
    public readonly bool White;

    public EdgePose(ulong packed)
    {
        int x0 = (ushort)packed;
        int top = (ushort)(packed >> 16);
        int x1 = (ushort)(packed >> 32);
        int bottom = (int)(packed >> 48) & 0x7fff;
        White = (packed >> 63) != 0;
        TopPercent = 100f * top / Height;
        HeightScale = (bottom - top) / (float)Height;
        BandPercent = 25f * (x0 + x1) / (Width * XScale);
        // Rotate the vertical edge around its midpoint BEFORE flattening the
        // viewport. Even near-horizontal lines stay inside the finite painter.
        Degrees = (float)(Math.Atan2(x0 - x1, Height * XScale) * (180 / Math.PI));
    }
}
