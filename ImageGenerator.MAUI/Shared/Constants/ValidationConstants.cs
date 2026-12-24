namespace ImageGenerator.MAUI.Shared.Constants;

public static class ValidationConstants
{
    public const long SeedMaxValue = 4294967295;
    /// <summary>Upper bound for seeds the app draws itself: the largest one every provider accepts, so a
    /// drawn seed stays usable after switching models.</summary>
    public const long RandomSeedMaxValue = int.MaxValue;
    public const int SafetyMin = 1;
    public const int SafetyMax = 6;
    public const int ImageWidthMin = 64;
    public const int ImageWidthMax = 2048;
    public const int ImageHeightMin = 64;
    public const int ImageHeightMax = 2048;
    public const int OutputQualityMin = 1;
    public const int OutputQualityMax = 100;
}