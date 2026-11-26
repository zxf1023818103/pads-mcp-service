using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

namespace PadsMcp;

/// <summary>
/// Session 0 (LocalSystem Windows Service) -> Active Interactive User Desktop (WinSta0\Default)
/// launcher via WTSGetActiveConsoleSessionId / WTSEnumerateSessionsW -> WTSQueryUserToken ->
/// DuplicateTokenEx(TokenPrimary) -> CreateEnvironmentBlock -> CreateProcessAsUserW.
/// </summary>
public static class NativeSessionBridge
{
    private const uint MAXIMUM_ALLOWED = 0x02000000;
    private const int SecurityImpersonation = 2;
    private const int TokenPrimary = 1;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const uint CREATE_NO_WINDOW = 0x08000000;
    private const uint STARTF_USESHOWWINDOW = 0x00000001;
    private const short SW_HIDE = 0;

    private enum WTS_CONNECTSTATE_CLASS
    {
        WTSActive = 0,
        WTSConnected = 1,
        WTSConnectQuery = 2,
        WTSShadow = 3,
        WTSDisconnected = 4,
        WTSIdle = 5,
        WTSListen = 6,
        WTSReset = 7,
        WTSDown = 8,
        WTSInit = 9
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WTS_SESSION_INFO
    {
        public uint SessionId;
        public IntPtr pWinStationName;
        public WTS_CONNECTSTATE_CLASS State;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public uint dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSEnumerateSessionsW(
        IntPtr hServer, uint Reserved, uint Version, out IntPtr ppSessionInfo, out uint pCount);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr pMemory);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr phToken);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(
        IntPtr hExistingToken, uint dwDesiredAccess, IntPtr lpTokenAttributes,
        int ImpersonationLevel, int TokenType, out IntPtr phNewToken);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool CreateEnvironmentBlock(out IntPtr lpEnvironment, IntPtr hToken, bool bInherit);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool DestroyEnvironmentBlock(IntPtr lpEnvironment);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessAsUserW(
        IntPtr hToken, string? lpApplicationName, string lpCommandLine,
        IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, bool bInheritHandles,
        uint dwCreationFlags, IntPtr lpEnvironment, string lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    public static uint FindActiveUserSessionId()
    {
        uint active = 0xFFFFFFFF;
        if (WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out IntPtr pInfo, out uint count) && pInfo != IntPtr.Zero)
        {
            try
            {
                int sz = Marshal.SizeOf<WTS_SESSION_INFO>();
                for (uint i = 0; i < count; i++)
                {
                    var si = Marshal.PtrToStructure<WTS_SESSION_INFO>(IntPtr.Add(pInfo, (int)(i * sz)));
                    if (si.State == WTS_CONNECTSTATE_CLASS.WTSActive && si.SessionId != 0)
                    {
                        active = si.SessionId;
                        break;
                    }
                }
            }
            finally
            {
                WTSFreeMemory(pInfo);
            }
        }
        if (active == 0xFFFFFFFF)
            active = WTSGetActiveConsoleSessionId();
        return active;
    }

    public sealed class SpawnedHost
    {
        public uint SessionId { get; init; }
        public int ProcessId { get; init; }
        public string? Error { get; init; }
        public bool Ok => ProcessId > 0 && Error == null;
    }

