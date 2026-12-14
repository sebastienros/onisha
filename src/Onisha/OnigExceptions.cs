namespace Onisha;

public sealed class OnigSyntaxException : ArgumentException
{
    public OnigDiagnostic Diagnostic { get; }
    public OnigDiagnosticCode Code => Diagnostic.Code;
    public int Offset => Diagnostic.Offset;
    public int Length => Diagnostic.Length;

    public OnigSyntaxException(OnigDiagnostic diagnostic)
        : base(diagnostic.Message)
    {
        Diagnostic = diagnostic;
    }

    public OnigSyntaxException(OnigDiagnosticCode code, int offset, int length, string message)
        : this(new OnigDiagnostic(code, offset, length, message))
    {
    }
}

public sealed class OnigMatchTimeoutException : TimeoutException
{
    public string Pattern { get; }
    public TimeSpan MatchTimeout { get; }

    public OnigMatchTimeoutException(string pattern, TimeSpan timeout)
        : base($"Oniguruma regex evaluation timed out after {timeout.TotalMilliseconds:F1} ms.")
    {
        Pattern = pattern;
        MatchTimeout = timeout;
    }
}

public sealed class OnigExecutionException : InvalidOperationException
{
    public OnigSearchStatus Status { get; }

    public OnigExecutionException(OnigSearchStatus status, string message)
        : base(message)
    {
        Status = status;
    }
}
