using System;

namespace ConnectNet.Validation;

/// <summary>
/// A message asks for more work than validation is allowed: the evaluation budget was
/// exhausted, or a value is nested deeper than validation follows. The limit was reached
/// because of what the message holds, so the interceptor answers the caller with
/// <see cref="ConnectCode.ResourceExhausted"/>, as the server does for a message over its
/// size limit.
/// </summary>
public class ValidationLimitExceededException : ValidationEvaluationException
{
    public ValidationLimitExceededException(string message) : base(message)
    {
    }

    public ValidationLimitExceededException(string message, Exception? innerException) : base(message, innerException)
    {
    }
}
