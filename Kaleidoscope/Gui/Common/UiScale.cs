namespace Kaleidoscope.Gui.Common;

/// <summary>
/// Converts fixed pixel sizes to the user's Dalamud UI scale (Dalamud settings → Look &amp; Feel → Global Font Scale).
/// Fonts are already built at that scale, so any hard-coded width, height, padding or icon size
/// next to text must be multiplied by <see cref="Factor"/> to keep proportions.
/// </summary>
public static class UiScale
{
    /// <summary>The current global UI scale (1.0 = 100%).</summary>
    public static float Factor => global::Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;

    /// <summary>Scales a pixel length.</summary>
    public static float Px(float pixels) => pixels * Factor;

    /// <summary>Scales a pixel size.</summary>
    public static Vector2 Px(Vector2 pixels) => pixels * Factor;

    /// <summary>Scales a pixel size given as width and height.</summary>
    public static Vector2 Px(float width, float height) => new(width * Factor, height * Factor);
}
