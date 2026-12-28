namespace DidComm.Transports;

/// <summary>
/// Picks the right <see cref="IDidCommTransport"/> for a target URI (FR-TRN-01) and hands off
/// the send. Registered as a singleton; injected into <see cref="Facade.DidCommClient"/>.
/// </summary>
/// <example>
/// Exercised implicitly by <c>samples/02-Cookbook</c> (section P) — the facade routes by endpoint scheme.
/// </example>
public interface ITransportRouter
{
    /// <summary>
    /// Find a transport whose <see cref="IDidCommTransport.CanHandle"/> accepts
    /// <paramref name="request"/>.Endpoint and send via it. Throws
    /// <see cref="Exceptions.TransportException"/> when no registered transport accepts the
    /// endpoint scheme.
    /// </summary>
    /// <param name="request">The packed envelope + destination URI + media type.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="Exceptions.TransportException">
    /// No registered transport accepts the endpoint's scheme, or the transport's send failed (a failed
    /// connection, no answer in time and an open circuit breaker included; see
    /// <see cref="IDidCommTransport.SendAsync"/>).
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<TransportResult> SendAsync(TransportRequest request, CancellationToken ct);
}
