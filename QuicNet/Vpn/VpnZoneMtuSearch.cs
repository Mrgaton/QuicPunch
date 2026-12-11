namespace QuicNet.Vpn;

internal static class VpnZoneMtuSearch
{
    internal const int Minimum = 1200;
    internal const int Maximum = 9000;

    public static async Task<int> FindAsync(Func<int, CancellationToken, Task<bool>> probe, CancellationToken token)
    {
        if (!await ConfirmAsync(Minimum, probe, token).ConfigureAwait(false))
            throw new InvalidDataException($"No se ha podido confirmar un tamaño de {Minimum} bytes con el dispositivo.");
        int working = Minimum;
        int upper = Maximum;
        while (working < upper)
        {
            int candidate = working + (upper - working + 1) / 2;
            if (await ConfirmAsync(candidate, probe, token).ConfigureAwait(false)) working = candidate;
            else upper = candidate - 1;
        }

        if (!await ConfirmAsync(working, probe, token).ConfigureAwait(false))
            throw new InvalidDataException("La ruta ha cambiado o la conexión no es estable. Prueba de nuevo.");
        return working;
    }

    private static async Task<bool> ConfirmAsync(int size, Func<int, CancellationToken, Task<bool>> probe, CancellationToken token)
    {
        int passed = 0;
        int failed = 0;
        while (passed < 2 && failed < 2)
        {
            token.ThrowIfCancellationRequested();
            if (await probe(size, token).ConfigureAwait(false)) passed++;
            else failed++;
        }
        return passed == 2;
    }
}
