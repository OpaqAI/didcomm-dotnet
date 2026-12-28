using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Channels;

namespace DidComm.InteropTests.Transports.Proxy;

/// <summary>
/// A loopback stand-in for a forward proxy. It accepts connections, reads the first request head on
/// each (an absolute-form request such as <c>POST http://203.0.113.10/x HTTP/1.1</c>, or
/// <c>CONNECT host:port HTTP/1.1</c>), records its request line, and then hands the connection to the
/// test's <see cref="Respond"/> function. A connection that opens with a SOCKS greeting is recorded as
/// <c>SOCKS4</c> / <c>SOCKS5</c> and handed to <see cref="RespondToSocks"/>, or closed when that is not
/// set. Without a responder it closes every connection at once. With a certificate it speaks TLS, as an
/// <c>https</c> proxy does.
/// </summary>
/// <remarks>
/// L-065: tests wait on what they assert. <see cref="WaitForRequestsAsync"/> completes when the
/// stand-in has <em>recorded</em> that many request lines; <see cref="WaitForAnswersAsync"/> when it
/// has <em>written</em> its answer on that many connections; <see cref="Accepted"/> counts connections
/// before anything is read, for "no connection at all" assertions. Real time is only a hang guard. A
/// client often fails the same way whether the stand-in answered or hung up, so a test about an answer
/// has to wait for the answers and look at them.
/// </remarks>
internal sealed class StandInProxy : IAsyncDisposable
{
    /// <summary>The longest request head the stand-in reads.</summary>
    private const int MaxHead = 64 * 1024;

    private readonly TcpListener _listener;
    private readonly X509Certificate2? _certificate;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _acceptLoop;
    private readonly ConcurrentQueue<string> _requests = new();
    private readonly Channel<(WrittenAnswer? Answer, Exception? Failure)> _answers = Channel.CreateUnbounded<(WrittenAnswer?, Exception?)>();
    private readonly List<(int Count, TaskCompletionSource Signal)> _waiters = new();
    private readonly object _gate = new();
    private int _accepted;

