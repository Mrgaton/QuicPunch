// What the encoder does only on Linux: X11 and V4L2 sources, and what the Wayland portal says about the shared picture.
using System.Diagnostics;
using System.Globalization;

namespace QuicNet.Video;

internal sealed partial class FfmpegScreenEncoder
{
    private volatile LinuxPortalStream? _portalStream;

    /// <summary>What the person chose in the picker of the Wayland desktop. Null with any other source.</summary>
    internal LinuxPortalStream? PortalStream => _portalStream;

    /// <summary>One line for the RemoteDesktop session that shares its picture with this capture.</summary>
    internal bool SendPortalInput(string line)
    {
        try
        {
            if (Volatile.Read(ref _portalSource) is not { HasExited: false } portal || !portal.StartInfo.RedirectStandardInput) return false;
            portal.StandardInput.Write(line + "\n");
            portal.StandardInput.Flush();
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException) { return false; }
    }

    private Task<string> ReadPortalErrorsAsync(Process portal, CancellationToken token) => ReadErrorsAsync(portal, token, line =>
    {
        if (LinuxPortalStream.Parse(line) is not { } stream) return false;
        _portalStream = stream;
        return true;
    });

    private static List<string> LinuxCameraArguments(ScreenEncoderOptions options, string encoder)
    {
        string device = options.Source[7..];
        return FromInput(LinuxCamera.InputArguments(device, options, LinuxCamera.HasMotionJpeg(device)), options, encoder);
    }

    private static List<string> X11CaptureArguments(ScreenEncoderOptions options, string encoder)
    {
        var args = new List<string> { "-f", "x11grab", "-framerate", options.Fps.ToString(CultureInfo.InvariantCulture) };
        string display = Environment.GetEnvironmentVariable("DISPLAY") ?? "";
        if (options.Source.StartsWith("hwnd:", StringComparison.Ordinal))
        {
            var window = long.TryParse(options.Source[5..], NumberStyles.None, CultureInfo.InvariantCulture, out long id)
                ? ScreenCaptureInventory.Windows().FirstOrDefault(item => item.Handle == id) : null;
            if (window == null) throw new ArgumentException("La ventana seleccionada ya no está disponible.");
            args.AddRange(["-window_id", window.Handle.ToString(CultureInfo.InvariantCulture), "-i", display]);
        }
        else
        {
            var area = X11RemoteInput.CaptureArea(options.Source, requireInput: false)
                ?? throw new ArgumentException("La captura X11 requiere el escritorio, un monitor o una ventana disponible.");
            args.AddRange(["-video_size", $"{area.Width}x{area.Height}", "-i", $"{display}+{area.X},{area.Y}"]);
        }
        return FromInput(args, options, encoder);
    }

    private static List<string> FromInput(List<string> input, ScreenEncoderOptions options, string encoder) =>
        ["-hide_banner", "-loglevel", "warning", "-nostdin", .. input, "-vf", ScaleFilter(options),
            .. EncodingArguments(options, encoder), .. ContainerArguments(options.Codec), "pipe:1"];
}
