using System.Net;
using System.Net.Sockets;
using DidComm.Exceptions;
using DidComm.Extensions.DependencyInjection;
using DidComm.Facade;
using DidComm.Messages;
using DidComm.TestSupport;
using DidComm.Transports;
using DidComm.Transports.Http;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DidComm.InteropTests.Transports;

/// <summary>
/// The contract <see cref="IDidCommTransport.SendAsync"/> documents, on the real connection path and
/// through <see cref="ITransportRouter.SendAsync"/>: a failure to connect surfaces as
/// <see cref="TransportException"/>, both a refused connection and the connect-time SSRF refusal.
/// <c>HttpTransportSendFailureTests</c> covers every other way a send fails without an answer.
/// </summary>
public sealed class HttpTransportConnectFailureContractTests
{
    [Theory]
    [InlineData(true)]  // the default policy: the connect-time SSRF guard refuses the loopback address
    [InlineData(false)] // no SSRF block: the connection itself is refused (nothing listens on the port)
    public async Task Connect_failure_surfaces_as_TransportException(bool blockPrivateNetworks)
    {
        var services = new ServiceCollection();
        services.AddDidComm(b =>
        {
            // AddDidComm's registration check needs a resolver and a secrets resolver; only the
            // transport router is used here.
            b.UseNetDidResolver();
            b.UseSecretsResolver(new InMemorySecretsResolver());
            b.UseHttpTransport(o =>
            {
                o.AllowedSchemes = new[] { "http", "https" };
                o.MaxRetryAttempts = 0;
            });
        });
        services.Configure<DidCommOptions>(o => o.OutboundEndpointPolicy.BlockPrivateNetworks = blockPrivateNetworks);
        await using var sp = services.BuildServiceProvider();
        var router = sp.GetRequiredService<ITransportRouter>();

        var request = new TransportRequest(
            new Uri($"http://127.0.0.1:{ClosedLoopbackPort()}/didcomm"), new byte[] { 1 }, MediaTypes.Encrypted);

        await ((Func<Task>)(() => router.SendAsync(request, CancellationToken.None)))
            .Should().ThrowExactlyAsync<TransportException>();
    }

    // A loopback port nothing listens on: bind one, read it, release it.
    private static int ClosedLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
