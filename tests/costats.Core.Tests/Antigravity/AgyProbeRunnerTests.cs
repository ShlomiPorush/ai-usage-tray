using System.Diagnostics;
using costats.Application.Settings;
using costats.Core.Antigravity;
using costats.Infrastructure.Antigravity;
using Xunit;

namespace costats.Core.Tests.Antigravity;

/// <summary>
/// The runner on real Windows processes. agy is never started: every test
/// uses cmd.exe as a stand-in, and the long-running stand-ins start a child
/// (ping) so the job's hold on the whole process tree is checked.
/// </summary>
public sealed class AgyProbeRunnerTests : IDisposable
{
    private static readonly TimeSpan Fifteen = TimeSpan.FromMinutes(15);

    private readonly string _basePath = AgyFixtures.NewBasePath("runner");
    private readonly string _fixtureDirectory;

    public AgyProbeRunnerTests()
    {
        // A space in the path, like the real profile folder.
        _fixtureDirectory = Path.Combine(_basePath, "fix ture");
        Directory.CreateDirectory(_fixtureDirectory);
    }

    public void Dispose() => AgyFixtures.DeleteQuietly(_basePath);

    private string ProbeDirectory => Path.Combine(_basePath, "AIUsageTray", AgyProbeRunner.FolderName);

    [Fact]
    public void A_started_process_is_in_its_job_with_only_kill_on_close_and_terminate_ends_the_child()
    {
        var workDirectory = Directory.CreateDirectory(Path.Combine(_basePath, "direct")).FullName;
        using var job = JobObjectProcess.Start(
            AgyFixtures.CmdExe,
            LongRunningCommand(),
            workDirectory,
            AgyProbeRunner.BuildEnvironment());

        Assert.True(job.IsInJob());
        Assert.Equal(JobObjectProcess.JobObjectLimitKillOnJobClose, job.QueryLimitFlags());

        WaitUntil(() => job.ActiveProcessCount() >= 2, "the child (ping) never started");
        var ids = job.ProcessIds();
        Assert.Contains(job.ProcessId, ids);
        Assert.True(ids.Count >= 2);

        job.Terminate(TimeSpan.FromSeconds(5));

        AssertAllExited(ids);
        WaitUntil(() => job.ActiveProcessCount() == 0, "processes survived TerminateJobObject");
    }

    [Fact]
    public void Closing_the_job_without_terminate_still_ends_the_whole_tree()
    {
        var workDirectory = Directory.CreateDirectory(Path.Combine(_basePath, "close")).FullName;
        IReadOnlyList<int> ids;
        using (var job = JobObjectProcess.Start(
                   AgyFixtures.CmdExe,
                   LongRunningCommand(),
                   workDirectory,
                   AgyProbeRunner.BuildEnvironment()))
        {
            WaitUntil(() => job.ActiveProcessCount() >= 2, "the child (ping) never started");
            ids = job.ProcessIds();
        }

        AssertAllExited(ids);
    }

