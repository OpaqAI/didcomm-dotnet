using System.Net;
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
/// FR-TRN-13: an <c>http(s)</c> or <c>ws(s)</c> address without a host is refused before the trusted
/// proxy is asked. .NET parses such an address (its host is one invisible character) and reports an
/// empty host.
/// </summary>
public sealed class HostlessAddressTests
{
    private const string NoHost = "Refusing to send: the destination address has no host.";

    [Theory]
    [InlineData("http")]
    [InlineData("https")]
    public async Task Http_refuses_it_before_the_proxy_is_asked(string scheme)
    {
        await using var proxy = new StandInProxy(c => c.StatusAsync("202 Accepted", "Content-Length: 0", "Connection: close"));
        await using var sp = Build(o => o.TrustedProxy = new WebProxy(proxy.Address()));
        var transport = sp.GetRequiredService<IDidCommTransport>();

        var thrown = await Record.ExceptionAsync(() => SendAsync(transport, scheme + "://\u200F/inbox"));

        thrown.Should().BeOfType<TransportException>().Which.Message.Should().Be(NoHost);
        proxy.Accepted.Should().Be(0);
    }

    [Theory]
    [InlineData("ws")]
    [InlineData("wss")]
    public async Task WebSocket_refuses_it_before_the_proxy_is_asked(string scheme)
    {
        await using var proxy = new StandInProxy(c => c.StatusAsync("502 Bad Gateway"));
        await using var transport = new WebSocketDidCommTransport(Options.Create(new WebSocketTransportOptions
        {
            AllowedSchemes = new[] { "ws", "wss" },
            TrustedProxy = new WebProxy(proxy.Address()),
        }));

        var thrown = await Record.ExceptionAsync(() => transport.SendAsync(
            new TransportRequest(new Uri(scheme + "://\u200F/inbox"), new byte[] { 1 }, "application/didcomm-encrypted+json"), default));

        thrown.Should().BeOfType<TransportException>().Which.Message.Should().Be(NoHost);
        proxy.Accepted.Should().Be(0);
    }
}
