using System;
using System.Linq;
using System.Net.Sockets;

namespace QuicPunch.Helpers;

/// <summary>
/// Outside Windows, HttpListener is managed code that forgets the read it had pending when it closes a connection. The
/// task fails later with "Operation canceled" and nobody observes it: closing a browser tab would look like an error.
/// </summary>
internal static class AbandonedSocketRead
{
    internal static bool Matches(Exception? exception) => !OperatingSystem.IsWindows() &&
        exception is AggregateException { InnerExceptions: [SocketException { SocketErrorCode: SocketError.OperationAborted } error] } &&
        // Only inside the framework. An aborted operation that QuicNet code awaited still counts as an error.
        error.StackTrace?.Split('\n').All(line => line.TrimStart() is var frame &&
            (!frame.StartsWith("at ", StringComparison.Ordinal) || frame.StartsWith("at System.", StringComparison.Ordinal))) == true;
}
