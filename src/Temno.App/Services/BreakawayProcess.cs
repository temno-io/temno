using System.Collections;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Temno.Core.Updates;

namespace Temno.App.Services;

/// <summary>
/// Starts a child process outside this MSIX package's runtime identity
/// (<c>PROC_THREAD_ATTRIBUTE_DESKTOP_APP_POLICY = PROCESS_CREATION_DESKTOP_APP_BREAKAWAY_ENABLE_PROCESS_TREE</c>)
/// so <c>Add-AppxPackage -ForceApplicationShutdown</c> closes Temno without terminating the updater process that
/// reopens the newly installed version. Inherited handles are restricted to stdio via
/// <c>PROC_THREAD_ATTRIBUTE_HANDLE_LIST</c>, and the working directory is kept outside the package folder so the
/// helper never locks files being replaced.
/// </summary>
internal sealed class BreakawayProcess : IDisposable
{
    private const uint CreateNewProcessGroup = 0x00000200;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint CreateNoWindow = 0x08000000;
    private const uint HandleFlagInherit = 0x00000001;
    private const int StartfUseStdHandles = 0x00000100;
    private const uint ProcessCreationDesktopAppBreakawayEnableProcessTree = 0x00000001;
    private static readonly IntPtr ProcThreadAttributeHandleList = (IntPtr)0x00020002;
    private static readonly IntPtr ProcThreadAttributeDesktopAppPolicy = (IntPtr)0x00020012;

    private readonly SafeWaitHandle _processHandle;
    private bool _disposed;

    private BreakawayProcess(SafeWaitHandle processHandle, StreamReader standardOutput, StreamReader standardError)
    {
        _processHandle = processHandle;
        StandardOutput = standardOutput;
        StandardError = standardError;
    }

    public StreamReader StandardOutput { get; }

    public StreamReader StandardError { get; }

