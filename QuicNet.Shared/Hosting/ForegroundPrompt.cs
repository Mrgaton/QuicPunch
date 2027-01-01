namespace QuicNet.Hosting;

/// <summary>
/// Windows deja parpadeando en la barra de tareas la autorización que pide un programa que no está delante. El núcleo no tiene
/// ventana, así que antes de pedirla toma el sitio de la suya.
/// </summary>
internal static class ForegroundPrompt
{
    internal static Func<Task>? Take { get; set; }

    internal static void Prepare()
    {
        // Solo es una ayuda: sin ella la autorización se pide igual.
        try { Take?.Invoke().Wait(TimeSpan.FromSeconds(1)); }
        catch (AggregateException) { }
    }
}