    [Fact]
    public void Standard_output_goes_to_the_given_file_and_standard_error_nowhere()
    {
        var workDirectory = Directory.CreateDirectory(Path.Combine(_basePath, "redirect")).FullName;
        var outputPath = Path.Combine(workDirectory, "out.txt");
        using (var output = File.OpenHandle(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
        using (var job = JobObjectProcess.Start(
                   AgyFixtures.CmdExe,
                   Quote(AgyFixtures.CmdExe) + " /d /c echo hello& echo oops 1>&2",
                   workDirectory,
                   AgyProbeRunner.BuildEnvironment(),
                   output))
        {
            Assert.True(job.IsInJob());
            WaitUntil(() => job.HasExited, "the process never exited");
        }

        Assert.Equal("hello", File.ReadAllText(outputPath).Trim());
    }

    [Fact]
    public async Task Success_reads_the_output_ends_the_tree_and_deletes_the_probe_folder()
    {
        var fixture = WriteFixture("usage.json", AgyFixtures.UsageOutput);
        var launch = new LaunchRecorder(waitForChild: true);
        var runner = Runner(ChildThenPrintCommand(fixture), launch);

        var result = await runner.RunAsync(new AgyProbeRequest(Fifteen), CancellationToken.None);

        Assert.Equal(AgyProbeStatus.Success, result.Status);
        Assert.Equal(100, result.Quota!.GeminiWeekly!.UsedPercent);
        Assert.Equal(1, launch.Count);
        Assert.True(launch.InJob);
        AssertAllExited(launch.ProcessIds);
        AssertNoProbeFolders();

        var stored = AgyProbeSchedule.Parse(File.ReadAllText(Path.Combine(ProbeDirectory, AgyProbeRunner.ScheduleFileName)));
        Assert.False(stored.State!.InProgress);
        Assert.Null(stored.State.BackoffUntil);
    }

    [Theory]
    [InlineData("1.1.10")]
    [InlineData("")]
    public async Task An_agy_too_old_for_usage_is_never_asked_for_quota(string version)
    {
        var fixture = WriteFixture("usage.json", AgyFixtures.UsageOutput);
        var launch = new LaunchRecorder(waitForChild: false);
        var runner = Runner(PrintCommand(fixture), launch, version: version);

        var result = await runner.RunAsync(new AgyProbeRequest(Fifteen), CancellationToken.None);

        Assert.Equal(AgyProbeStatus.AgyTooOld, result.Status);
        Assert.True(result.IsFailure);
        Assert.Equal(0, launch.Count);
        AssertNoProbeFolders();
    }

    [Fact]
    public async Task A_version_check_that_never_ends_is_stopped_by_the_deadline()
    {
        var launch = new LaunchRecorder(waitForChild: false);
        var runner = new AgyProbeRunner(null, new AgyProbeRunnerOptions
        {
            BasePath = _basePath,
            ResolveExecutable = () => AgyFixtures.CmdExe,
            VersionCommandLine = _ => LongRunningCommand(),
            UsageCommandLine = (_, _) => LongRunningCommand(),
            Deadline = TimeSpan.FromSeconds(1),
            OnLaunched = launch.Record
        });

        var result = await runner.RunAsync(new AgyProbeRequest(Fifteen), CancellationToken.None);

        Assert.Equal(AgyProbeStatus.NoQuota, result.Status);
        Assert.Equal(0, launch.Count);
        AssertNoProbeFolders();
    }

    [Fact]
    public async Task Early_exit_without_a_payload_is_no_quota_before_the_deadline()
    {
        var runner = Runner(Quote(AgyFixtures.CmdExe) + " /d /c exit 3", deadline: TimeSpan.FromSeconds(30));
        var stopwatch = Stopwatch.StartNew();

        var result = await runner.RunAsync(new AgyProbeRequest(Fifteen), CancellationToken.None);

        Assert.Equal(AgyProbeStatus.NoQuota, result.Status);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(15), $"took {stopwatch.Elapsed}");
        AssertNoProbeFolders();
    }

    [Fact]
    public async Task The_deadline_ends_a_process_that_never_reports_quota()
    {
        var launch = new LaunchRecorder(waitForChild: true);
        var runner = Runner(LongRunningCommand(), launch, TimeSpan.FromSeconds(1));

        var result = await runner.RunAsync(new AgyProbeRequest(Fifteen), CancellationToken.None);

        Assert.Equal(AgyProbeStatus.NoQuota, result.Status);
        AssertAllExited(launch.ProcessIds);
        AssertNoProbeFolders();
    }

    [Fact]
    public async Task Quota_without_gemini_is_unsupported_format()
    {
        var fixture = WriteFixture("usage.json", AgyFixtures.ThirdPartyOnlyOutput);
        var runner = Runner(PrintCommand(fixture));

        var result = await runner.RunAsync(new AgyProbeRequest(Fifteen), CancellationToken.None);

        Assert.Equal(AgyProbeStatus.UnsupportedFormat, result.Status);
        AssertNoProbeFolders();
    }

    [Fact]
    public async Task A_missing_executable_fails_to_launch_and_leaves_nothing_behind()
    {
        var runner = new AgyProbeRunner(null, new AgyProbeRunnerOptions
        {
            BasePath = _basePath,
            ResolveExecutable = () => Path.Combine(_basePath, "missing", "agy.exe")
        });

        var result = await runner.RunAsync(new AgyProbeRequest(Fifteen), CancellationToken.None);

        Assert.Equal(AgyProbeStatus.LaunchFailed, result.Status);
        AssertNoProbeFolders();
    }

    [Fact]
    public async Task Caller_cancellation_ends_the_process_and_is_reported_as_cancelled()
    {
        var launch = new LaunchRecorder(waitForChild: true);
        var runner = Runner(LongRunningCommand(), launch, TimeSpan.FromSeconds(30));
        using var cancel = new CancellationTokenSource();

        var run = runner.RunAsync(new AgyProbeRequest(Fifteen), cancel.Token);
        await launch.Launched.WaitAsync(TimeSpan.FromSeconds(10));
        cancel.Cancel();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(AgyProbeStatus.Cancelled, result.Status);
        AssertAllExited(launch.ProcessIds);
        AssertNoProbeFolders();
        var stored = AgyProbeSchedule.Parse(File.ReadAllText(Path.Combine(ProbeDirectory, AgyProbeRunner.ScheduleFileName)));
        Assert.False(stored.State!.InProgress);
    }

    [Fact]
    public async Task Cancellation_keeps_the_stored_failure_count_and_backoff()
    {
        var start = new DateTimeOffset(2026, 10, 30, 8, 0, 0, TimeSpan.Zero);
        var time = new ManualTimeProvider(start);
        var uptime = new FakeUptime(50_000_000) { BootId = 7 };
        var expiredBackoff = start.AddMinutes(-5);
        Directory.CreateDirectory(ProbeDirectory);
        File.WriteAllText(
            Path.Combine(ProbeDirectory, AgyProbeRunner.ScheduleFileName),
            AgyProbeSchedule.Serialize(new AgyProbeScheduleState(
                start.AddHours(-2), uptime.Value - 7_200_000, InProgress: false, expiredBackoff, ConsecutiveFailures: 3, BootId: 7)));
        var launch = new LaunchRecorder(waitForChild: false);
        var runner = new AgyProbeRunner(null, new AgyProbeRunnerOptions
        {
            BasePath = _basePath,
            ResolveExecutable = () => AgyFixtures.CmdExe,
            VersionCommandLine = _ => VersionCommand(SupportedVersion),
            UsageCommandLine = (_, _) => LongRunningCommand(),
            Deadline = TimeSpan.FromSeconds(30),
            Time = time,
            Uptime = uptime,
            OnLaunched = launch.Record
        });
        using var cancel = new CancellationTokenSource();

        var run = runner.RunAsync(new AgyProbeRequest(Fifteen), cancel.Token);
        await launch.Launched.WaitAsync(TimeSpan.FromSeconds(10));
        cancel.Cancel();
        Assert.Equal(AgyProbeStatus.Cancelled, (await run.WaitAsync(TimeSpan.FromSeconds(10))).Status);

        var stored = AgyProbeSchedule.Parse(File.ReadAllText(Path.Combine(ProbeDirectory, AgyProbeRunner.ScheduleFileName))).State!;
        Assert.Equal(3, stored.ConsecutiveFailures);
        Assert.Equal(expiredBackoff, stored.BackoffUntil);
        Assert.False(stored.InProgress);
    }

    [Fact]
    public async Task A_success_is_stored_and_shown_while_the_schedule_waits()
    {
        var (runner, time, _) = TimedRunner();

        var first = await runner.RunAsync(new AgyProbeRequest(Fifteen), CancellationToken.None);
        Assert.Equal(AgyProbeStatus.Success, first.Status);
        var text = File.ReadAllText(Path.Combine(ProbeDirectory, AgyProbeRunner.LastQuotaFileName));
        Assert.DoesNotContain("@", text, StringComparison.Ordinal);

        time.Advance(TimeSpan.FromMinutes(5));
        var waiting = await runner.RunAsync(new AgyProbeRequest(Fifteen), CancellationToken.None);

        Assert.Equal(AgyProbeStatus.Waiting, waiting.Status);
        Assert.Equal(100, waiting.Quota!.GeminiWeekly!.UsedPercent);
        Assert.Equal(first.CompletedAt, waiting.CompletedAt);
    }

    [Fact]
    public async Task A_new_process_shows_the_stored_quota_while_it_waits()
    {
        var (runner, time, uptime) = TimedRunner();
        Assert.Equal(AgyProbeStatus.Success, (await runner.RunAsync(new AgyProbeRequest(Fifteen), CancellationToken.None)).Status);

        // The tray restarts: same boot, new runner.
        time.Advance(TimeSpan.FromMinutes(3));
        uptime.Advance(TimeSpan.FromMinutes(3));
        var (restarted, _, _) = TimedRunner(time, uptime);
        var waiting = await restarted.RunAsync(new AgyProbeRequest(Fifteen), CancellationToken.None);

        Assert.Equal(AgyProbeStatus.Waiting, waiting.Status);
        Assert.NotNull(waiting.Quota);
    }

    [Fact]
    public async Task A_stored_quota_is_not_shown_after_a_failed_check()
    {
        var (runner, time, uptime) = TimedRunner();
        Assert.Equal(AgyProbeStatus.Success, (await runner.RunAsync(new AgyProbeRequest(Fifteen), CancellationToken.None)).Status);

        time.Advance(TimeSpan.FromMinutes(20));
        uptime.Advance(TimeSpan.FromMinutes(20));
        var failing = new AgyProbeRunner(null, new AgyProbeRunnerOptions
        {
            BasePath = _basePath,
            ResolveExecutable = () => AgyFixtures.CmdExe,
            VersionCommandLine = _ => VersionCommand(SupportedVersion),
            UsageCommandLine = (_, _) => Quote(AgyFixtures.CmdExe) + " /d /c exit 3",
            Deadline = TimeSpan.FromSeconds(10),
            Time = time,
            Uptime = uptime
        });
        Assert.Equal(AgyProbeStatus.NoQuota, (await failing.RunAsync(new AgyProbeRequest(Fifteen), CancellationToken.None)).Status);

        time.Advance(TimeSpan.FromMinutes(1));
        var waiting = await failing.RunAsync(new AgyProbeRequest(Fifteen), CancellationToken.None);

        Assert.Equal(AgyProbeStatus.Waiting, waiting.Status);
        Assert.Null(waiting.Quota);
    }

    [Fact]
    public async Task A_stored_window_that_has_reset_is_not_shown()
    {
        var (runner, time, _) = TimedRunner();
        Assert.Equal(AgyProbeStatus.Success, (await runner.RunAsync(new AgyProbeRequest(Fifteen), CancellationToken.None)).Status);

        time.Now = new DateTimeOffset(2026, 11, 4, 13, 0, 0, TimeSpan.Zero);
        File.WriteAllText(
            Path.Combine(ProbeDirectory, AgyProbeRunner.ScheduleFileName),
            AgyProbeSchedule.Serialize(new AgyProbeScheduleState(
                time.Now.AddMinutes(-1), 0, InProgress: false, null, ConsecutiveFailures: 0, BootId: 7)));
        var waiting = await runner.RunAsync(new AgyProbeRequest(Fifteen), CancellationToken.None);

        Assert.Equal(AgyProbeStatus.Waiting, waiting.Status);
        Assert.Null(waiting.Quota);
    }

    private (AgyProbeRunner Runner, ManualTimeProvider Time, FakeUptime Uptime) TimedRunner(
        ManualTimeProvider? time = null,
        FakeUptime? uptime = null)
    {
        time ??= new ManualTimeProvider(AgyFixtures.CheckedAt);
        uptime ??= new FakeUptime(50_000_000) { BootId = 7 };
        var fixture = WriteFixture("usage.json", AgyFixtures.UsageOutput);
        var runner = new AgyProbeRunner(null, new AgyProbeRunnerOptions
        {
            BasePath = _basePath,
            ResolveExecutable = () => AgyFixtures.CmdExe,
            VersionCommandLine = _ => VersionCommand(SupportedVersion),
            UsageCommandLine = (_, _) => PrintCommand(fixture),
            Time = time,
            Uptime = uptime
        });
        return (runner, time, uptime);
    }

    [Fact]
    public async Task A_success_resets_the_stored_failure_count_and_backoff()
    {
        var start = new DateTimeOffset(2026, 10, 30, 8, 0, 0, TimeSpan.Zero);
        var time = new ManualTimeProvider(start);
        var uptime = new FakeUptime(50_000_000) { BootId = 7 };
        Directory.CreateDirectory(ProbeDirectory);
        File.WriteAllText(
            Path.Combine(ProbeDirectory, AgyProbeRunner.ScheduleFileName),
            AgyProbeSchedule.Serialize(new AgyProbeScheduleState(
                start.AddHours(-2), uptime.Value - 7_200_000, InProgress: false, start.AddMinutes(-5), ConsecutiveFailures: 4, BootId: 7)));
        var fixture = WriteFixture("usage.json", AgyFixtures.UsageOutput);
        var runner = new AgyProbeRunner(null, new AgyProbeRunnerOptions
        {
            BasePath = _basePath,
            ResolveExecutable = () => AgyFixtures.CmdExe,
            VersionCommandLine = _ => VersionCommand(SupportedVersion),
            UsageCommandLine = (_, _) => PrintCommand(fixture),
            Time = time,
            Uptime = uptime
        });

        Assert.Equal(AgyProbeStatus.Success, (await runner.RunAsync(new AgyProbeRequest(Fifteen), CancellationToken.None)).Status);

        var stored = AgyProbeSchedule.Parse(File.ReadAllText(Path.Combine(ProbeDirectory, AgyProbeRunner.ScheduleFileName))).State!;
        Assert.Equal(0, stored.ConsecutiveFailures);
        Assert.Null(stored.BackoffUntil);
    }

    [Fact]
    public async Task A_held_lock_means_busy_and_nothing_starts()
    {
        Directory.CreateDirectory(ProbeDirectory);
        using var held = new FileStream(
            Path.Combine(ProbeDirectory, AgyProbeRunner.LockFileName),
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None);
        var launch = new LaunchRecorder(waitForChild: false);

        var result = await Runner(LongRunningCommand(), launch).RunAsync(new AgyProbeRequest(Fifteen), CancellationToken.None);

        Assert.Equal(AgyProbeStatus.Busy, result.Status);
        Assert.Equal(0, launch.Count);
    }

    [Fact]
    public async Task A_second_runner_is_busy_while_the_first_one_runs()
    {
        var first = new LaunchRecorder(waitForChild: false);
        var second = new LaunchRecorder(waitForChild: false);
        var running = Runner(LongRunningCommand(), first, TimeSpan.FromSeconds(3))
            .RunAsync(new AgyProbeRequest(Fifteen), CancellationToken.None);
        await first.Launched.WaitAsync(TimeSpan.FromSeconds(10));

        var result = await Runner(LongRunningCommand(), second).RunAsync(new AgyProbeRequest(Fifteen), CancellationToken.None);

        Assert.Equal(AgyProbeStatus.Busy, result.Status);
        Assert.Equal(0, second.Count);
        Assert.Equal(AgyProbeStatus.NoQuota, (await running).Status);
    }

    [Fact]
    public async Task Two_sources_racing_start_exactly_one_check()
    {
        var launches = 0;
        AntigravityAgySource NewSource() => new(
            new AppSettings { AntigravityEnabled = true },
            new AgyProbeRunner(null, new AgyProbeRunnerOptions
            {
                BasePath = _basePath,
                ResolveExecutable = () => AgyFixtures.CmdExe,
                VersionCommandLine = _ => VersionCommand(SupportedVersion),
                UsageCommandLine = (_, _) => LongRunningCommand(),
                Deadline = TimeSpan.FromSeconds(1.5),
                OnLaunched = _ => Interlocked.Increment(ref launches)
            }),
            null,
            TimeProvider.System,
            TimeSpan.FromMilliseconds(50));
        var sources = Enumerable.Range(0, 4).Select(_ => NewSource()).ToList();
        using var start = new ManualResetEventSlim();

        var reads = sources
            .Select(source => Task.Run(async () =>
            {
                start.Wait();
                return await source.ReadAsync(CancellationToken.None);
            }))
            .ToList();
        start.Set();
        await Task.WhenAll(reads).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(1, launches);
        AssertNoProbeFolders();
    }

    [Fact]
    public async Task A_lock_that_cannot_be_opened_is_storage_failed()
    {
        // A folder named like the lock file cannot be opened as a file: access denied.
        Directory.CreateDirectory(Path.Combine(ProbeDirectory, AgyProbeRunner.LockFileName));
        var launch = new LaunchRecorder(waitForChild: false);

        var result = await Runner(LongRunningCommand(), launch).RunAsync(new AgyProbeRequest(Fifteen), CancellationToken.None);

        Assert.Equal(AgyProbeStatus.StorageFailed, result.Status);
        Assert.Equal(0, launch.Count);
    }

    [Fact]
    public async Task A_data_folder_that_cannot_be_created_is_storage_failed()
    {
        var dataRoot = Path.Combine(_basePath, "AIUsageTray");
        Directory.CreateDirectory(dataRoot);
        File.WriteAllText(Path.Combine(dataRoot, AgyProbeRunner.FolderName), "a file where the folder should be");
        var launch = new LaunchRecorder(waitForChild: false);

        var result = await Runner(LongRunningCommand(), launch).RunAsync(new AgyProbeRequest(Fifteen), CancellationToken.None);

        Assert.Equal(AgyProbeStatus.StorageFailed, result.Status);
        Assert.Equal(0, launch.Count);
    }

    [Fact]
    public async Task The_first_run_sweeps_leftover_probe_folders_and_nothing_else()
    {
        var leftover = Directory.CreateDirectory(Path.Combine(ProbeDirectory, "0123456789abcdef0123456789abcdef")).FullName;
        File.WriteAllText(Path.Combine(leftover, "payload.json"), AgyFixtures.UsageOutputWithPlaceholderEmail);
        Directory.CreateDirectory(Path.Combine(ProbeDirectory, "empty-leftover"));
        var unrelated = Path.Combine(ProbeDirectory, "keep.txt");
        File.WriteAllText(unrelated, "not ours to delete");
        var runner = new AgyProbeRunner(null, new AgyProbeRunnerOptions
        {
            BasePath = _basePath,
            ResolveExecutable = () => null
        });

        await runner.RunAsync(new AgyProbeRequest(Fifteen), CancellationToken.None);

        AssertNoProbeFolders();
        Assert.True(File.Exists(unrelated));

        // Only once per runner lifetime: a folder that appears later stays until the next start.
        var later = Directory.CreateDirectory(Path.Combine(ProbeDirectory, "later")).FullName;
        await runner.RunAsync(new AgyProbeRequest(Fifteen), CancellationToken.None);
        Assert.True(Directory.Exists(later));
    }

    [Fact]
    public void Output_that_grows_past_the_limit_while_it_is_read_is_none()
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(
            AgyFixtures.UsageOutput + new string(' ', AgyProbeRunner.MaxPayloadBytes + 10));
        using var stream = new GrowingStream(bytes, reportedLength: 100);

        Assert.Null(AgyProbeRunner.ReadOutput(stream));
    }