    public static BreakawayProcess Start(
        string applicationPath,
        string arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string?> environmentOverrides)
    {
        var baseEnv = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key)
                baseEnv[key] = entry.Value as string;
        }
        var envBlock = UpdateInstallPlan.BuildEnvironmentBlock(baseEnv, environmentOverrides);

        IntPtr stdInRead = IntPtr.Zero;
        IntPtr stdInWrite = IntPtr.Zero;
        IntPtr stdOutRead = IntPtr.Zero;
        IntPtr stdOutWrite = IntPtr.Zero;
        IntPtr stdErrRead = IntPtr.Zero;
        IntPtr stdErrWrite = IntPtr.Zero;

        IntPtr attributeList = IntPtr.Zero;
        var attributeListInitialized = false;
        IntPtr policyPtr = IntPtr.Zero;
        IntPtr handleListPtr = IntPtr.Zero;
        IntPtr envPtr = IntPtr.Zero;

        try
        {
            var sa = new SECURITY_ATTRIBUTES
            {
                nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
                bInheritHandle = true,
            };

            if (!CreatePipe(out stdInRead, out stdInWrite, ref sa, 0)
                || !SetHandleInformation(stdInWrite, HandleFlagInherit, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create stdin pipe for the updater.");

            if (!CreatePipe(out stdOutRead, out stdOutWrite, ref sa, 0)
                || !SetHandleInformation(stdOutRead, HandleFlagInherit, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create stdout pipe for the updater.");

            if (!CreatePipe(out stdErrRead, out stdErrWrite, ref sa, 0)
                || !SetHandleInformation(stdErrRead, HandleFlagInherit, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create stderr pipe for the updater.");

            IntPtr listSize = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 2, 0, ref listSize);
            if (listSize == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not size process attributes for the updater.");

            attributeList = Marshal.AllocHGlobal(listSize);
            if (!InitializeProcThreadAttributeList(attributeList, 2, 0, ref listSize))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not initialize process attributes for the updater.");
            attributeListInitialized = true;

            policyPtr = Marshal.AllocHGlobal(sizeof(uint));
            Marshal.WriteInt32(policyPtr, unchecked((int)ProcessCreationDesktopAppBreakawayEnableProcessTree));
            if (!UpdateProcThreadAttribute(
                    attributeList,
                    0,
                    ProcThreadAttributeDesktopAppPolicy,
                    policyPtr,
                    (IntPtr)sizeof(uint),
                    IntPtr.Zero,
                    IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not set breakaway policy for the updater.");
            }

            var inheritedHandles = new[] { stdInRead, stdOutWrite, stdErrWrite };
            handleListPtr = Marshal.AllocHGlobal(inheritedHandles.Length * IntPtr.Size);
            Marshal.Copy(inheritedHandles, 0, handleListPtr, inheritedHandles.Length);
            if (!UpdateProcThreadAttribute(
                    attributeList,
                    0,
                    ProcThreadAttributeHandleList,
                    handleListPtr,
                    (IntPtr)(inheritedHandles.Length * IntPtr.Size),
                    IntPtr.Zero,
                    IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not scope inherited handles for the updater.");
            }

            envPtr = Marshal.StringToHGlobalUni(envBlock);

            var startupInfo = new STARTUPINFOEX
            {
                StartupInfo = new STARTUPINFO
                {
                    cb = Marshal.SizeOf<STARTUPINFOEX>(),
                    dwFlags = StartfUseStdHandles,
                    hStdInput = stdInRead,
                    hStdOutput = stdOutWrite,
                    hStdError = stdErrWrite,
                },
                lpAttributeList = attributeList,
            };

            var commandLine = new StringBuilder($"\"{applicationPath}\" {arguments}");
            var creationFlags = ExtendedStartupInfoPresent
                | CreateNoWindow
                | CreateNewProcessGroup
                | CreateUnicodeEnvironment;

            if (!CreateProcessW(
                    applicationPath,
                    commandLine,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    bInheritHandles: true,
                    creationFlags,
                    envPtr,
                    workingDirectory,
                    ref startupInfo,
                    out var processInfo))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not start Windows PowerShell to install the update.");
            }

            CloseHandle(processInfo.hThread);

            // Close child-side pipe handles and stdin write end immediately so EOF propagates cleanly.
            CloseIfValid(ref stdInWrite);
            CloseIfValid(ref stdInRead);
            CloseIfValid(ref stdOutWrite);
            CloseIfValid(ref stdErrWrite);

            var processHandle = new SafeWaitHandle(processInfo.hProcess, ownsHandle: true);
            var outHandle = new SafeFileHandle(stdOutRead, ownsHandle: true);
            stdOutRead = IntPtr.Zero;
            var errHandle = new SafeFileHandle(stdErrRead, ownsHandle: true);
            stdErrRead = IntPtr.Zero;

            var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            var stdout = new StreamReader(new FileStream(outHandle, FileAccess.Read, 4096, isAsync: false), encoding, detectEncodingFromByteOrderMarks: true);
            var stderr = new StreamReader(new FileStream(errHandle, FileAccess.Read, 4096, isAsync: false), encoding, detectEncodingFromByteOrderMarks: true);
            return new BreakawayProcess(processHandle, stdout, stderr);
        }
        catch
        {
            CloseIfValid(ref stdInRead);
            CloseIfValid(ref stdInWrite);
            CloseIfValid(ref stdOutRead);
            CloseIfValid(ref stdOutWrite);
            CloseIfValid(ref stdErrRead);
            CloseIfValid(ref stdErrWrite);
            throw;
        }
        finally
        {
            if (attributeListInitialized)
                DeleteProcThreadAttributeList(attributeList);
            if (attributeList != IntPtr.Zero)
                Marshal.FreeHGlobal(attributeList);
            if (policyPtr != IntPtr.Zero)
                Marshal.FreeHGlobal(policyPtr);
            if (handleListPtr != IntPtr.Zero)
                Marshal.FreeHGlobal(handleListPtr);
            if (envPtr != IntPtr.Zero)
                Marshal.FreeHGlobal(envPtr);
        }
    }

    public Task WaitForExitAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled(cancellationToken);

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var addedRef = false;
        _processHandle.DangerousAddRef(ref addedRef);
        var waitHandle = new ProcessWaitHandle(_processHandle);

        var gate = new object();
        var done = false;
        RegisteredWaitHandle? registered = null;
        CancellationTokenRegistration cancelReg = default;

        void Finish(bool canceled)
        {
            RegisteredWaitHandle? toUnregister;
            CancellationTokenRegistration regToDispose;
            lock (gate)
            {
                if (done)
                    return;
                done = true;
                toUnregister = registered;
                registered = null;
                regToDispose = cancelReg;
                cancelReg = default;
            }

            regToDispose.Dispose();
            toUnregister?.Unregister(null);
            waitHandle.Dispose();
            if (addedRef)
                _processHandle.DangerousRelease();

            if (canceled)
                tcs.TrySetCanceled(cancellationToken);
            else
                tcs.TrySetResult();
        }

        lock (gate)
        {
            registered = ThreadPool.RegisterWaitForSingleObject(
                waitHandle,
                (_, _) => Finish(canceled: false),
                state: null,
                millisecondsTimeOutInterval: Timeout.Infinite,
                executeOnlyOnce: true);

            if (cancellationToken.CanBeCanceled)
            {
                cancelReg = cancellationToken.Register(() => Finish(canceled: true));
            }
        }

        return tcs.Task;
    }

    public int GetExitCode()
    {
        if (!GetExitCodeProcess(_processHandle, out var exitCode))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not read the updater exit code.");
        return unchecked((int)exitCode);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        StandardOutput.Dispose();
        StandardError.Dispose();
        _processHandle.Dispose();
    }

    private static void CloseIfValid(ref IntPtr handle)
    {
        if (handle != IntPtr.Zero)
        {
            CloseHandle(handle);
            handle = IntPtr.Zero;
        }
    }

    private sealed class ProcessWaitHandle : WaitHandle
    {
        public ProcessWaitHandle(SafeWaitHandle existingHandle)
        {
            // Non-owning wrapper so WaitHandle.Dispose does not close _processHandle before GetExitCode runs.
            SafeWaitHandle = new SafeWaitHandle(existingHandle.DangerousGetHandle(), ownsHandle: false);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)]
        public bool bInheritHandle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOEX
    {
        public STARTUPINFO StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreatePipe(
        out IntPtr hReadPipe,
        out IntPtr hWritePipe,
        ref SECURITY_ATTRIBUTES lpPipeAttributes,
        uint nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(IntPtr hObject, uint dwMask, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(
        IntPtr lpAttributeList,
        int dwAttributeCount,
        int dwFlags,
        ref IntPtr lpSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(
        IntPtr lpAttributeList,
        uint dwFlags,
        IntPtr attribute,
        IntPtr lpValue,
        IntPtr cbSize,
        IntPtr lpPreviousValue,
        IntPtr lpReturnSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(
        string? lpApplicationName,
        StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFOEX lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeWaitHandle hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
