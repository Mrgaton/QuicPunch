namespace QuicNet;

/// <summary>Con qué se arranca el núcleo. El guardián recibe lo mismo y se lo pasa.</summary>
/// <param name="Data">Nulo usa el perfil del usuario.</param>
internal sealed record EngineOptions(string? Data = null)
{
    internal const string Core = "--engine-core", Guard = "--engine-guard", DataOption = "--data", BrowserOption = "--browser",
        StartupOption = "--startup", ShowOption = "--show", HealthOption = "--update-health", GuardOption = "--guard-channel";

    /// <summary>La interfaz se abre en el navegador en vez de en una ventana.</summary>
    internal bool Browser { get; init; }
    /// <summary>Al entrar en la sesión: la ventana solo se abre si QuicNet no puede quedarse en segundo plano.</summary>
    internal bool Startup { get; init; }
    /// <summary>Abre la ventana sin que nadie lo pida por el canal.</summary>
    internal bool Show { get; init; }
    /// <summary>El archivo con el que una versión nueva confirma que funciona.</summary>
    internal string? UpdateHealth { get; init; }
    /// <summary>En primer plano para systemd, un contenedor u otro supervisor: escribe su registro y no se instala versiones.</summary>
    internal bool Foreground { get; init; }
    /// <summary>Una sesión temporal, con la ventana en el mismo proceso.</summary>
    internal bool Temporary { get; init; }

    /// <summary>Por dónde el guardián presta la pantalla bloqueada. Solo cuando tiene permiso para hacerlo.</summary>
    internal string? GuardChannel { get; init; }

    internal IEnumerable<string> Arguments(string role)
    {
        yield return role;
        if (Data != null) { yield return DataOption; yield return Data; }
        if (Browser) yield return BrowserOption;
        if (Startup) yield return StartupOption;
        if (Show) yield return ShowOption;
        if (GuardChannel != null) { yield return GuardOption; yield return GuardChannel; }
        if (UpdateHealth != null) { yield return HealthOption; yield return UpdateHealth; }
    }

    internal static EngineOptions Parse(string[] args)
    {
        var options = new EngineOptions();
        for (int i = 0; i < args.Length; i++)
            options = args[i] switch
            {
                DataOption when i + 1 < args.Length => options with { Data = Path.GetFullPath(args[++i]) },
                HealthOption when i + 1 < args.Length => options with { UpdateHealth = args[++i] },
                GuardOption when i + 1 < args.Length => options with { GuardChannel = args[++i] },
                BrowserOption => options with { Browser = true },
                StartupOption => options with { Startup = true },
                ShowOption => options with { Show = true },
                _ => options
            };
        return options;
    }

    /// <summary>La carpeta con la identidad y los datos.</summary>
    internal string Directory => Data ?? AppProfile.Resolve(QuicPunch.QuicPunch.AppDataPath).Directory;
}
