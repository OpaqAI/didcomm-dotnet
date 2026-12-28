using System.Collections.Concurrent;
using System.Net.WebSockets;
using AwesomeAssertions;
using DidComm.InteropTests.Transports.Proxy;
using DidComm.Transports;
using DidComm.Transports.Http;
using DidComm.Transports.WebSocket;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;
using static DidComm.InteropTests.Transports.Proxy.HttpTransportHarness;

namespace DidComm.InteropTests.Transports;

/// <summary>
/// FR-TRN-15: the HTTP and WebSocket transports keep no cookies. A cookie that a server sets is not sent
/// on the next request, whichever of the transport's own clients makes it.
/// </summary>
public sealed class TransportCookieTests
{
    private const string DidCommEncrypted = "application/didcomm-encrypted+json";

    [Fact]
    public async Task Http_a_cookie_that_a_server_sets_is_not_sent_back()
    {
        await using var server = await CookieServer.StartAsync();
        await using var sp = Build(o => o.OutboundEndpointPolicy = Loopback());
        var transport = sp.GetRequiredService<IDidCommTransport>();

        await SendAsync(transport, $"http://{server.Authority}/first");
        await SendAsync(transport, $"http://{server.Authority}/second");

        server.Requests.Should().Equal("/first: ", "/second: ");
    }

    [Fact]
    public async Task Http_a_cookie_set_with_a_307_is_not_sent_to_the_next_hop()
    {
        await using var server = await CookieServer.StartAsync();
        await using var sp = Build(o => o.OutboundEndpointPolicy = Loopback());

        await SendAsync(sp.GetRequiredService<IDidCommTransport>(), $"http://{server.Authority}/redirect");

        server.Requests.Should().Equal("/redirect: ", "/first: ");
    }

    [Fact]
    public async Task Http_a_host_can_turn_cookies_on_again_on_the_named_client()
    {
        await using var server = await CookieServer.StartAsync();
        await using var sp = Build(
            o => o.OutboundEndpointPolicy = Loopback(),
            services => services.AddHttpClient(HttpDidCommTransport.HttpClientName)
                .UseSocketsHttpHandler((handler, _) => handler.UseCookies = true));
        var transport = sp.GetRequiredService<IDidCommTransport>();

        await SendAsync(transport, $"http://{server.Authority}/first");
        await SendAsync(transport, $"http://{server.Authority}/second");

        server.Requests.Should().Equal("/first: ", "/second: visited=yes");
    }

    [Fact]
    public async Task WebSocket_a_cookie_that_a_server_sets_is_not_sent_with_the_next_handshake()
    {
        await using var server = await CookieServer.StartAsync();
        await using var transport = new WebSocketDidCommTransport(Options.Create(new WebSocketTransportOptions
        {
            AllowedSchemes = new[] { "ws" },
            MaxReconnectAttempts = 0,
            OutboundEndpointPolicy = Loopback(),
        }));

        // One connection is kept per endpoint, so the second path is what causes a second handshake.
        await transport.SendAsync(new TransportRequest(new Uri($"ws://{server.Authority}/first"), "{}"u8.ToArray(), DidCommEncrypted), default).WaitAsync(HangGuard);
        await transport.SendAsync(new TransportRequest(new Uri($"ws://{server.Authority}/second"), "{}"u8.ToArray(), DidCommEncrypted), default).WaitAsync(HangGuard);

        server.Requests.Should().Equal("/first: ", "/second: ");
    }

    private static OutboundEndpointPolicy Loopback() => new() { BlockPrivateNetworks = false };

    /// <summary>
    /// A loopback server that sets a cookie on every answer and records the path and the <c>Cookie</c>
    /// header of every request. A request is recorded before it is answered, so it is there once the
    /// send has returned. <c>/redirect</c> answers <c>307</c> to <c>/first</c>.
    /// </summary>
    private sealed class CookieServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly ConcurrentQueue<string> _requests = new();

        private CookieServer(WebApplication app)
        {
            _app = app;
            app.UseWebSockets();
            app.Run(AnswerAsync);
        }

        public string Authority => new Uri(_app.Urls.Single()).Authority;

        public IReadOnlyCollection<string> Requests => _requests;

        public static async Task<CookieServer> StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var server = new CookieServer(builder.Build());
            await server._app.StartAsync();
            return server;
        }

        public ValueTask DisposeAsync() => _app.DisposeAsync();

        private async Task AnswerAsync(HttpContext context)
        {
            _requests.Enqueue($"{context.Request.Path}: {context.Request.Headers.Cookie}");
            context.Response.Headers.SetCookie = "visited=yes; Path=/";
            if (context.WebSockets.IsWebSocketRequest)
            {
                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                var buffer = new byte[1024];
                while ((await socket.ReceiveAsync(buffer, context.RequestAborted)).MessageType != WebSocketMessageType.Close)
                {
                }
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, context.RequestAborted);
                return;
            }
            if (context.Request.Path == "/redirect")
            {
                context.Response.StatusCode = StatusCodes.Status307TemporaryRedirect;
                context.Response.Headers.Location = "/first";
                return;
            }
            context.Response.StatusCode = StatusCodes.Status202Accepted;
        }
    }
}
