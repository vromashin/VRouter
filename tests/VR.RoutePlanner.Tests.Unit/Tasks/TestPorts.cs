using System.Net;
using System.Net.Sockets;

namespace VR.RoutePlanner.Tests.Unit.Tasks;

/// <summary>
/// Свободный порт на <c>127.0.0.1</c> для тестов прослушивателя снимка очереди и прокси Api.
/// </summary>
internal static class TestPorts
{
    /// <summary>Занимает порт на мгновение и отдает его номер свободным.</summary>
    /// <returns>Свободный порт.</returns>
    internal static int Free()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();

        try
        {
            return ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        finally
        {
            probe.Stop();
        }
    }
}