// Contesta las llamadas de la notificación con la actividad visible y el micrófono autorizado.
using Android.App;
using Android.Widget;
using QuicNet.WebUi;

namespace QuicNet.AndroidApp;

public partial class MainActivity
{
    private async Task AnswerIncomingCallAsync(WebUiServer.PendingPetitionItem call)
    {
        try
        {
            if (!await RequestNativeCapturePermissionAsync(Android.Manifest.Permission.RecordAudio, CancellationToken.None))
            {
                Toast.MakeText(this, "Permite el acceso al micrófono para contestar.", ToastLength.Long)?.Show();
                return;
            }

            // Permission results can arrive just before the activity resumes.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            if (await WaitForForegroundAsync(timeout.Token) != this || call.Tcs.Task.IsCompleted ||
                ((KeyguardManager)GetSystemService(KeyguardService)!).IsKeyguardLocked) return;

            StartNodeService();
            WebUiServer.TryRespondToCall(call, accept: true);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            QuicNet.Diagnostics.CoreErrorReporter.Report("Contestar llamada", ex);
            Toast.MakeText(this, "No se pudo contestar la llamada.", ToastLength.Short)?.Show();
        }
    }
}
