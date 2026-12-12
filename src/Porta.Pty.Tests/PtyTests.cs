// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Porta.Pty.Tests;

public class PtyTests
{
    private readonly static int TestTimeoutMs = Debugger.IsAttached ? 300_000 : 10_000;

    private static bool IsWindows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

    private static string ShellApp => IsWindows ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh";

    /// <summary>
    ///     Creates PtyOptions for running a shell command.
    ///     On Windows: cmd.exe /c command
    ///     On Unix: /bin/sh -c command
    /// </summary>
    private static PtyOptions CreateShellCommandOptions(string name, string command)
    {
        return new PtyOptions
        {
            Name = name,
            Cols = 120,
            Rows = 25,
            Cwd = Environment.CurrentDirectory,
            App = ShellApp,
            CommandLine = IsWindows ? ["/c", command] : ["-c", command],
            VerbatimCommandLine = true,
            Environment = new Dictionary<string, string>(),
        };
    }

    /// <summary>
    ///     Creates PtyOptions for an interactive shell session.
    /// </summary>
    private static PtyOptions CreateInteractiveShellOptions(string name)
    {
        return new PtyOptions
        {
            Name = name,
            Cols = 80,
            Rows = 25,
            Cwd = Environment.CurrentDirectory,
            App = ShellApp,
            CommandLine = [],
            Environment = new Dictionary<string, string>(),
        };
    }

    [Test]
    public async Task Termination_WhenReadAfterExit_PreservesExplicitCode()
    {
        using var terminal = await PtyProvider.SpawnAsync(CreateShellCommandOptions("exit-code", "exit 23"), CancellationToken.None);
        var result = await terminal.WaitForTerminationAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(result, Is.EqualTo(new PtyTermination(PtyTerminationKind.Exited, 23)));
        Assert.That(await terminal.WaitForTerminationAsync(), Is.EqualTo(result));
    }

    [Test]
    public async Task Termination_WhenUnixShellIsSignaled_DistinguishesSignalFromExit()
    {
        if (IsWindows) Assert.Ignore("POSIX wait status");
        using var terminal = await PtyProvider.SpawnAsync(CreateShellCommandOptions("signal", "kill -TERM $$"), CancellationToken.None);
        var result = await terminal.WaitForTerminationAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(result, Is.EqualTo(new PtyTermination(PtyTerminationKind.Signaled, 15)));
    }

    [Test]
    public async Task EchoTest_ReturnsExpectedOutput()
    {
        using var cts = new CancellationTokenSource(TestTimeoutMs);

        var options = CreateShellCommandOptions("EchoTest", "echo test");

        using var terminal = await PtyProvider.SpawnAsync(options, cts.Token);

        // Read output until we find expected text or timeout
        var output = await ReadOutputAsync(terminal, "test", TimeSpan.FromSeconds(5));

        Assert.That(output, Does.Contain("test"));

        // Command completes naturally, just wait for exit - no Kill() needed
        terminal.WaitForExit(1000);
    }

    [Test]
    public async Task SpawnAsync_ReturnsPidGreaterThanZero()
    {
        using var cts = new CancellationTokenSource(TestTimeoutMs);

        var options = CreateShellCommandOptions("PidTest", "echo hello");

        using var terminal = await PtyProvider.SpawnAsync(options, cts.Token);

        Assert.That(terminal.Pid, Is.GreaterThan(0), "Process ID should be greater than zero");

        // Command completes naturally
        terminal.WaitForExit(1000);
    }

