// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

#if UNIX

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Porta.Pty.Unix;

/// <summary>
///     A connection to a Unix-style pseudoterminal.
/// </summary>
internal abstract class PtyConnection : IPtyConnection
{
    private const int EINTR = 4;
    private const int SigKill = 9;

    private readonly int controller;
    private readonly SafeFileHandle controllerOwner;
    private readonly long? rootProcessStartTimeUtcTicks;
    private readonly Lock _stateLock = new();
    private readonly TaskCompletionSource<PtyTermination> termination = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool isDisposed;

    /// <summary>
    ///     Initializes a new instance of the <see cref="PtyConnection" /> class.
    /// </summary>
    /// <param name="controller">The fd of the pty controller.</param>
    /// <param name="pid">The id of the spawned process.</param>
    public PtyConnection(int controller, int pid)
    {
        controllerOwner = new SafeFileHandle(controller, ownsHandle: true);
        ReaderStream = new PtyStream(controller, FileAccess.Read);
        WriterStream = new PtyStream(controller, FileAccess.Write);

        this.controller = controller;
        this.Pid = pid;
        this.rootProcessStartTimeUtcTicks = TryCaptureProcessStartTimeUtcTicks(pid);
        var childWatcherThread = new Thread(ChildWatcherThreadProc)
        {
            IsBackground = true,
            Priority = ThreadPriority.Lowest,
            Name = $"Watcher thread for child process {pid}",
        };

        childWatcherThread.Start();
    }

    /// <inheritdoc />
    public event EventHandler<PtyExitedEventArgs>? ProcessExited;

    /// <inheritdoc />
    public Stream ReaderStream { get; }

    /// <inheritdoc />
    public Stream WriterStream { get; }

    /// <inheritdoc />
    public int Pid { get; }

    /// <inheritdoc />
    public int ExitCode { get; private set; }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_stateLock)
        {
            if (isDisposed)
            {
                return;
            }

            try
            {
                KillLocked();
            }
            catch
            {
                // Ignore errors during cleanup - process may have already exited.
            }

            isDisposed = true;
        }

        try
        {
            DisposeStreamSafely(ReaderStream);
            DisposeStreamSafely(WriterStream);
        }
        finally
        {
            controllerOwner.Dispose();
        }
    }

    private static void DisposeStreamSafely(Stream? stream)
    {
        try
        {
            stream?.Dispose();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Ignore stream teardown errors when the PTY was forcibly closed or terminated.
        }
    }

    /// <inheritdoc />
    public void Kill()
    {
        lock (_stateLock)
        {
            if (isDisposed)
            {
                return;
            }

            KillLocked();
        }
    }

    /// <inheritdoc />
    public void Resize(int cols, int rows)
    {
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(isDisposed, this);

            if (!Resize(controller, cols, rows))
            {
                throw new InvalidOperationException($"Resizing terminal failed with error {Marshal.GetLastWin32Error()}");
            }
        }
    }

    /// <inheritdoc />
    public bool WaitForExit(int milliseconds)
    {
        return termination.Task.Wait(milliseconds);
    }

    /// <summary>
    ///     OS-specific implementation of the pty-resize function.
    /// </summary>
    /// <param name="controller">The fd of the pty controller.</param>
    /// <param name="cols">The number of columns to resize to.</param>
    /// <param name="rows">The number of rows to resize to.</param>
    /// <returns>True if the function suceeded to resize the pty, false otherwise.</returns>
    protected abstract bool Resize(int controller, int cols, int rows);

    /// <summary>
    ///     Sends a signal to a process ID or negative process group ID.
    /// </summary>
    /// <param name="pid">The target process ID, or negative PGID.</param>
    /// <param name="signal">The POSIX signal number.</param>
    /// <returns>True if the signal was delivered, false otherwise.</returns>
    protected abstract bool SendSignal(int pid, int signal);

    /// <summary>
    ///     OS-specific implementation of waiting on the given process id.
    /// </summary>
    /// <param name="pid">The process id to wait on.</param>
    /// <param name="status">The status of the process.</param>
    /// <returns>True if the function succeeded to get the status of the process, false otherwise.</returns>
    protected abstract bool WaitPid(int pid, ref int status);

    private void KillLocked()
    {
        var currentPgid = UnixProcessControl.GetProcessGroupId();
        var foregroundPgid = controllerOwner is { IsInvalid: false, IsClosed: false }
            ? UnixProcessControl.GetForegroundProcessGroupId(controller)
            : -1;

        var isVerifiedOwner = false;
        if (!termination.Task.IsCompleted && Pid > 1 && Pid != Environment.ProcessId)
        {
            try
            {
                using var process = Process.GetProcessById(Pid);
                if (!process.HasExited &&
                    (rootProcessStartTimeUtcTicks is null ||
                     process.StartTime.ToUniversalTime().Ticks == rootProcessStartTimeUtcTicks.Value))
                {
                    isVerifiedOwner = true;
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
            {
                // Root process exited or could not be inspected.
            }

            if (isVerifiedOwner || rootProcessStartTimeUtcTicks is null && !termination.Task.IsCompleted)
            {
                if (Pid != currentPgid)
                {
                    _ = SendSignal(-Pid, SigKill);
                }

                if (!isVerifiedOwner)
                {
                    _ = SendSignal(Pid, SigKill);
                }
            }
        }

        if (foregroundPgid > 1 &&
            foregroundPgid != currentPgid &&
            (foregroundPgid != Pid || !isVerifiedOwner))
        {
            _ = SendSignal(-foregroundPgid, SigKill);
        }
    }

    private static long? TryCaptureProcessStartTimeUtcTicks(int pid)
    {
        if (pid <= 1 || pid == Environment.ProcessId)
        {
            return null;
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            return process.StartTime.ToUniversalTime().Ticks;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public Task<PtyTermination> WaitForTerminationAsync(CancellationToken cancellationToken = default) =>
        termination.Task.WaitAsync(cancellationToken);

    private void ChildWatcherThreadProc()
    {
        var status = 0;
        PtyTermination result;
        while (true)
        {
            if (WaitPid(Pid, ref status))
            {
                // waitpid(options: 0) on Linux and Darwin. Traced stops are not termination.
                var signal = status & 0x7f;
                if (signal == 0x7f) continue;
                result = signal == 0
                    ? new PtyTermination(PtyTerminationKind.Exited, (status >> 8) & 0xff)
                    : new PtyTermination(PtyTerminationKind.Signaled, signal);
                break;
            }

            var error = Marshal.GetLastPInvokeError();
            if (error == EINTR) continue;
            result = new PtyTermination(PtyTerminationKind.ObservationFailed, error);
            break;
        }

        ExitCode = result.Kind switch
        {
            PtyTerminationKind.Exited => result.Value,
            PtyTerminationKind.Signaled => 128 + result.Value,
            _ => -1
        };
        termination.SetResult(result);
        ProcessExited?.Invoke(this, new PtyExitedEventArgs(ExitCode));
    }

    private static class UnixProcessControl
    {
        [DllImport("libc", EntryPoint = "tcgetpgrp", SetLastError = true)]
        private static extern int TcGetPgrp(int fd);

        [DllImport("libc", EntryPoint = "getpgrp", SetLastError = true)]
        private static extern int GetPgrp();

        public static int GetForegroundProcessGroupId(int fd) => TcGetPgrp(fd);

        public static int GetProcessGroupId() => GetPgrp();
    }
}

#endif
