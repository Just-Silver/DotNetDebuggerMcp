internal static class StartupHook
{
    public static void Initialize()
    {
        var log = Environment.GetEnvironmentVariable("SHARPSIGHT_TEST_THIRD_PARTY_LOG");
        if (log is not null) File.AppendAllText(log, $"{Environment.ProcessId}\n");
    }
}
