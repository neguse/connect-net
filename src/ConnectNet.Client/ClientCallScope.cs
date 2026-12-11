using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using Google.Protobuf;

namespace ConnectNet.Client;

/// <summary>
/// Per-call scope that enforces <see cref="CallOptions.Timeout"/> locally and normalizes
/// the failures of a call into <see cref="ConnectException"/>, so that the peer does not
/// choose the exception type a caller has to catch: deadline expiry maps to
/// <see cref="ConnectCode.DeadlineExceeded"/>, caller cancellation to
/// <see cref="ConnectCode.Canceled"/>, a request that fails or a connection that ends part
/// way through the response to <see cref="ConnectCode.Unavailable"/>, and a message that
/// does not decode to <see cref="ConnectCode.InvalidArgument"/>. Existing
/// <see cref="ConnectException"/>s pass through untouched.
/// </summary>
internal sealed class ClientCallScope : IDisposable
{
    private readonly CancellationTokenSource? _timerCts;
    private readonly CancellationTokenSource? _linkedCts;
    private readonly long _deadlineTimestamp;

    /// <summary>Token to use for all I/O belonging to the call.</summary>
    public CancellationToken Token { get; }

    public ClientCallScope(TimeSpan? timeout, CancellationToken userToken)
    {
        if (timeout is TimeSpan value)
        {
            // The timer gets its own CTS (not linked to the user token) so that
            // "the deadline fired" can be read off unambiguously in DeadlineExpired.
            _timerCts = new CancellationTokenSource();
            _timerCts.CancelAfter(value);
            _linkedCts = CancellationTokenSource.CreateLinkedTokenSource(userToken, _timerCts.Token);
            Token = _linkedCts.Token;
            _deadlineTimestamp = Stopwatch.GetTimestamp()
                + (long)(value.TotalSeconds * Stopwatch.Frequency);
        }
        else
        {
            Token = userToken;
        }
    }

    // The elapsed-time fallback covers callers that run their own timer and cancel the
    // user token exactly at the deadline: losing that race must not turn a deadline
    // expiry into Canceled.
    private bool DeadlineExpired =>
        _timerCts != null
        && (_timerCts.IsCancellationRequested || Stopwatch.GetTimestamp() >= _deadlineTimestamp);

    /// <summary>Exception filter companion for <see cref="Normalize"/>.</summary>
    public static bool ShouldNormalize(Exception ex)
        => ex is OperationCanceledException || ex is HttpRequestException || ex is IOException
            || ex is FormatException || ex is JsonException;

    public Exception Normalize(Exception ex)
    {
        switch (ex)
        {
            case ConnectException:
                return ex;
            case OperationCanceledException when DeadlineExpired:
                return new ConnectException(ConnectCode.DeadlineExceeded, "the call deadline was exceeded");
            case OperationCanceledException:
                return new ConnectException(ConnectCode.Canceled, "the call was canceled");
            case HttpRequestException:
                return new ConnectException(ConnectCode.Unavailable, $"transport error: {ex.Message}", ex);
            // A message that does not decode. Google.Protobuf's two exceptions derive from
            // IOException, so they are told apart from a failed connection here.
            case InvalidProtocolBufferException:
            case InvalidJsonException:
            case FormatException:
            case JsonException:
                return new ConnectException(ConnectCode.InvalidArgument, $"unmarshal message: {ex.Message}", ex);
            case IOException:
                return new ConnectException(ConnectCode.Unavailable, $"transport error: {ex.Message}", ex);
            default:
                return ex;
        }
    }

    public void Dispose()
    {
        _linkedCts?.Dispose();
        _timerCts?.Dispose();
    }
}
