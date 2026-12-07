using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Unilens.Daemon;

/// <summary>
/// The requests the daemon's MCP servers have received and not yet answered, across connections. When the daemon stops
/// it stops taking requests and waits for these to be answered before it closes the connections, so a refactoring that
/// is writing files still reports what it wrote. A <c>subscriptions/listen</c> request is not counted: it is answered only
/// when its connection closes.
/// </summary>
internal sealed class InFlightRequests
{
    private readonly ConcurrentDictionary<(int Connection, RequestId Id), byte> _requests = new();
    private int _lastConnection;
    private volatile bool _draining;

    /// <summary>Whether any request is still unanswered.</summary>
    public bool IsEmpty => _requests.IsEmpty;

    /// <summary>Adds the filters that track the requests of one connection to its server options; returns its number.</summary>
    public int Track(McpServerOptions options)
    {
        int connection = Interlocked.Increment(ref _lastConnection);
        options.Filters.Message.IncomingFilters.Add(next => async (context, cancellationToken) =>
        {
            switch (context.JsonRpcMessage)
            {
                case JsonRpcRequest { Method: RequestMethods.SubscriptionsListen }:
                    // A client holds it open for notifications until the connection closes (MCP 2026-07-28): no work to
                    // wait for, and every stop would otherwise wait out the whole drain.
                    break;
                case JsonRpcRequest request:
                    if (_draining)
                    {
                        // Not started, so not answered: the proxy fails it when the connection closes, and it is safe to send
                        // again.
                        return;
                    }

                    _requests.TryAdd((connection, request.Id), 0);
                    break;
                case JsonRpcNotification { Method: NotificationMethods.CancelledNotification } notification:
                    // A cancelled request gets no answer.
                    if (ReadRequestId(notification.Params?["requestId"]) is { } requestId)
                    {
                        _requests.TryRemove((connection, requestId), out _);
                    }

                    break;
            }

            await next(context, cancellationToken).ConfigureAwait(false);
        });
        options.Filters.Message.OutgoingFilters.Add(next => async (context, cancellationToken) =>
        {
            await next(context, cancellationToken).ConfigureAwait(false);
            if (context.JsonRpcMessage is JsonRpcResponse or JsonRpcError)
            {
                _requests.TryRemove((connection, ((JsonRpcMessageWithId)context.JsonRpcMessage).Id), out _);
            }
        });
        return connection;
    }

    /// <summary>Forgets the requests of a closed connection: nobody can receive their answers.</summary>
    public void Close(int connection)
    {
        foreach ((int Connection, RequestId Id) key in _requests.Keys.Where(key => key.Connection == connection))
        {
            _requests.TryRemove(key, out _);
        }
    }

    /// <summary>
    /// Stops taking new requests and waits until every request in flight is answered, at most <paramref name="timeout"/>.
    /// False when some are still running.
    /// </summary>
    public async Task<bool> DrainAsync(TimeSpan timeout)
    {
        _draining = true;
        Stopwatch stopwatch = Stopwatch.StartNew();
        while (!_requests.IsEmpty)
        {
            if (stopwatch.Elapsed >= timeout)
            {
                return false;
            }

            await Task.Delay(50).ConfigureAwait(false);
        }

        return true;
    }

    private static RequestId? ReadRequestId(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue(out string? text))
        {
            return new RequestId(text);
        }

        return value.TryGetValue(out long number) ? new RequestId(number) : null;
    }
}