    [Test]
    public async Task ProcessExited_EventIsFired()
    {
        using var cts = new CancellationTokenSource(TestTimeoutMs);
        var exitedTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        var options = CreateShellCommandOptions("ExitEventTest", "echo done");

        using var terminal = await PtyProvider.SpawnAsync(options, cts.Token);
        terminal.ProcessExited += (_, e) => exitedTcs.TrySetResult(e.ExitCode);

        // Read to ensure command runs
        await ReadOutputAsync(terminal, "done", TimeSpan.FromSeconds(5));

        // Wait for the exit event or timeout
        await using (cts.Token.Register(() => exitedTcs.TrySetCanceled()))
        {
            try
            {
                var exitCode = await exitedTcs.Task;
                Assert.That(exitCode, Is.GreaterThanOrEqualTo(0), $"Exit code should be non-negative, was {exitCode}");
            }
            catch (TaskCanceledException)
            {
                Assert.That(terminal.WaitForExit(1000), Is.True, "Process should have exited");
            }
        }
    }

    [Test]
    public async Task Resize_DoesNotThrow()
    {
        using var cts = new CancellationTokenSource(TestTimeoutMs);

        var options = CreateShellCommandOptions("ResizeTest", "echo resize");

        using var terminal = await PtyProvider.SpawnAsync(options, cts.Token);

        Assert.DoesNotThrow(() => terminal.Resize(120, 40));
        Assert.DoesNotThrow(() => terminal.Resize(40, 10));

        terminal.WaitForExit(1000);
    }

    [Test] [Ignore("Not reliable on CI server")]
    public async Task Kill_TerminatesProcess()
    {
        using var cts = new CancellationTokenSource(TestTimeoutMs);

        var options = CreateInteractiveShellOptions("KillTest");

        using var terminal = await PtyProvider.SpawnAsync(options, cts.Token);

        await Task.Delay(500, cts.Token);

        Assert.That(terminal.WaitForExit(100), Is.False, "Process should still be running");

        terminal.Kill();

        var exited = terminal.WaitForExit(5000);
        Assert.That(exited, Is.True, "Process should exit after being killed");
    }

    [Test]
    public async Task WaitForExit_ReturnsFalseWhileProcessIsRunning()
    {
        using var cts = new CancellationTokenSource(TestTimeoutMs);

        var options = CreateInteractiveShellOptions("WaitForExitTest");

        using var terminal = await PtyProvider.SpawnAsync(options, cts.Token);

        await Task.Delay(500, cts.Token);

        Assert.That(terminal.WaitForExit(100), Is.False, "WaitForExit should return false while process is running");

        // Interactive shell - Kill is appropriate here since it won't exit on its own
        terminal.Kill();
        terminal.WaitForExit(1000);
    }

    [Test]
    public async Task EnvironmentVariables_ArePassedToProcess()
    {
        using var cts = new CancellationTokenSource(TestTimeoutMs);

        var command = IsWindows ? "echo %MY_TEST_VAR%" : "echo $MY_TEST_VAR";

        var options = new PtyOptions
        {
            Name = "EnvVarTest",
            Cols = 120,
            Rows = 25,
            Cwd = Environment.CurrentDirectory,
            App = ShellApp,
            CommandLine = IsWindows ? ["/c", command] : ["-c", command],
            VerbatimCommandLine = true,
            Environment = new Dictionary<string, string>
            {
                { "MY_TEST_VAR", "custom_value_12345" },
            },
        };

        using var terminal = await PtyProvider.SpawnAsync(options, cts.Token);

        var output = await ReadOutputAsync(terminal, "custom_value_12345", TimeSpan.FromSeconds(5));

        Assert.That(output, Does.Contain("custom_value_12345"));

        terminal.WaitForExit(1000);
    }

    [Test] [Ignore("Not reliable on CI server")]
    public async Task WorkingDirectory_IsRespected()
    {
        using var cts = new CancellationTokenSource(TestTimeoutMs);

        var command = IsWindows ? "cd" : "pwd";

        var options = CreateShellCommandOptions("CwdTest", command);

        using var terminal = await PtyProvider.SpawnAsync(options, cts.Token);

        var output = await ReadOutputAsync(terminal, IsWindows ? "\\" : "/", TimeSpan.FromSeconds(5));

        Assert.That(
            output,
            Does.Contain(Path.DirectorySeparatorChar),
            $"Output should contain path separator. Actual output: '{output}'");

        terminal.WaitForExit(1000);
    }

