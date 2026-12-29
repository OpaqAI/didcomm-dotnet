using System.Net;
using System.Net.WebSockets;
using System.Text;
using AwesomeAssertions;
using DidComm.Exceptions;
using DidComm.InteropTests.Transports.Proxy;
using DidComm.Transports;
using DidComm.Transports.WebSocket;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;
using static DidComm.InteropTests.Transports.Proxy.HttpTransportHarness;

namespace DidComm.InteropTests.Transports;

/// <summary>
/// FR-TRN-13: an <c>http(s)</c> or <c>ws(s)</c> address without a host is refused before anything is
/// sent, on the first request and after a 307, with the private-network check on or off. .NET parses such
/// an address (its host is one invisible character) and reports an empty host.
/// </summary>
public sealed class HostlessAddressTests
{
    private const string NoHost = "Refusing to send: the destination address has no host.";

    [Theory]
    [InlineData("http", true)]
    [InlineData("http", false)]
    [InlineData("https", true)]
    [InlineData("https", false)]
    public async Task Http_refuses_it_before_the_proxy_is_asked(string scheme, bool blockPrivateNetworks)
    {
        await using var proxy = new StandInProxy(c => c.StatusAsync("202 Accepted", "Content-Length: 0", "Connection: close"));
        await using var sp = HttpThrough(proxy, blockPrivateNetworks);
        var transport = sp.GetRequiredService<IDidCommTransport>();

        var thrown = await Record.ExceptionAsync(() => SendAsync(transport, scheme + "://\u200F/inbox"));

        thrown.Should().BeOfType<TransportException>().Which.Message.Should().Be(NoHost);
        proxy.Accepted.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Http_refuses_it_after_a_307(bool blockPrivateNetworks)
    {
        // In UTF-8, as .NET reads a Location. Every request is answered, so one that went out would show.
        await using var proxy = new StandInProxy(c => c.RequestLine.Contains(PublicHost, StringComparison.Ordinal)
            ? c.WriteAsync(Encoding.UTF8.GetBytes("HTTP/1.1 307 Temporary Redirect\r\nLocation: http://\u200F/inbox\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"))
            : c.StatusAsync("202 Accepted", "Content-Length: 0", "Connection: close"));
        await using var sp = HttpThrough(proxy, blockPrivateNetworks);
        var transport = sp.GetRequiredService<IDidCommTransport>();

        var thrown = await Record.ExceptionAsync(() => SendAsync(transport, $"http://{PublicHost}/inbox"));

        thrown.Should().BeOfType<TransportException>().Which.Message.Should().Be(NoHost);
        proxy.Requests.Should().Equal($"POST http://{PublicHost}/inbox HTTP/1.1");
    }

    [Fact]
    public async Task Http_with_the_private_network_check_off_still_sends_to_a_private_address()
    {
        await using var proxy = new StandInProxy(c => c.StatusAsync("202 Accepted", "Content-Length: 0", "Connection: close"));
        await using var sp = HttpThrough(proxy, blockPrivateNetworks: false);
        var transport = sp.GetRequiredService<IDidCommTransport>();

        (await SendAsync(transport, "http://10.0.0.7/inbox")).Accepted.Should().BeTrue();

        proxy.Requests.Should().Equal("POST http://10.0.0.7/inbox HTTP/1.1");
    }

    [Theory]
    [InlineData("ws", true)]
    [InlineData("ws", false)]
    [InlineData("wss", true)]
    [InlineData("wss", false)]
    public async Task WebSocket_refuses_it_before_the_proxy_is_asked(string scheme, bool blockPrivateNetworks)
    {
        await using var proxy = new StandInProxy(c => c.StatusAsync("502 Bad Gateway"));
        await using var transport = new WebSocketDidCommTransport(Options.Create(new WebSocketTransportOptions
        {
            AllowedSchemes = new[] { "ws", "wss" },
            TrustedProxy = new WebProxy(proxy.Address()),
            OutboundEndpointPolicy = new OutboundEndpointPolicy { BlockPrivateNetworks = blockPrivateNetworks },
        }));

        var thrown = await Record.ExceptionAsync(() => transport.SendAsync(Request(scheme), default));

        thrown.Should().BeOfType<TransportException>().Which.Message.Should().Be(NoHost);
        proxy.Accepted.Should().Be(0);
    }

    [Fact]
    public async Task WebSocket_refuses_it_before_a_Connect_delegate_of_the_host_is_asked()
    {
        var asked = 0;
        await using var transport = new WebSocketDidCommTransport(Options.Create(new WebSocketTransportOptions
        {
            AllowedSchemes = new[] { "ws", "wss" },
            Connect = (_, _, _) =>
            {
                asked++;
                throw new WebSocketException("not reachable");
            },
        }));

        var thrown = await Record.ExceptionAsync(() => transport.SendAsync(Request("wss"), default));

        thrown.Should().BeOfType<TransportException>().Which.Message.Should().Be(NoHost);
        asked.Should().Be(0);
    }

    private static ServiceProvider HttpThrough(StandInProxy proxy, bool blockPrivateNetworks) => Build(o =>
    {
        o.TrustedProxy = new WebProxy(proxy.Address());
        o.OutboundEndpointPolicy = new OutboundEndpointPolicy { BlockPrivateNetworks = blockPrivateNetworks };
    });

    private static TransportRequest Request(string scheme) =>
        new(new Uri(scheme + "://\u200F/inbox"), new byte[] { 1 }, "application/didcomm-encrypted+json");
}
