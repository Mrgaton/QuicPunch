// Entrada para DOTNET_STARTUP_HOOKS: .NET carga este ensamblado en un programa ajeno, sin modificarlo, y llama a
// StartupHook.Initialize antes de su Main. El nombre y la falta de espacio de nombres los impone el runtime.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

internal static class StartupHook
{
    // Los startup hooks no existen en programas recortados ni AOT, que es lo que avisan estos analizadores.
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "Loaded from a file.")]
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Never trimmed.")]
    public static void Initialize()
    {
        // Las dependencias están junto a este ensamblado, no junto al programa.
        string folder = Path.GetDirectoryName(typeof(StartupHook).Assembly.Location)!;
        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            string path = Path.Combine(folder, name.Name + ".dll");
            return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
        };
        Start();
    }

    // Aparte para que sus tipos no se resuelvan antes de poner el manejador.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Start() => QuicNet.Warp.AddOn.WarpAddOn.Start(
        Environment.GetEnvironmentVariable("QUICNET_WARP_ACCEPT_TERMS") == "1",
        new() { AccountPath = Environment.GetEnvironmentVariable("QUICNET_WARP_ACCOUNT") });
}
