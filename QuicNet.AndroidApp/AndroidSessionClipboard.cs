// Portapapeles de Android. Escribir se puede siempre; leer, solo con QuicNet delante, así que enviarlo es un gesto de la persona.
using Android.Content;
using QuicNet.Video;

namespace QuicNet.AndroidApp;

internal sealed class AndroidSessionClipboard(Context context) : IRemoteSessionClipboard
{
    // ClipDescription.EXTRA_IS_SENSITIVE, que existe desde Android 13 y llevan las contraseñas copiadas.
    private const string Sensitive = "android.content.extra.IS_SENSITIVE";
    private long _sequence;

    private ClipboardManager? Manager => context.GetSystemService(Context.ClipboardService) as ClipboardManager;

    public bool CanWatch => false;

    public Task<ClipboardContent?> ReadAsync(long known = -1) => Task.Run(() =>
    {
        long sequence = Interlocked.Increment(ref _sequence);
        if (Manager?.PrimaryClip is not { ItemCount: > 0 } clip) return null;
        if (clip.Description?.Extras?.GetBoolean(Sensitive, false) == true) return new ClipboardContent(sequence, Private: true);
        return ClipboardContent.Of(sequence, clip.GetItemAt(0)?.Text);
    });

    public Task<long?> WriteAsync(string text, Func<bool> permitted) => Task.Run(() =>
    {
        if (Manager is not { } manager || !permitted()) return (long?)null;
        manager.PrimaryClip = ClipData.NewPlainText("QuicNet", text);
        return Interlocked.Increment(ref _sequence);
    });
}
