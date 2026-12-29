using System.Net;
using DidComm.Exceptions;
using Polly;
using Polly.CircuitBreaker;
using Polly.Retry;
using Polly.Timeout;

namespace DidComm.Transports.Http;

/// <summary>
/// Builds the Polly resilience pipeline applied to every outbound HTTP request from
/// <see cref="HttpDidCommTransport"/> (FR-TRN-08). Order of strategies (outer-to-inner):
/// <list type="number">
///   <item>Retry — exponential backoff with jitter on a transient failure: a failed connection, a timeout, a 5xx or a 408.</item>
///   <item>Circuit breaker — opens when every attempt of the window failed and there were at least <see cref="HttpTransportOptions.CircuitBreakerFailureThreshold"/> of them, half-open after the cooldown.</item>
///   <item>Timeout — caps each individual attempt at <see cref="HttpTransportOptions.RequestTimeout"/>.</item>
/// </list>
/// A refusal is not a transient failure (#129): it is tried once and the breaker does not count it. See
/// <see cref="IsRefusal"/>.
/// </summary>
internal static class HttpResiliencePipelineFactory
{
    /// <summary>Check <paramref name="options"/> now, and build pipelines from them on demand.</summary>
    /// <param name="options">The transport's options; later changes to them have no effect.</param>
    /// <param name="circuitBreaker"><c>false</c> for retry and timeout only (a destination that is not remembered).</param>
    /// <returns>
    /// Builds a new pipeline each time it is called: with a circuit breaker of its own, or with none when
    /// <paramref name="circuitBreaker"/> is <c>false</c>.
    /// </returns>
    internal static Func<ResiliencePipeline<HttpResponseMessage>> Create(HttpTransportOptions options, bool circuitBreaker = true)
    {
        ArgumentNullException.ThrowIfNull(options);

        var circuit = new CircuitBreakerStrategyOptions<HttpResponseMessage>
        {
            ShouldHandle = static args => new ValueTask<bool>(IsTransient(args.Outcome)),
            FailureRatio = 1.0,
            // Polly requires MinimumThroughput >= 2; clamp so a small configured threshold can't
            // throw a ValidationException at pipeline construction.
            MinimumThroughput = Math.Max(2, options.CircuitBreakerFailureThreshold),
            BreakDuration = options.CircuitBreakerOpenDuration,
            // SamplingDuration must be >= 500 ms (Polly invariant) and is the rolling window
            // the failure ratio + minimum throughput are evaluated over. Use the break duration
            // as a reasonable default.
            SamplingDuration = options.CircuitBreakerOpenDuration < TimeSpan.FromMilliseconds(500)
                ? TimeSpan.FromMilliseconds(500)
                : options.CircuitBreakerOpenDuration,
        };

        var timeout = new TimeoutStrategyOptions
        {
            Timeout = options.RequestTimeout,
        };

        var builder = new ResiliencePipelineBuilder<HttpResponseMessage>();
        if (options.MaxRetryAttempts > 0)
        {
            builder.AddRetry(new RetryStrategyOptions<HttpResponseMessage>
            {
                ShouldHandle = static args => new ValueTask<bool>(
                    args.Outcome.Exception is TaskCanceledException || IsTransient(args.Outcome)),
                MaxRetryAttempts = options.MaxRetryAttempts,
                BackoffType = DelayBackoffType.Exponential,
                Delay = options.RetryBaseDelay,
                UseJitter = true,
            });
        }
        if (circuitBreaker)
            builder.AddCircuitBreaker(circuit);
        builder.AddTimeout(timeout);
        return builder.Build;
    }

    /// <summary>
    /// Whether an attempt failed in a way another attempt can cure. The retry and the circuit breaker
    /// both ask this, so they can't disagree about a refusal; the retry also repeats an attempt that
    /// ended in a <see cref="TaskCanceledException"/> (for example the client's own timeout).
    /// </summary>
    /// <param name="outcome">What the attempt ended with.</param>
    private static bool IsTransient(Outcome<HttpResponseMessage> outcome) => outcome switch
    {
        { Exception: HttpRequestException error } => !IsRefusal(error),
        { Exception: TimeoutRejectedException } => true,
        { Result: { } response } => IsTransient(response),
        _ => false,
    };

    /// <summary>
    /// Whether the destination was refused, so that another attempt gets the same answer: by the
    /// outbound endpoint check when the connection opened (FR-TRN-13), or by the host's proxy. The
    /// check runs in the handler's connect callback, the library's or a host's own, and the handler
    /// wraps what the callback throws. The check marks its refusal, because the type is not enough: a
    /// host's callback may throw a <see cref="TransportException"/> for a failure that passes.
    /// </summary>
    /// <param name="error">What the handler threw.</param>
    private static bool IsRefusal(HttpRequestException error) =>
        error.InnerException is TransportException { RefusedAtConnect: true } || TrustedProxyRoute.IsRefusal(error);

    private static bool IsTransient(HttpResponseMessage response)
    {
        var status = (int)response.StatusCode;
        return status >= 500 || response.StatusCode == HttpStatusCode.RequestTimeout;
    }
}
