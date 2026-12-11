using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;

namespace ConnectNet.Validation.Interceptors;

/// <summary>
/// Validates the request messages of an RPC before the service reads them: the request of a
/// unary RPC, and every request message of a streaming RPC as it arrives.
/// </summary>
public class ValidateInterceptor : IStreamingServerInterceptor
{
    private readonly ProtoValidator _validator;

    public ValidateInterceptor() : this(new ProtoValidator()) { }

    public ValidateInterceptor(ProtoValidator validator)
    {
        _validator = validator ?? throw new ArgumentNullException(nameof(validator));
    }

    public async Task<IMessage> InterceptUnaryAsync(
        UnaryServerContext context,
        Func<UnaryServerContext, Task<IMessage>> next)
    {
        Validate(context.Request, context.Context.CancellationToken);
        return await next(context);
    }

    public IAsyncEnumerable<IMessage> InterceptStreaming(
        StreamingServerContext context,
        Func<StreamingServerContext, IAsyncEnumerable<IMessage>> next)
    {
        context.Requests = Validated(context.Requests, context.Context.CancellationToken);
        return next(context);
    }

    /// <summary>
    /// <paramref name="requests"/>, each message validated before it is handed on. A message
    /// that is not valid ends the stream with the error, so the service reads none after it.
    /// </summary>
    private async IAsyncEnumerable<IMessage> Validated(
        IAsyncEnumerable<IMessage> requests,
        CancellationToken callToken,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var request in requests.WithCancellation(ct).ConfigureAwait(false))
        {
            Validate(request, callToken);
            yield return request;
        }
    }

    /// <param name="cancellationToken">The token of the call: its deadline and the caller hanging up both end the validation.</param>
    /// <exception cref="ConnectException">The message is not valid.</exception>
    private void Validate(IMessage request, CancellationToken cancellationToken)
    {
        ValidationResult result;
        try
        {
            result = _validator.Validate(request, cancellationToken);
        }
        catch (ValidationEvaluationException) when (cancellationToken.IsCancellationRequested)
        {
            // Reported as the call being cancelled, which the server tells apart from a failed rule.
            throw new OperationCanceledException(cancellationToken);
        }
        catch (ValidationLimitExceededException e)
        {
            // What the caller sent is too much to validate, like a message over the size limit.
            // A rule that fails for another reason is the schema's, and stays an internal error.
            throw new ConnectException(ConnectCode.ResourceExhausted, "validation limit exceeded: " + e.Message);
        }
        if (!result.IsValid)
        {
            throw new ConnectException(
                ConnectCode.InvalidArgument,
                FormatMessage(result.Violations, result.Truncated),
                ToErrorDetails(result.Violations, result.Truncated));
        }
    }

    internal static string FormatMessage(IReadOnlyList<Violation> violations, bool truncated)
    {
        if (violations.Count == 0)
            return "validation failed";

        var head = $"validation failed: {violations[0].Message}";
        if (violations.Count > 1)
            head += $" (and {violations.Count - 1} more)";
        return truncated ? head + " [stopped at the violation limit]" : head;
    }

    /// <summary>
    /// Cap on how many violations are serialized into the error detail, independent of the
    /// validator's own limit: whatever produced the list, the response body this reflects back
    /// to the caller stays bounded.
    /// </summary>
    internal const int MaxSerializedViolations = 100;

    /// <summary>
    /// The <c>rule_id</c> of the synthetic trailing violation that tells a remote caller the
    /// serialized list is incomplete — because evaluation stopped at the violation limit, or
    /// because <see cref="MaxSerializedViolations"/> cut the serialization short. It is
    /// appended after the cap so it can never be the entry the cap drops.
    /// </summary>
    internal const string TruncationRuleId = "violation_limit";

    internal static IEnumerable<ConnectErrorDetail> ToErrorDetails(IReadOnlyList<Violation> violations, bool truncated)
    {
        var protoViolations = new Buf.Validate.Violations();
        foreach (var v in violations)
        {
            if (protoViolations.Violations_.Count >= MaxSerializedViolations)
            {
                truncated = true;
                break;
            }

            var protoViolation = v.ToProto();
            protoViolations.Violations_.Add(protoViolation);
        }

        if (truncated)
        {
            protoViolations.Violations_.Add(new Buf.Validate.Violation
            {
                RuleId = TruncationRuleId,
                Message = "not all violations are listed",
            });
        }

        var bytes = protoViolations.ToByteArray();
        return new[]
        {
            new ConnectErrorDetail("buf.validate.Violations", bytes)
        };
    }
}
