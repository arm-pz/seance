namespace Seance.Core.Security;

public sealed class SsrfBlockedException(string reason) : Exception(reason)
{
    public string Reason { get; } = reason;
}