    /// <summary>Start a stand-in on <paramref name="address"/> (IPv4 loopback by default), on a free port.</summary>
    /// <param name="respond">
    /// What to do after a request head was read: write a response, tunnel, or return to close. Called
    /// once per connection, with the recorded request line. <c>null</c> closes every connection.
    /// </param>
    /// <param name="address">The address to listen on.</param>
    /// <param name="certificate">The server certificate for TLS, or <c>null</c> for plain TCP. The caller disposes it.</param>
    public StandInProxy(Func<StandInConnection, Task>? respond = null, IPAddress? address = null, X509Certificate2? certificate = null)
    {
        Respond = respond;
        _certificate = certificate;
        _listener = new TcpListener(address ?? IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    /// <summary>The port the stand-in listens on.</summary>
    public int Port { get; }

    /// <summary>The responder (see the constructor).</summary>
    public Func<StandInConnection, Task>? Respond { get; set; }

    /// <summary>
    /// What to do with a SOCKS connection after its first byte (the version) was read; <c>null</c> closes it.
    /// </summary>
    public Func<StandInConnection, Task>? RespondToSocks { get; set; }

    /// <summary>Connections accepted so far (counted before anything is read).</summary>
    public int Accepted => Volatile.Read(ref _accepted);

    /// <summary>Request lines recorded so far, in arrival order.</summary>
    public IReadOnlyList<string> Requests => _requests.ToArray();

    /// <summary>The proxy address for a <see cref="WebProxy"/>, e.g. <c>http://127.0.0.1:port</c>.</summary>
    /// <param name="scheme">The proxy scheme.</param>
    /// <param name="host">The host spelling to use (defaults to <c>127.0.0.1</c>).</param>
    public Uri Address(string scheme = "http", string host = "127.0.0.1") => new($"{scheme}://{host}:{Port}");

    /// <summary>
    /// Wait until at least <paramref name="count"/> request lines were recorded. <paramref name="hangGuard"/>
    /// bounds the wait only; with a correct product the event is certain.
    /// </summary>
    /// <param name="count">How many recorded requests to wait for.</param>
    /// <param name="hangGuard">The most time to wait before failing the test.</param>
    public Task WaitForRequestsAsync(int count, TimeSpan hangGuard)
    {
        TaskCompletionSource signal;
        lock (_gate)
        {
            if (_requests.Count >= count)
                return Task.CompletedTask;
            signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((count, signal));
        }
        return signal.Task.WaitAsync(hangGuard);
    }

    /// <summary>
    /// Wait until <paramref name="count"/> more responders have finished, and return what each wrote
    /// last. Throws at once, with the reason, for a connection on which the stand-in wrote nothing or
    /// whose responder failed.
    /// </summary>
    /// <param name="count">How many answers to wait for, after those an earlier call waited for.</param>
    /// <param name="hangGuard">The most time to wait before failing the test.</param>
    /// <returns>The answers, in the order the responders finished.</returns>
    public async Task<IReadOnlyList<WrittenAnswer>> WaitForAnswersAsync(int count, TimeSpan hangGuard)
    {
        using var hang = new CancellationTokenSource(hangGuard);
        var answers = new List<WrittenAnswer>(count);
        while (answers.Count < count)
        {
            (WrittenAnswer? Answer, Exception? Failure) next;
            try
            {
                next = await _answers.Reader.ReadAsync(hang.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"The stand-in answered {answers.Count} of {count} connections within the hang guard.");
            }
            answers.Add(next.Answer ?? throw new InvalidOperationException(
                $"The stand-in answered {answers.Count} of {count} connections, then failed: {next.Failure?.Message}", next.Failure));
        }
        return answers;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        try
        {
            await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception)
        {
            // The loop ends with the listener; nothing to keep.
        }
        _stop.Dispose();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception)
            {
                return;
            }
            Interlocked.Increment(ref _accepted);
            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                Stream stream = client.GetStream();
                if (_certificate is not null)
                {
                    var tls = new SslStream(stream);
                    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate }, _stop.Token);
                    stream = tls;
                }
                var head = await ReadHeadAsync(stream, _stop.Token);
                if (head is null)
                    return;
                var connection = new StandInConnection(head, stream, _stop.Token);
                Record(connection.RequestLine);
                var respond = connection.RequestLine.StartsWith("SOCKS", StringComparison.Ordinal) ? RespondToSocks : Respond;
                if (respond is null)
                    throw new InvalidOperationException($"No responder is set for '{connection.RequestLine}'.");
                await respond(connection);
                // A responder that returns has not proved that it answered (L-098): only what it wrote counts.
                if (connection.LastWritten is not { } answer)
                    throw new InvalidOperationException($"The responder for '{connection.RequestLine}' returned without writing an answer.");
                _answers.Writer.TryWrite((answer, null));
            }
            catch (Exception ex)
            {
                // A client that hangs up, a stopping stand-in, or a responder that is wrong. Only a test
                // that waits for the answers can tell whether that matters.
                _answers.Writer.TryWrite((null, ex));
            }
        }
    }

    private void Record(string line)
    {
        List<TaskCompletionSource>? ready = null;
        lock (_gate)
        {
            _requests.Enqueue(line);
            for (var i = _waiters.Count - 1; i >= 0; i--)
            {
                if (_requests.Count >= _waiters[i].Count)
                {
                    (ready ??= new()).Add(_waiters[i].Signal);
                    _waiters.RemoveAt(i);
                }
            }
        }
        if (ready is not null)
        {
            foreach (var signal in ready)
                signal.TrySetResult();
        }
    }

    /// <summary>
    /// Read one request head; a SOCKS greeting becomes <c>SOCKS4</c> or <c>SOCKS5</c>. <c>null</c> when
    /// the client closes first.
    /// </summary>
    internal static async Task<string?> ReadHeadAsync(Stream stream, CancellationToken ct)
    {
        var head = new MemoryStream();
        var one = new byte[1];
        while (head.Length < MaxHead)
        {
            var n = await stream.ReadAsync(one, ct);
            if (n == 0)
                return null;
            if (head.Length == 0 && one[0] is 0x04 or 0x05)
                return one[0] == 0x05 ? "SOCKS5" : "SOCKS4";
            head.WriteByte(one[0]);
            var length = head.Length;
            if (length >= 4)
            {
                var buffer = head.GetBuffer();
                if (buffer[length - 4] == '\r' && buffer[length - 3] == '\n' && buffer[length - 2] == '\r' && buffer[length - 1] == '\n')
                    break;
            }
        }
        return Encoding.ASCII.GetString(head.GetBuffer(), 0, (int)head.Length);
    }

    /// <summary>The first line of <paramref name="head"/>.</summary>
    internal static string RequestLineOf(string head)
    {
        var end = head.IndexOf("\r\n", StringComparison.Ordinal);
        return end < 0 ? head : head[..end];
    }
}

