namespace QuicNet.Video;

/// <summary>
/// A thread of its own for the pictures of this computer, before the rest of the programs. On the shared threads of the
/// runtime a busy moment of the application, or of a game, would delay the next picture.
/// </summary>
internal static class CaptureThread
{
    // Without the multimedia scheduler of Windows: while it is used, Windows slows down the other connections of the computer.
    internal static Task RunAsync(Action work)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { work(); done.SetResult(); }
            catch (Exception error) { done.SetException(error); }
        }) { IsBackground = true, Name = "Captura de pantalla", Priority = ThreadPriority.Highest };
        thread.Start();
        return done.Task;
    }
}
