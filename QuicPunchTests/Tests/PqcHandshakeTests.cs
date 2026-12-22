namespace QuicPunchTests.Tests;
public static class PqcHandshakeTests
{
    public static async Task RunAsync()
    {
        await IdentityV2Tests.RunAsync();
        await NativeBridgeTests.RunAsync();
    }
}