    [Test]
    public async Task SpawnAsync_ThrowsOnEmptyApp()
    {
        var options = new PtyOptions
        {
            App = string.Empty,
            Cwd = Environment.CurrentDirectory,
            CommandLine = [],
            Environment = new Dictionary<string, string>(),
        };

        await Assert.ThrowsAsync<ArgumentException>(() => PtyProvider.SpawnAsync(options, CancellationToken.None));
    }

    [Test]
    public async Task SpawnAsync_ThrowsOnEmptyCwd()
    {
        var options = new PtyOptions
        {
            App = ShellApp,
            Cwd = string.Empty,
            CommandLine = [],
            Environment = new Dictionary<string, string>(),
        };

        await Assert.ThrowsAsync<ArgumentException>(() => PtyProvider.SpawnAsync(options, CancellationToken.None));
    }

    [Test]
    public async Task SpawnAsync_ThrowsOnNullCommandLine()
    {
        var options = new PtyOptions
        {
            App = ShellApp,
            Cwd = Environment.CurrentDirectory,
            CommandLine = null!,
            Environment = new Dictionary<string, string>(),
        };

        await Assert.ThrowsAsync<ArgumentNullException>(() => PtyProvider.SpawnAsync(options, CancellationToken.None));
    }

    [Test]
    public async Task SpawnAsync_ThrowsOnNullEnvironment()
    {
        var options = new PtyOptions
        {
            App = ShellApp,
            Cwd = Environment.CurrentDirectory,
            CommandLine = [],
            Environment = null!,
        };

        await Assert.ThrowsAsync<ArgumentNullException>(() => PtyProvider.SpawnAsync(options, CancellationToken.None));
    }

    [Test] [Ignore("Not reliable on CI server")]
    public async Task ExitCode_IsAvailableAfterProcessExits()
    {
        using var cts = new CancellationTokenSource(TestTimeoutMs);

        var options = CreateShellCommandOptions("ExitCodeTest", "echo success && exit");

        using var terminal = await PtyProvider.SpawnAsync(options, cts.Token);

        await ReadOutputAsync(terminal, "success", TimeSpan.FromSeconds(10));

        Assert.That(terminal.WaitForExit(5000), Is.True, "Process should exit");

        var exitCode = terminal.ExitCode;
        Assert.That(exitCode, Is.GreaterThanOrEqualTo(0), $"Exit code should be non-negative, was {exitCode}");
    }

