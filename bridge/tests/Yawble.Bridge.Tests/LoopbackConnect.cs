using System.Net;
using System.Net.Sockets;
using Xunit;

namespace Yawble.Bridge.Tests;

/// <summary>
/// Whether a TCP connect to a listener on 127.0.0.1 is allowed here. The agent sandbox refuses it with
/// WSAEACCES (SocketError.AccessDenied); on a normal machine it connects.
/// </summary>
internal static class LoopbackConnect
{
    public const string Reason =
        "the sandbox refuses TCP connects to a 127.0.0.1 listener here (WSAEACCES); runs on the host";

    private static readonly Lazy<bool> Probe = new(ProbeConnect, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>False only when a plain IPv4 loopback connect is refused with AccessDenied (probed once per test run).</summary>
    public static bool Works => Probe.Value;

    /// <summary>Skips the test when loopback connects are refused here.</summary>
    public static void Require() => Assert.SkipUnless(Works, Reason);

    private static bool ProbeConnect()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            socket.Connect(IPAddress.Loopback, port);
            return true;
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.AccessDenied)
        {
            return false;
        }
        catch (SocketException)
        {
            // Any other failure is not the sandbox refusal: let the tests run and report it.
            return true;
        }
        finally
        {
            listener.Stop();
        }
    }
}