/// <summary>The bytes of one completed write of a responder.</summary>
/// <param name="Bytes">What was written.</param>
internal sealed record WrittenAnswer(byte[] Bytes)
{
    /// <summary>The status of an HTTP answer, for example <c>502 Bad Gateway</c>; <c>null</c> for anything else.</summary>
    public string? Status =>
        StandInProxy.RequestLineOf(Encoding.ASCII.GetString(Bytes)) is var line && line.StartsWith("HTTP/1.1 ", StringComparison.Ordinal) ? line[9..] : null;

    /// <summary>The code of a SOCKS5 reply that names an IPv4 address (ten bytes, RFC 1928 §6); <c>null</c> for anything else.</summary>
    public byte? SocksReply => Bytes is [5, var code, 0, 1, _, _, _, _, _, _] ? code : null;
}

/// <summary>One connection the stand-in accepted, after its first request head was read.</summary>
/// <param name="Head">The request line and the headers, or <c>SOCKS4</c> / <c>SOCKS5</c>.</param>
/// <param name="Stream">The connection.</param>
/// <param name="Stopping">Cancelled when the stand-in is disposed.</param>
internal sealed record StandInConnection(string Head, Stream Stream, CancellationToken Stopping)
{
    /// <summary>The recorded request line.</summary>
    public string RequestLine { get; } = StandInProxy.RequestLineOf(Head);

    /// <summary>Whether the request offers the proxy credentials of the Basic scheme.</summary>
    public bool OffersBasicCredentials => Head.Contains("\r\nProxy-Authorization: Basic ", StringComparison.OrdinalIgnoreCase);

    /// <summary>The last write that completed, or <c>null</c>. What a responder writes to <see cref="Stream"/> itself is not seen.</summary>
    public WrittenAnswer? LastWritten { get; private set; }

    /// <summary>Write <paramref name="bytes"/>, and record them once they were written.</summary>
    /// <param name="bytes">The bytes.</param>
    public async Task WriteAsync(byte[] bytes)
    {
        await Stream.WriteAsync(bytes, Stopping);
        await Stream.FlushAsync(Stopping);
        LastWritten = new WrittenAnswer(bytes);
    }

    /// <summary>Write a raw response, e.g. <c>"HTTP/1.1 202 Accepted\r\nContent-Length: 0\r\n\r\n"</c>.</summary>
    /// <param name="response">The response text.</param>
    public Task WriteAsync(string response) => WriteAsync(Encoding.ASCII.GetBytes(response));

    /// <summary>Answer with a bodiless status line.</summary>
    /// <param name="status">For example <c>"202 Accepted"</c>.</param>
    /// <param name="headers">Extra header lines, each without its line ending.</param>
    public Task StatusAsync(string status, params string[] headers) =>
        WriteAsync($"HTTP/1.1 {status}\r\n{string.Concat(headers.Select(h => h + "\r\n"))}Content-Length: 0\r\n\r\n");

    /// <summary>Read the next request head on this connection (after a CONNECT was answered 200, the tunnelled request).</summary>
    public async Task<string?> ReadNextRequestLineAsync() =>
        await StandInProxy.ReadHeadAsync(Stream, Stopping) is { } head ? StandInProxy.RequestLineOf(head) : null;
}
