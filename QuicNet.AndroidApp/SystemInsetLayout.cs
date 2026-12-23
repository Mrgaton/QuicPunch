using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Widget;

namespace QuicNet.AndroidApp;

/// <summary>Fits the WebView and native video to the same viewport.</summary>
internal sealed class SystemInsetLayout(Context context) : FrameLayout(context)
{
    public bool Fullscreen { get; set; }

    public override WindowInsets? OnApplyWindowInsets(WindowInsets? insets)
    {
        // Older Android versions fit the activity content to system bars themselves.
        if (insets == null || !OperatingSystem.IsAndroidVersionAtLeast(30))
            return base.OnApplyWindowInsets(insets);

        int types = WindowInsets.Type.SystemBars() | WindowInsets.Type.Ime();
        // Fullscreen video can extend behind the camera. Leave the cutout insets
        // for the viewer's CSS safe-area padding on the controls.
        if (!Fullscreen) types |= WindowInsets.Type.DisplayCutout();
        var safe = insets.GetInsets(types);
        SetPadding(safe.Left, safe.Top, safe.Right, safe.Bottom);

        // Only consume the insets already applied to the parent.
        // Keep dispatching updates when the keyboard closes or the device rotates.
        using var builder = new WindowInsets.Builder(insets);
        return builder.SetInsets(types, Insets.None)!.Build();
    }
}
