using System.Diagnostics;

Console.WriteLine($"main pid={Environment.ProcessId}");
if (args is ["spawn", var executable, var dll])
{
    var child = new ProcessStartInfo(executable)
    {
        UseShellExecute = false,
        WorkingDirectory = Path.GetDirectoryName(dll)!,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
    };
    child.ArgumentList.Add(dll);
    using var process = Process.Start(child)!;
    process.BeginOutputReadLine();
    process.BeginErrorReadLine();
    Console.WriteLine($"child pid={process.Id}");
    try { await Console.In.ReadLineAsync(); }
    finally
    {
        if (!process.HasExited) process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync();
    }
}
else if (args is ["hold"])
{
    await Console.In.ReadLineAsync();
}
