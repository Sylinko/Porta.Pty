// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

#if MACOS

namespace Porta.Pty.Mac;

using static NativeMethods;

/// <summary>
///     A connection to a pseudoterminal on MacOS machines.
/// </summary>
internal class PtyConnection : Unix.PtyConnection
{
    /// <summary>
    ///     Initializes a new instance of the <see cref="PtyConnection" /> class.
    /// </summary>
    /// <param name="controller">The fd of the pty controller.</param>
    /// <param name="pid">The id of the spawned process.</param>
    public PtyConnection(int controller, int pid)
        : base(controller, pid)
    {
    }

    /// <inheritdoc />
    protected override bool SendSignal(int pid, int signal)
    {
        return pty_kill(pid, signal) != -1;
    }

    /// <inheritdoc />
    protected override bool Resize(int controller, int cols, int rows)
    {
        return pty_resize(controller, (ushort)rows, (ushort)cols) != -1;
    }

    /// <inheritdoc />
    protected override bool WaitPid(int pid, ref int status)
    {
        // Use blocking waitpid - the background thread will wait for the process to exit
        return pty_waitpid(pid, ref status, 0) != -1;
    }
}

#endif