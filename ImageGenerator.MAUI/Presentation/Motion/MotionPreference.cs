namespace ImageGenerator.MAUI.Presentation.Motion;

/// <summary>Windows' "Animation effects" switch. Read each time, because it can change while the app runs.</summary>
public static class MotionPreference
{
    public static bool AnimationsEnabled
    {
        get
        {
            try { return new Windows.UI.ViewManagement.UISettings().AnimationsEnabled; }
            catch (Exception) { return false; }
        }
    }
}
