using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DotNetDebugger.Session;

/// <summary>
/// 以 CREATE_SUSPENDED 创建目标进程：主线程在 <see cref="ResumeMainThread"/> 前保持挂起，
/// stdin 写端创建后立即关闭（明确 EOF），stdout/stderr 读端由本对象持有。
/// </summary>
internal sealed class SuspendedProcessLaunch : IDisposable
{
    private IntPtr _mainThread;
    private bool _resumed;
    private bool _disposed;

    public Process Process { get; }
    public StreamReader StandardOutput { get; }
    public StreamReader StandardError { get; }

    private SuspendedProcessLaunch(Process process, IntPtr mainThread, StreamReader standardOutput, StreamReader standardError)
    {
        Process = process;
        _mainThread = mainThread;
        StandardOutput = standardOutput;
        StandardError = standardError;
    }

    public static SuspendedProcessLaunch Start(ProcessStartInfo startInfo)
    {
        Process? process = null;
        StreamReader? standardOutput = null;
        StreamReader? standardError = null;
        var stdinRead = IntPtr.Zero;
        var stdinWrite = IntPtr.Zero;
        var stdoutRead = IntPtr.Zero;
        var stdoutWrite = IntPtr.Zero;
        var stderrRead = IntPtr.Zero;
        var stderrWrite = IntPtr.Zero;
        IntPtr mainThread = IntPtr.Zero;
        try
        {
            CreatePipeOrThrow(out stdinRead, out stdinWrite);
            CreatePipeOrThrow(out stdoutRead, out stdoutWrite);
            CreatePipeOrThrow(out stderrRead, out stderrWrite);

            // 只继承三根标准句柄：否则 stdin 写端被子进程继承、EOF 永不到达。
            var startupInfo = new STARTUPINFOEX();
            startupInfo.StartupInfo = new STARTUPINFO
            {
                dwFlags = unchecked((int)STARTF_USESTDHANDLES),
                hStdInput = stdinRead,
                hStdOutput = stdoutWrite,
                hStdError = stderrWrite,
            };
            startupInfo.StartupInfo.cb = Marshal.SizeOf<STARTUPINFOEX>();

            var creationFlags = CREATE_SUSPENDED | CREATE_UNICODE_ENVIRONMENT | EXTENDED_STARTUPINFO_PRESENT;
            if (startInfo.CreateNoWindow) creationFlags |= CREATE_NO_WINDOW;

            var environmentBlock = Marshal.StringToHGlobalUni(BuildEnvironmentBlock(startInfo));
            var attributeList = IntPtr.Zero;
            var attributeListInitialized = false;
            var inheritHandles = new[] { stdinRead, stdoutWrite, stderrWrite };
            var inheritHandlesBlock = Marshal.AllocHGlobal(IntPtr.Size * inheritHandles.Length);
            PROCESS_INFORMATION processInfo;
            try
            {
                Marshal.Copy(inheritHandles, 0, inheritHandlesBlock, inheritHandles.Length);
                nuint attributeListSize = 0;
                InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref attributeListSize);
                attributeList = Marshal.AllocHGlobal(checked((int)attributeListSize));
                if (!InitializeProcThreadAttributeList(attributeList, 1, 0, ref attributeListSize))
                    throw new InvalidOperationException($"初始化进程线程属性列表失败（Win32 错误 {Marshal.GetLastWin32Error()}）。");
                attributeListInitialized = true;
                if (!UpdateProcThreadAttribute(attributeList, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST,
                        inheritHandlesBlock, (nuint)(IntPtr.Size * inheritHandles.Length), IntPtr.Zero, IntPtr.Zero))
                    throw new InvalidOperationException($"设置子进程继承句柄列表失败（Win32 错误 {Marshal.GetLastWin32Error()}）。");
                startupInfo.lpAttributeList = attributeList;

                // CreateProcessW 可修改命令行缓冲：传可写缓冲。
                var commandLine = BuildCommandLine(startInfo);
                var commandLineBuffer = new StringBuilder(commandLine, commandLine.Length + 1);
                if (!CreateProcessW(null, commandLineBuffer, IntPtr.Zero, IntPtr.Zero,
                        bInheritHandles: true, creationFlags, environmentBlock,
                        string.IsNullOrEmpty(startInfo.WorkingDirectory) ? Directory.GetCurrentDirectory() : startInfo.WorkingDirectory,
                        ref startupInfo, out processInfo))
                {
                    throw new InvalidOperationException(
                        $"无法启动目标进程：{startInfo.FileName}（Win32 错误 {Marshal.GetLastWin32Error()}）。");
                }
            }
            finally
            {
                Marshal.FreeHGlobal(environmentBlock);
                Marshal.FreeHGlobal(inheritHandlesBlock);
                if (attributeList != IntPtr.Zero)
                {
                    // 未成功 Initialize 的列表不得 Delete，只释放内存。
                    if (attributeListInitialized) DeleteProcThreadAttributeList(attributeList);
                    Marshal.FreeHGlobal(attributeList);
                }
            }

            mainThread = processInfo.hThread;
            // 父侧立即关闭子端与 stdin 写端：目标 stdin 明确 EOF（不继承宿主 stdio），输出管道无父侧写端残留。
            CloseHandle(stdinRead); stdinRead = IntPtr.Zero;
            CloseHandle(stdoutWrite); stdoutWrite = IntPtr.Zero;
            CloseHandle(stderrWrite); stderrWrite = IntPtr.Zero;
            CloseHandle(stdinWrite); stdinWrite = IntPtr.Zero;
            CloseHandle(processInfo.hProcess);

            process = Process.GetProcessById(checked((int)processInfo.dwProcessId));
            standardOutput = new StreamReader(new FileStream(new SafeFileHandle(stdoutRead, ownsHandle: true), FileAccess.Read), Encoding.UTF8);
            stdoutRead = IntPtr.Zero;
            standardError = new StreamReader(new FileStream(new SafeFileHandle(stderrRead, ownsHandle: true), FileAccess.Read), Encoding.UTF8);
            stderrRead = IntPtr.Zero;
            return new SuspendedProcessLaunch(process, mainThread, standardOutput, standardError);
        }
        catch
        {
            // 先放行挂起主线程避免留下挂死目标，再回收本次创建的全部句柄。
            if (mainThread != IntPtr.Zero)
            {
                ResumeThread(mainThread);
                CloseHandle(mainThread);
            }
            standardOutput?.Dispose();
            standardError?.Dispose();
            process?.Dispose();
            CloseHandle(stdinRead);
            CloseHandle(stdinWrite);
            CloseHandle(stdoutRead);
            CloseHandle(stdoutWrite);
            CloseHandle(stderrRead);
            CloseHandle(stderrWrite);
            throw;
        }
    }

    /// <summary>放行挂起主线程（仅首次生效）。必须在 CLR 启动蹲守注册完成之后调用。</summary>
    public void ResumeMainThread()
    {
        if (_resumed || _mainThread == IntPtr.Zero) return;
        if (ResumeThread(_mainThread) == unchecked((uint)-1))
            throw new InvalidOperationException($"恢复目标主线程失败（Win32 错误 {Marshal.GetLastWin32Error()}）。");
        _resumed = true;
        CloseHandle(_mainThread);
        _mainThread = IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // 未放行即释放：先放行主线程，不留挂起孤儿。
        try
        {
            if (!_resumed && _mainThread != IntPtr.Zero)
            {
                ResumeThread(_mainThread);
                _resumed = true;
            }
        }
        catch { /* 释放路径尽力而为 */ }
        if (_mainThread != IntPtr.Zero)
        {
            CloseHandle(_mainThread);
            _mainThread = IntPtr.Zero;
        }
        StandardOutput.Dispose();
        StandardError.Dispose();
    }

    private static string BuildEnvironmentBlock(ProcessStartInfo startInfo)
    {
        // psi.Environment 已含父进程环境与 configureStartInfo 的修改（含删除）。
        var block = new StringBuilder();
        foreach (var (key, value) in startInfo.Environment)
        {
            if (key.Contains('=') || key.Contains('\0')) continue;
            block.Append(key).Append('=').Append(value).Append('\0');
        }
        return block.Append('\0').ToString();
    }

    private static string BuildCommandLine(ProcessStartInfo startInfo)
    {
        var arguments = startInfo.ArgumentList.Count > 0
            ? string.Join(" ", startInfo.ArgumentList.Select(QuoteArgument))
            : startInfo.Arguments;
        var fileName = QuoteArgument(startInfo.FileName);
        return string.IsNullOrEmpty(arguments) ? fileName : $"{fileName} {arguments}";
    }

    /// <summary>标准 Windows 命令行参数引用：含空格/引号时加引号，内部引号与尾随反斜杠按规则转义。</summary>
    private static string QuoteArgument(string argument)
    {
        if (argument.Length > 0 && !argument.Any(c => c is ' ' or '\t' or '"')) return argument;
        var quoted = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var c in argument)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }
            quoted.Append('\\', c == '"' ? backslashes * 2 + 1 : backslashes);
            if (c == '"') quoted.Append('"');
            else quoted.Append(c);
            backslashes = 0;
        }
        quoted.Append('\\', backslashes * 2).Append('"');
        return quoted.ToString();
    }

    private static void CreatePipeOrThrow(out IntPtr readEnd, out IntPtr writeEnd)
    {
        var attributes = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(), bInheritHandle = true };
        if (!CreatePipe(out readEnd, out writeEnd, ref attributes, 0))
            throw new InvalidOperationException($"创建目标 stdio 管道失败（Win32 错误 {Marshal.GetLastWin32Error()}）。");
    }

    private const uint CREATE_SUSPENDED = 0x00000004;
    private const uint CREATE_NO_WINDOW = 0x08000000;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const uint STARTF_USESTDHANDLES = 0x00000100;
    private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    // 句柄列表属性值（实测：多句柄数组须用此值，0x20016 双句柄即 BAD_LENGTH）。
    private const nuint PROC_THREAD_ATTRIBUTE_HANDLE_LIST = 0x00020002;

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)] public bool bInheritHandle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public IntPtr lpReserved;
        public IntPtr lpDesktop;
        public IntPtr lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOEX
    {
        public STARTUPINFO StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public uint dwProcessId, dwThreadId;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(string? lpApplicationName, StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
        uint dwCreationFlags, IntPtr lpEnvironment, string lpCurrentDirectory,
        ref STARTUPINFOEX lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, uint dwAttributeCount,
        uint dwFlags, ref nuint lpSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(IntPtr lpAttributeList, uint dwFlags, nuint attribute,
        IntPtr lpValue, nuint cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreatePipe(out IntPtr hReadPipe, out IntPtr hWritePipe,
        ref SECURITY_ATTRIBUTES lpPipeAttributes, uint nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr hThread);
}
