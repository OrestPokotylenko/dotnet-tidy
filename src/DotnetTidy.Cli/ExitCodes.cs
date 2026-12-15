namespace DotnetTidy.Cli;

internal static class ExitCodes
{
    public const int Success = 0;
    public const int InvalidUsageOrTarget = 1;
    public const int CheckFailed = 2;
    public const int IncompleteAnalysis = 3;
    public const int FatalError = 4;
    public const int Canceled = 130;
}
