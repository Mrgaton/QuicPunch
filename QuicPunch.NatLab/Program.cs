// Laboratorio de NAT difícil. Guía: doc/discovery/hard-nat-lab.md
using System.Globalization;
using QuicPunch.NatLab;

string command = args.FirstOrDefault() ?? "";
int Number(int index, int fallback) => args.Length > index ? int.Parse(args[index], CultureInfo.InvariantCulture) : fallback;

// Las dos identidades a la vez, con un solo túnel abierto en cada una.
static Task Both(Func<string, Task> run) => Task.WhenAll(run("a"), run("b"));

switch (command)
{
    case "register":
        foreach (string name in new[] { "a", "b" })
        {
            await using var node = await WarpNode.OpenWarpAsync(name, register: true);
            Console.WriteLine($"Identidad '{name}' lista y túnel abierto.");
        }
        break;
    case "measure":
        foreach (string name in args.Length > 1 ? args[1..] : ["a", "b"])
        {
            await using var node = await LabNode.OpenAsync(name);
            await Measure.RunAsync(node);
        }
        break;
    case "survey":
        await Both(name => Survey.RunAsync(name, Number(1, 14)));
        break;
    case "filtering":
    {
        await using var a = await LabNode.OpenAsync("a");
        await using var b = await LabNode.OpenAsync("b");
        await Filtering.RunAsync(a, b);
        break;
    }
    case "limits":
        await Both(async name =>
        {
            foreach (int rate in name == "a" ? [100, 250] : new[] { 400, 1000 }) await Limits.NewFlowsAsync(name, rate, 4);
        });
        break;
    case "icmp":
        await Limits.IcmpAsync("a", System.Net.IPAddress.Parse("8.8.8.8"));
        break;
    case "clock":
        await Both(name => ClockSearch.RunAsync(name, Number(1, 13)));
        break;
    case "phase-check":
        await Both(name => Phase.CheckAsync(name, Number(1, 100), 120));
        break;
    case "lifetime":
        await Task.WhenAll(Phase.LifetimeAsync("a", false), Phase.LifetimeAsync("b", true));
        break;
    case "trials":
        await Trials.RunAsync(args[1].Split(','), Number(2, 250), Number(3, 2), Number(4, 6));
        break;
    case "connect":
        await Connect.RunAsync(Number(1, 5), 250, 6, Number(2, 2), Number(3, 400));
        break;
    case "phase":
        for (int i = 0; i < Number(1, 1); i++) await Phase.RunAsync(4, Number(2, 7));
        break;
    case "count":
        for (int i = 0; i < Number(4, 1); i++) await Phase.CountAsync(args[1] == "block", args[2] == "block", Number(3, 4));
        break;
    case "destinations": // interfaz  archivo.csv
        await Mobile.DestinationsAsync(args[1], args[2]);
        break;
    case "mobile-filtering": // interfaz movil  interfaz de casa
        await Mobile.FilteringAsync(args[1], args[2]);
        break;
    case "exit-rule": // interfaz
        await Mobile.RuleAsync(args[1]);
        break;
    case "mobile-home": // interfaz movil  interfaz de casa  [intentos]
        await Mobile.HomeAsync(args[1], args[2], Number(3, 8));
        break;
    case "mobile-warp": // interfaz movil  identidad WARP  block|spread  [intentos]  [segundos]  [IP de salida de WARP]
        await Mobile.WarpAsync(args[1], args[2], args[3] == "block", Number(4, 5), Number(5, 5), args.ElementAtOrDefault(6));
        break;
    case "load": // interfaz  interfaz de casa  ritmos...
        await Mobile.LoadAsync(args[1], args[2], [.. args[3..].Select(int.Parse)]);
        break;
    case "dead": // interfaz  sockets  archivo.csv
        await Mobile.DeadAsync(args[1], Number(2, 8), args[3]);
        break;
    case "trace": // interfaz movil  interfaz de casa  [caminos]  [primeros juntos]  [bytes]
        await Mobile.TraceAsync(args[1], args[2], Number(3, 12), Number(4, 0), Number(5, 40));
        break;
    case "simulate":
        Simulate.RunAll();
        break;
    default:
        Console.WriteLine("""
            register                                    Crea las dos identidades. Acepta las condiciones de Cloudflare.
            measure | survey [sesiones] | filtering     Cómo reparte y filtra el NAT.
            limits | icmp | lifetime | clock [segundos] Ritmo admitido, avisos ICMP, caducidad y reloj del reparto.
            phase-check [flujos]                        Cuántos flujos caen en el bloque previsto.
            connect [veces] [segundos] [paquetes/s]     Bloque contra bloque, de cero a conectado, y calidad del camino.
            trials saturate,block,birthday [ritmo] [intentos] [segundos]
            phase [veces] [ciclos]                      Disperso contra disperso, por fase.
            count block|spread block|spread [ciclos] [veces]
            destinations | exit-rule | mobile-filtering Cómo elige el operador móvil la IP de salida y qué filtra. Con el nombre de la interfaz.
            mobile-home movil casa [intentos]           Móvil contra un router estable: qué caminos abren y cuáles siguen vivos.
            mobile-warp movil a@wlan0 block|spread [intentos] [segundos] [IP de WARP]
            dead | trace | load                         Asignaciones que enmudecen, paquete a paquete, y coste de abrir muchas.
            simulate                                    Los demás tipos de NAT, sin red.
            """);
        break;
}
