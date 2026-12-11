using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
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
/// <see cref="ConnectException"/>s pass through untouched, unless the call was canceled
/// or its deadline has passed: such a call ends as that, whatever its last operation reports.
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

    /// <summary>
    /// The time the call has left, in the milliseconds its request states to the server. A
    /// request may be made some time into its call, and is not given again the time that has
    /// passed. Null for a call without a timeout.
    /// </summary>
    /// <exception cref="ConnectException">The call has no time left: no request is made for it.</exception>
    public long? MillisecondsLeft()
    {
        if (_timerCts == null)
        {
            return null;
        }
        var left = _deadlineTimestamp - Stopwatch.GetTimestamp();
        if (left <= 0)
        {
            throw new ConnectException(ConnectCode.DeadlineExceeded, "the call deadline was exceeded");
        }
        // Rounded up, so that a request is not told to end before its call does.
        return (long)Math.Ceiling(left * 1000.0 / Stopwatch.Frequency);
    }

    /// <summary>States <see cref="MillisecondsLeft"/> in Connect-Timeout-Ms.</summary>
    public void AddTimeLeftTo(HttpRequestHeaders headers)
    {
        if (MillisecondsLeft() is long milliseconds)
        {
            headers.Add("Connect-Timeout-Ms", milliseconds.ToString(CultureInfo.InvariantCulture));
        }
    }

    /// <summary>
    /// Ends a response when the call is canceled, so that a read of its body that is waiting
    /// fails at once. The handler is not relied on to end that read for the token: Unity's on
    /// IL2CPP leaves it waiting until the server sends something.
    /// </summary>
    public static CancellationTokenRegistration EndOnCancel(HttpResponseMessage response, CancellationToken ct)
        => ct.Register(static state => ((HttpResponseMessage)state!).Dispose(), response);

    /// <summary>
    /// Waits for <paramref name="task"/> until <paramref name="ct"/> is canceled. The task goes
    /// on: what it produces is for whoever waits for it next.
    /// </summary>
    public static async Task<T> WaitAsync<T>(Task<T> task, CancellationToken ct)
    {
        if (!task.IsCompleted && ct.CanBeCanceled)
        {
            var canceled = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (ct.Register(static state => ((TaskCompletionSource<T>)state!).TrySetCanceled(), canceled))
            {
                if (await Task.WhenAny(task, canceled.Task).ConfigureAwait(false) != task)
                {
                    // Nobody may wait for the task again.
                    _ = task.ContinueWith(
                        static t => _ = t.Exception,
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                    throw new OperationCanceledException(ct);
                }
            }
        }
        return await task.ConfigureAwait(false);
    }

    /// <summary>Exception filter companion for <see cref="Normalize"/>.</summary>
    /// <param name="operation">A token the failed operation ran under besides the call's own.</param>
    public bool ShouldNormalize(Exception ex, CancellationToken operation = default)
        => Over(operation)
            || ex is OperationCanceledException || ex is HttpRequestException || ex is IOException
            || ex is FormatException || ex is JsonException;

    /// <param name="operation">A token the failed operation ran under besides the call's own.</param>
    public Exception Normalize(Exception ex, CancellationToken operation = default)
    {
        // A call that is over has its response ended under it. What its last operation reports
        // then is what that left behind: a read that failed, a body that seems to stop.
        if (ex is OperationCanceledException || Over(operation))
        {
            return DeadlineExpired || EndedAtItsTimeout(ex)
                ? new ConnectException(ConnectCode.DeadlineExceeded, "the call deadline was exceeded")
                : new ConnectException(ConnectCode.Canceled, "the call was canceled");
        }

        switch (ex)
        {
            case ConnectException:
                return ex;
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

    // A handler that ends a request at the time the call gave it, which it reads from the
    // request, says so as HttpClient does for a timeout of its own. Its timer and the clock
    // here need not agree to the tick on whether that time has come.
    private static bool EndedAtItsTimeout(Exception ex)
        => ex is OperationCanceledException && ex.InnerException is TimeoutException;

    // Canceled, or out of time. The clock is asked besides the token because the timer behind
    // the token does not fire on every runtime: on Unity WebGL none does.
    private bool Over(CancellationToken operation)
        => Token.IsCancellationRequested || operation.IsCancellationRequested || DeadlineExpired;

    public void Dispose()
    {
        _linkedCts?.Dispose();
        _timerCts?.Dispose();
    }
}