    [Fact]
    public void An_output_file_larger_than_the_limit_is_none()
    {
        var path = WriteFixture("huge.json", AgyFixtures.UsageOutput + new string(' ', AgyProbeRunner.MaxPayloadBytes + 10));
        using var stream = File.OpenRead(path);

        Assert.Null(AgyProbeRunner.ReadOutput(stream));
    }

    [Fact]
    public void Output_within_the_limit_is_read()
    {
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(AgyFixtures.UsageOutput));

        Assert.Equal(AgyFixtures.UsageOutput, AgyProbeRunner.ReadOutput(stream));
    }

    /// <summary>A stream that reports a smaller length than it delivers, like a file still being written.</summary>
    private sealed class GrowingStream(byte[] content, long reportedLength) : MemoryStream(content)
    {
        public override long Length => reportedLength;
    }

    [Fact]
    public void The_agy_command_lines_ask_for_the_version_and_for_usage_as_json_with_the_log_inside_the_probe_folder()
    {
        const string executable = @"C:\Users\Some One\AppData\Local\agy\bin\agy.exe";

        Assert.Equal(
            "\"C:\\Users\\Some One\\AppData\\Local\\agy\\bin\\agy.exe\" --version",
            AgyProbeRunner.BuildVersionCommandLine(executable));
        Assert.Equal(
            "\"C:\\Users\\Some One\\AppData\\Local\\agy\\bin\\agy.exe\" -p /usage --output-format json " +
            "--settings \"{\\\"disableSlashCommands\\\":false}\" " +
            "--log-file \"C:\\Users\\Some One\\AppData\\Local\\AIUsageTray\\antigravity-probe\\abc\\agy.log\"",
            AgyProbeRunner.BuildUsageCommandLine(executable, @"C:\Users\Some One\AppData\Local\AIUsageTray\antigravity-probe\abc"));
    }

    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("two words", "\"two words\"")]
    [InlineData("", "\"\"")]
    [InlineData("say \"hi\"", "\"say \\\"hi\\\"\"")]
    [InlineData(@"C:\path with space\", "\"C:\\path with space\\\\\"")]
    [InlineData(@"a\\""b", "\"a\\\\\\\\\\\"b\"")]
    public void Arguments_are_quoted_with_the_windows_argv_rules(string argument, string expected)
    {
        var builder = new System.Text.StringBuilder();
        JobObjectProcess.AppendQuotedArgument(builder, argument);

        Assert.Equal(expected, builder.ToString());
    }

    [Fact]
    public void The_environment_disables_agy_auto_update_and_the_block_is_sorted_and_double_terminated()
    {
        var environment = AgyProbeRunner.BuildEnvironment();
        Assert.Equal("true", environment["AGY_CLI_DISABLE_AUTO_UPDATE"]);
        Assert.False(string.IsNullOrEmpty(environment["USERPROFILE"]));

        var block = JobObjectProcess.BuildEnvironmentBlock(new Dictionary<string, string>
        {
            ["b"] = "2",
            ["A"] = "1"
        });
        Assert.Equal("A=1\0b=2\0\0", block);
    }

    private const string SupportedVersion = "1.5.22";

    private AgyProbeRunner Runner(
        string usageCommandLine,
        LaunchRecorder? launch = null,
        TimeSpan? deadline = null,
        string version = SupportedVersion) =>
        new(null, new AgyProbeRunnerOptions
        {
            BasePath = _basePath,
            ResolveExecutable = () => AgyFixtures.CmdExe,
            VersionCommandLine = _ => VersionCommand(version),
            UsageCommandLine = (_, _) => usageCommandLine,
            Deadline = deadline ?? TimeSpan.FromSeconds(15),
            OnLaunched = launch is null ? null : launch.Record
        });

    private static string VersionCommand(string version) =>
        Quote(AgyFixtures.CmdExe) + (version.Length == 0 ? " /d /c exit 0" : " /d /c echo " + version);

    private static string LongRunningCommand() =>
        Quote(AgyFixtures.CmdExe) + " /d /c ping -n 60 127.0.0.1 >nul";

    private static string PrintCommand(string fixture) =>
        Quote(AgyFixtures.CmdExe) + $" /d /c type {Quote(fixture)}";

    private static string ChildThenPrintCommand(string fixture) =>
        Quote(AgyFixtures.CmdExe) + $" /d /c start /b ping -n 60 127.0.0.1 >nul & ping -n 2 127.0.0.1 >nul & type {Quote(fixture)}";

    private static string Quote(string path) => "\"" + path + "\"";

    private string WriteFixture(string name, string content)
    {
        var path = Path.Combine(_fixtureDirectory, name);
        File.WriteAllText(path, content);
        return path;
    }

    private void AssertNoProbeFolders()
    {
        if (Directory.Exists(ProbeDirectory))
        {
            Assert.Empty(Directory.GetDirectories(ProbeDirectory));
        }
    }

    private static void AssertAllExited(IEnumerable<int> processIds)
    {
        foreach (var id in processIds)
        {
            try
            {
                using var process = Process.GetProcessById(id);
                Assert.True(process.WaitForExit(5000), $"process {id} is still running");
            }
            catch (ArgumentException)
            {
                // Already gone.
            }
        }
    }

    private static void WaitUntil(Func<bool> condition, string message)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, message);
            Thread.Sleep(20);
        }
    }

    private sealed class LaunchRecorder(bool waitForChild)
    {
        private readonly TaskCompletionSource _launched = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public bool InJob { get; private set; }

        public IReadOnlyList<int> ProcessIds { get; private set; } = [];

        public Task Launched => _launched.Task;

        public void Record(JobObjectProcess job)
        {
            Interlocked.Increment(ref _count);
            InJob = job.IsInJob();
            if (waitForChild)
            {
                WaitUntil(() => job.ActiveProcessCount() >= 2, "the child (ping) never started");
            }

            ProcessIds = job.ProcessIds();
            _launched.TrySetResult();
        }
    }
}
