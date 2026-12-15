namespace DotnetTidy.Core.Discovery;

internal sealed class TargetSelectionException : Exception
{
    public TargetSelectionException(string message)
        : base(message)
    {
    }

    public TargetSelectionException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
