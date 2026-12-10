using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ConnectNet.Client;

/// <summary>
/// Hands the messages of a stream from the one task that receives them to the caller that
/// reads them, one at a time: the receiver waits until the caller has taken the last one.
/// </summary>
internal sealed class ResponseQueue<T>
{
    private readonly Queue<T> _items = new Queue<T>();
    private readonly SemaphoreSlim _space = new SemaphoreSlim(1, 1);
    // One permit per queued message, plus one for the end of the stream.
    private readonly SemaphoreSlim _available = new SemaphoreSlim(0);
    private bool _completed;
    private Exception? _error;

    /// <summary>Adds a message once the previous one has been read.</summary>
    internal async Task WriteAsync(T item, CancellationToken ct)
    {
        await _space.WaitAsync(ct).ConfigureAwait(false);
        lock (_items)
        {
            _items.Enqueue(item);
        }
        _available.Release();
    }

    /// <summary>
    /// Ends the stream. Messages already queued are still read; after them, a read reports
    /// <paramref name="error"/>, or the end of the stream when it is null.
    /// </summary>
    internal void Complete(Exception? error)
    {
        lock (_items)
        {
            if (_completed)
                return;
            _completed = true;
            _error = error;
        }
        _available.Release();
    }

    /// <summary>Reads the next message. <c>hasItem</c> is false at the end of the stream.</summary>
    internal async Task<(bool hasItem, T item)> ReadAsync(CancellationToken ct)
    {
        await _available.WaitAsync(ct).ConfigureAwait(false);
        Exception? error;
        lock (_items)
        {
            if (_items.Count > 0)
            {
                var item = _items.Dequeue();
                _space.Release();
                return (true, item);
            }
            error = _error;
        }
        // The end stays readable: every later read reports it again.
        _available.Release();
        if (error != null)
            throw error;
        return (false, default!);
    }
}