    /// <summary>
    /// Launches a long-lived child process inside the active user's desktop (WinSta0\Default).
    /// </summary>
    public static SpawnedHost LaunchPersistentInActiveSession(
        string exePath, string arguments, string workingDir, uint sessionId)
    {
        if (sessionId == 0 || sessionId == 0xFFFFFFFF)
            return new SpawnedHost { SessionId = sessionId, Error = "No active interactive user session found." };

        IntPtr userToken = IntPtr.Zero;
        IntPtr primaryToken = IntPtr.Zero;
        IntPtr envBlock = IntPtr.Zero;

        try
        {
            if (!WTSQueryUserToken(sessionId, out userToken))
                return new SpawnedHost { SessionId = sessionId, Error = $"WTSQueryUserToken(session={sessionId}) failed: Win32={Marshal.GetLastWin32Error()}" };

            if (!DuplicateTokenEx(userToken, MAXIMUM_ALLOWED, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out primaryToken))
                return new SpawnedHost { SessionId = sessionId, Error = $"DuplicateTokenEx failed: Win32={Marshal.GetLastWin32Error()}" };

            if (!CreateEnvironmentBlock(out envBlock, primaryToken, false))
                return new SpawnedHost { SessionId = sessionId, Error = $"CreateEnvironmentBlock failed: Win32={Marshal.GetLastWin32Error()}" };

            var si = new STARTUPINFO
            {
                cb = Marshal.SizeOf<STARTUPINFO>(),
                lpDesktop = @"winsta0\default",
                dwFlags = STARTF_USESHOWWINDOW,
                wShowWindow = SW_HIDE
            };

            string cmdLine = $"\"{exePath}\" {arguments}";
            uint flags = CREATE_UNICODE_ENVIRONMENT | CREATE_NO_WINDOW;

            if (!CreateProcessAsUserW(
                    primaryToken, null, cmdLine,
                    IntPtr.Zero, IntPtr.Zero, false,
                    flags, envBlock, workingDir, ref si, out PROCESS_INFORMATION pi))
            {
                return new SpawnedHost { SessionId = sessionId, Error = $"CreateProcessAsUserW failed: Win32={Marshal.GetLastWin32Error()}" };
            }

            int pid = (int)pi.dwProcessId;
            if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
            if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess);

            return new SpawnedHost { SessionId = sessionId, ProcessId = pid };
        }
        catch (Exception ex)
        {
            return new SpawnedHost { SessionId = sessionId, Error = $"Launch exception: {ex.Message}" };
        }
        finally
        {
            if (envBlock != IntPtr.Zero) DestroyEnvironmentBlock(envBlock);
            if (primaryToken != IntPtr.Zero) CloseHandle(primaryToken);
            if (userToken != IntPtr.Zero) CloseHandle(userToken);
        }
    }
}

/// <summary>
/// Windows Service (Session 0, LocalSystem) supervisor that launches and keeps alive the
/// persistent ASP.NET Core MCP Host (--mcp-host) inside the active user's desktop (WinSta0\Default),
/// so its unique STA COM thread shares the user's ROT (GetActiveObject) and live desktop HWND/HDC.
/// </summary>
public sealed class SessionSupervisorWorker : BackgroundService
{
    private readonly int _port;
    private readonly string _logPath;
    private int _hostPid = -1;
    private uint _hostSessionId = 0xFFFFFFFF;

    public SessionSupervisorWorker(int port)
    {
        _port = port;
        string logDir = @"C:\ProgramData\PadsMcp\logs";
        try
        {
            Directory.CreateDirectory(logDir);
            _logPath = Path.Combine(logDir, "supervisor.log");
        }
        catch
        {
            _logPath = Path.Combine(Path.GetTempPath(), "PadsMcpSupervisor.log");
        }
    }

    private void Log(string msg)
    {
        string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [Supervisor/S{Process.GetCurrentProcess().SessionId}] {msg}";
        try { File.AppendAllText(_logPath, line + Environment.NewLine); } catch { }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        string selfExe = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? "";
        string workDir = Path.GetDirectoryName(selfExe) ?? AppContext.BaseDirectory;
        Log($"Started supervisor (port={_port}, exe={selfExe})");

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                uint activeSession = NativeSessionBridge.FindActiveUserSessionId();
                bool hostAlive = IsProcessAlive(_hostPid);

                if (activeSession != 0 && activeSession != 0xFFFFFFFF)
                {
                    if (!hostAlive || _hostSessionId != activeSession)
                    {
                        if (hostAlive)
                        {
                            Log($"Active user session changed ({_hostSessionId} -> {activeSession}); stopping old MCP host PID={_hostPid}.");
                            StopHostProcess();
                        }

                        var spawned = NativeSessionBridge.LaunchPersistentInActiveSession(
                            selfExe,
                            $"--mcp-host --port {_port}",
                            workDir,
                            activeSession);

                        if (spawned.Ok)
                        {
                            _hostPid = spawned.ProcessId;
                            _hostSessionId = activeSession;
                            Log($"Launched persistent MCP Host in Session {activeSession} (WinSta0\\Default), PID={_hostPid}, http://127.0.0.1:{_port}/mcp");
                        }
                        else
                        {
                            Log($"Failed to launch MCP Host in Session {activeSession}: {spawned.Error}");
                        }
                    }
                }
                else if (hostAlive)
                {
                    Log($"No active user session; stopping idle MCP host PID={_hostPid}.");
                    StopHostProcess();
                }

                await Task.Delay(2000, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            Log("Supervisor stopping; terminating supervised MCP Host...");
            StopHostProcess();
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        if (pid <= 0) return false;
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private void StopHostProcess()
    {
        if (_hostPid <= 0) return;
        try
        {
            using var p = Process.GetProcessById(_hostPid);
            if (!p.HasExited)
            {
                p.Kill(entireProcessTree: true);
                p.WaitForExit(3000);
            }
        }
        catch { }
        _hostPid = -1;
        _hostSessionId = 0xFFFFFFFF;
    }
}
