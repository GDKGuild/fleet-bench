namespace FleetBench.Agent;

public sealed class FleetBenchAgentException : Exception
{
    public FleetBenchAgentException(string message) : base(message)
    {
    }

    public FleetBenchAgentException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