    [Test]
    public async Task Kill_WithSighupIgnoringGrandchild_TerminatesEntireProcessTree()
    {
        var command = IsWindows
            ? "powershell -NoProfile -Command \"$p=(Get-Process -Id $PID).Path; Write-Output ('child='+$PID); & $p -NoProfile -Command 'Write-Output (''grandchild='' + $PID); Start-Sleep -Seconds 90'\""
            : "sh -c 'trap \"\" HUP; (trap \"\" HUP; sleep 90) & echo \"child=$$ grandchild=$!\"; wait'";

        using var terminal = await PtyProvider.SpawnAsync(CreateShellCommandOptions("KillTreeTest", command), CancellationToken.None);
        var output = await ReadOutputAsync(terminal, "grandchild=", TimeSpan.FromSeconds(10));

        var childMatch = Regex.Match(output, @"child=(\d+)");
        var grandchildMatch = Regex.Match(output, @"grandchild=(\d+)");
        Assert.That(childMatch.Success, Is.True, $"Missing child PID in output:\n{output}");
        Assert.That(grandchildMatch.Success, Is.True, $"Missing grandchild PID in output:\n{output}");

        var childPid = int.Parse(childMatch.Groups[1].Value);
        var grandchildPid = int.Parse(grandchildMatch.Groups[1].Value);

        terminal.Kill();

        Assert.That(terminal.WaitForExit(5000), Is.True, "Root process should exit promptly after Kill().");
        await WaitForProcessExitAsync(childPid, TimeSpan.FromSeconds(5));
        await WaitForProcessExitAsync(grandchildPid, TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task Kill_WhenCalledRepeatedlyAndConcurrentlyWithDispose_IsIdempotent()
    {
        using (var exitedTerminal = await PtyProvider.SpawnAsync(CreateShellCommandOptions("KillAfterExitTest", "exit 0"), CancellationToken.None))
        {
            await exitedTerminal.WaitForTerminationAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.DoesNotThrow(() => exitedTerminal.Kill());
            Assert.DoesNotThrow(() => exitedTerminal.Kill());
        }

        var terminal = await PtyProvider.SpawnAsync(CreateInteractiveShellOptions("KillConcurrentDisposeTest"), CancellationToken.None);
        await Task.Delay(200);

        await Task.WhenAll(
            Task.Run(() => terminal.Kill()),
            Task.Run(() => terminal.Kill()),
            Task.Run(() => terminal.Dispose()));

        Assert.That(terminal.WaitForExit(5000), Is.True, "Root process should exit after concurrent Kill/Dispose.");
    }

    [Test]
    public async Task Dispose_AfterBlockedWriteInterruptedByKill_DoesNotThrow()
    {
        var command = IsWindows
            ? "powershell -NoProfile -Command \"Start-Sleep -Seconds 90\""
            : "sleep 90";

        var terminal = await PtyProvider.SpawnAsync(CreateShellCommandOptions("DisposeAfterBlockedWriteTest", command), CancellationToken.None);
        using var drainCts = new CancellationTokenSource();
        var drainTask = Task.Run(() =>
        {
            var buffer = new byte[4096];
            try
            {
                while (!drainCts.IsCancellationRequested && terminal.ReaderStream.Read(buffer, 0, buffer.Length) > 0)
                {
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // Expected once the PTY closes or is disposed.
            }
        });

        var line = new byte[128];
        Array.Fill(line, (byte)'x');
        line[^1] = (byte)'\n';

        var writeTask = Task.Run(() =>
        {
            // Canonical PTY mode blocks write(2) once lines fill the kernel input queue (~1 KB on macOS).
            for (var i = 0; i < 1024; i++)
            {
                terminal.WriterStream.Write(line);
                terminal.WriterStream.Flush();
            }
        });

        await Task.Delay(250);
        if (!IsWindows)
        {
            Assert.That(writeTask.IsCompleted, Is.False, "Writer should be blocked in the kernel PTY input queue before Kill().");
        }

        terminal.Kill();

        try
        {
            await writeTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Expected once Kill() closes the slave end while writing.
        }

        Assert.That(terminal.WaitForExit(5000), Is.True, "Root process should exit promptly after Kill().");
        Assert.DoesNotThrow(() => terminal.Dispose());

        await drainCts.CancelAsync();
        await Task.WhenAny(drainTask, Task.Delay(1000));
    }

    private static async Task WaitForProcessExitAsync(int pid, TimeSpan timeout)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            await process.WaitForExitAsync().WaitAsync(timeout);
        }
        catch (ArgumentException)
        {
            // Process already exited.
        }
    }

    /// <summary>
    ///     Reads output from the terminal until the search text is found or timeout.
    /// </summary>
    private async static Task<string> ReadOutputAsync(IPtyConnection terminal, string searchText, TimeSpan timeout)
    {
        var buffer = new byte[4096];
        var output = new StringBuilder();
        var encoding = new UTF8Encoding(false);
        var stopwatch = Stopwatch.StartNew();

        while (stopwatch.Elapsed < timeout)
        {
            try
            {
                var readTask = Task.Run(() => terminal.ReaderStream.Read(buffer, 0, buffer.Length));
                if (await Task.WhenAny(readTask, Task.Delay(500)) != readTask) continue;

                var bytesRead = readTask.Result;
                if (bytesRead <= 0) continue;

                output.Append(encoding.GetString(buffer, 0, bytesRead));
                if (output.ToString().Contains(searchText))
                    break;
            }
            catch
            {
                break;
            }
        }

        return output.ToString();
    }
}