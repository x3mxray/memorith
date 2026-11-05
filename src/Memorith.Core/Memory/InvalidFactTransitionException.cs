namespace Memorith.Core.Memory;

/// <summary>A <see cref="MemoryFact"/> was asked to make a lifecycle transition that diagram 16 does not allow.</summary>
public sealed class InvalidFactTransitionException : InvalidOperationException
{
    public InvalidFactTransitionException()
    {
    }

    public InvalidFactTransitionException(string message)
        : base(message)
    {
    }

    public InvalidFactTransitionException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public InvalidFactTransitionException(Guid factId, FactStatus from, FactStatus to)
        : base($"Fact {factId} cannot go from {from} to {to}.")
    {
        From = from;
        To = to;
    }

    public InvalidFactTransitionException(Guid factId, FactStatus from, string reason)
        : base($"Fact {factId} {reason}.")
    {
        From = from;
    }

    public FactStatus? From { get; }

    public FactStatus? To { get; }
}
