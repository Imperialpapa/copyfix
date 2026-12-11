namespace CopyFix.Tests;

/// <summary>실행 파일을 거치지 않고 확인하기 쉬운 내부 규칙(경로 계산, 제외 패턴).</summary>
public class InternalsTests
{
    [Fact]
    public void Roots_build_extended_paths_including_drive_roots_and_network_shares()
    {
        var r = new Roots(@"D:\", @"E:\backup\");
        Assert.Equal(@"\\?\D:\", r.S(""));
        Assert.Equal(@"\\?\D:\a\b", r.S(@"a\b"));
        Assert.Equal(@"E:\backup", r.ShowD(""));
        Assert.Equal(@"\\?\E:\backup\x", r.D("x"));

        var unc = new Roots(@"\\server\share\src", @"\\server\share\dst");
        Assert.Equal(@"\\?\UNC\server\share\src\a", unc.S("a"));
        Assert.Equal(@"\\server\share\dst\a", unc.ShowD("a"));
    }

    [Fact]
    public void Link_targets_inside_the_source_are_mapped_into_the_destination()
    {
        var r = new Roots(@"D:\dev", @"E:\copy\dev");

        Assert.Equal(@"E:\copy\dev\a\b", r.MapTarget(@"d:\DEV\a\b", out bool external));
        Assert.False(external);
        Assert.Equal(@"E:\copy\dev", r.MapTarget(@"D:\dev", out external));
        Assert.False(external);

        // 이름이 비슷할 뿐 원본 밖인 경로는 건드리지 않는다.
        Assert.Equal(@"D:\devtools\x", r.MapTarget(@"D:\devtools\x", out external));
        Assert.True(external);

        var root = new Roots(@"D:\", @"E:\backup");
        Assert.Equal(@"E:\backup\a", root.MapTarget(@"D:\a", out external));
        Assert.False(external);
    }

    [Theory]
    [InlineData(@"D:\a", @"D:\a", true)]
    [InlineData(@"D:\a", @"D:\a\b", true)]
    [InlineData(@"D:\a\b", @"D:\a", true)]
    [InlineData(@"D:\a", @"D:\ab", false)]
    [InlineData(@"D:\a", @"E:\a", false)]
    public void Overlapping_roots_are_detected(string src, string dst, bool overlaps) =>
        Assert.Equal(overlaps, new Roots(src, dst).Overlaps);

    [Fact]
    public void Exclude_patterns_match_names_anywhere_and_paths_from_the_root()
    {
        var ex = new Excluder(["node_modules", "*.tmp", @"build\cache", "docs/private", "  "]);

        Assert.True(ex.Match("node_modules", ""));
        Assert.True(ex.Match("Node_Modules", @"a\b"));
        Assert.True(ex.Match("x.TMP", "a"));
        Assert.True(ex.Match("cache", "build"));
        Assert.True(ex.Match("private", "docs"));

        Assert.False(ex.Match("node_modules2", ""));
        Assert.False(ex.Match("cache", "other"));
        Assert.False(ex.Match("cache", @"x\build"));
        Assert.True(new Excluder([]).IsEmpty);
    }

    [Fact]
    public void Exclude_patterns_given_as_full_paths_are_resolved_against_the_roots()
    {
        var roots = new Roots(@"D:\dev", @"E:\backup\dev");
        var ex = new Excluder([@"e:\backup\dev\archive", @"D:\dev\docs\private\", @"X:\other\thing", @"D:\dev", "a<b", "node_modules"], roots);

        // 폴더 안의 전체 경로는 "맨 위의 그 항목"만 가리킨다(이름 패턴처럼 아무 깊이에서나 맞지는 않는다).
        Assert.True(ex.Match("archive", ""));
        Assert.False(ex.Match("archive", "sub"));
        Assert.True(ex.Match("private", "docs"));
        Assert.True(ex.Match("node_modules", @"a\b"));
        Assert.False(ex.Match("thing", "other"));

        Assert.Equal(2, ex.Notes.Count(n => n.Applied));
        Assert.Equal(3, ex.Notes.Count(n => !n.Applied));   // 폴더 밖의 경로, 폴더 자체, 이름에 쓸 수 없는 문자
    }

    [Fact]
    public void Thread_choice_limits_copying_to_eight_and_zero_means_automatic()
    {
        var o = new Options();
        o.SetThreads(2);
        Assert.Equal((2, 2), (o.Threads, o.CopyThreads));
        o.SetThreads(16);
        Assert.Equal((16, 8), (o.Threads, o.CopyThreads));
        o.SetThreads(0);
        Assert.InRange(o.Threads, 2, 16);
        Assert.InRange(o.CopyThreads, 2, 8);
    }

    [Fact]
    public void Pulse_remembers_the_item_held_longest()
    {
        var p = new Pulse();
        Assert.Null(p.Oldest);

        p.Enter(@"a\first");
        Thread.Sleep(50);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var other = new Thread(() => { p.Enter(@"b\second"); entered.Set(); release.Wait(); p.Leave(); });
        other.Start();
        entered.Wait();

        Assert.Equal(@"a\first", p.Oldest);
        p.Leave();
        Assert.Equal(@"b\second", p.Oldest);
        release.Set();
        other.Join();
        Assert.Null(p.Oldest);
        Assert.InRange(p.QuietMs, 0, 5000);
    }

    [Fact]
    public void Stall_is_reported_only_while_working_and_quiet_and_names_the_stuck_item()
    {
        using var f = new Fixture();
        var pulse = new Pulse();
        var watch = new StallWatch(pulse, f.Src, f.Dst) { StallAfterMs = 100, ProbeTimeoutMs = 20_000 };

        pulse.Enter(@"dir\stuck.bin");
        Assert.Null(watch.Check(working: true));     // 방금 진행했으므로 멈춘 것이 아니다
        Thread.Sleep(300);
        Assert.Null(watch.Check(working: false));    // 작업 중이 아니면 조용해도 멈춘 것이 아니다

        Stall? stall = null;
        for (int i = 0; i < 200; i++)                // 임시 폴더가 있는 드라이브는 곧 답한다
        {
            stall = watch.Check(working: true);
            if (stall is { Kind: not StallKind.Checking }) break;
            Thread.Sleep(50);
        }
        Assert.NotNull(stall);
        Assert.NotEqual(StallKind.DriveSilent, stall.Value.Kind);
        Assert.NotEqual(StallKind.Checking, stall.Value.Kind);
        Assert.Null(stall.Value.Drive);
        Assert.Equal(@"dir\stuck.bin", stall.Value.Item);
        Assert.True(stall.Value.Quiet >= TimeSpan.FromMilliseconds(100));

        pulse.Leave();                               // 진행이 다시 시작되면 경고도 사라진다
        Assert.Null(watch.Check(working: true));
    }

    [Fact]
    public void Drive_probe_gets_an_answer_from_a_healthy_drive()
    {
        using var f = new Fixture();
        var probe = new DriveProbe(f.Src);
        for (int i = 0; i < 200 && !probe.Answered; i++) Thread.Sleep(50);

        Assert.True(probe.Answered, "정상 드라이브는 곧바로 답해야 한다");
        Assert.NotEqual(false, probe.Alive(timeoutMs: 1));
        Assert.StartsWith(probe.Name, f.Src, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Items_the_final_check_could_not_look_at_are_not_called_fixed()
    {
        var roots = new Roots(@"D:\s", @"E:\d");
        Scanner Scan() => new(roots, new Options(), false, () => false);
        var copied = new Issue(IssueType.MissingFile, @"dir\a.txt", Kind.File) { State = FixState.Fixed };
        var failed = new Issue(IssueType.MissingFile, @"dir\b.txt", Kind.File) { State = FixState.Failed, Cause = "device error" };
        var elsewhere = new Issue(IssueType.MissingFile, @"other\c.txt", Kind.File) { State = FixState.Fixed };
        var first = new Analysis { Issues = [copied, failed, elsewhere], Scan = Scan() };

        // 최종 검증 때 dir 폴더를 읽지 못했다(예: 도중에 드라이브가 사라짐).
        var final = new Analysis { Issues = [new Issue(IssueType.ScanError, "dir", Kind.Dir) { Cause = "cannot read" }], Scan = Scan() };
        var rows = Engine.RowsAfterFix(first, final).ToDictionary(r => r.It.Rel, r => r);

        Assert.Equal(RowStatus.Unresolved, rows[@"dir\a.txt"].Status);
        Assert.Equal(RowStatus.Unresolved, rows[@"dir\b.txt"].Status);
        Assert.Equal("device error", rows[@"dir\b.txt"].It.Cause);   // 복구 실패 원인은 그대로 남는다
        Assert.Equal(RowStatus.Fixed, rows[@"other\c.txt"].Status);
        Assert.Equal(RowStatus.Manual, rows["dir"].Status);

        // 대상 폴더 자체를 읽지 못했으면 아무것도 "복구됨"이 아니다.
        var lost = new Analysis { Issues = [new Issue(IssueType.ScanError, "", Kind.Dir)], Scan = Scan() };
        Assert.DoesNotContain(Engine.RowsAfterFix(first, lost), r => r.Status == RowStatus.Fixed);
    }

    [Fact]
    public void Verification_falls_back_to_a_cached_read_only_when_direct_reads_are_unsupported()
    {
        static IOException Win32(int code) => new("x", unchecked((int)0x80070000) | code);

        // 직접 읽기를 지원하지 않는 파일시스템: 일반 읽기로 대신해도 된다.
        Assert.True(FileCompare.DirectReadUnsupported(Win32(87)));     // ERROR_INVALID_PARAMETER
        Assert.True(FileCompare.DirectReadUnsupported(Win32(50)));     // ERROR_NOT_SUPPORTED
        Assert.True(FileCompare.DirectReadUnsupported(Win32(1)));      // ERROR_INVALID_FUNCTION
        Assert.True(FileCompare.DirectReadUnsupported(new NotSupportedException()));

        // 장치가 죽었거나 사라진 경우: 캐시에 남은 내용을 읽고 "같음"이라고 해서는 안 된다.
        Assert.False(FileCompare.DirectReadUnsupported(Win32(1117)));  // ERROR_IO_DEVICE
        Assert.False(FileCompare.DirectReadUnsupported(Win32(21)));    // ERROR_NOT_READY
        Assert.False(FileCompare.DirectReadUnsupported(Win32(433)));   // ERROR_NO_SUCH_DEVICE
        Assert.False(FileCompare.DirectReadUnsupported(Win32(121)));   // ERROR_SEM_TIMEOUT
        Assert.False(FileCompare.DirectReadUnsupported(new FileNotFoundException()));
        Assert.False(FileCompare.DirectReadUnsupported(new UnauthorizedAccessException()));

        // 읽을 수 없는 파일은 "다름"이 아니라 "확인하지 못함"(error)으로 돌아온다.
        using var f = new Fixture();
        Fixture.Write(f.S("a.bin"), Fixture.Bytes(5000));
        Assert.False(FileCompare.ContentEqual(Fixture.X(f.S("a.bin")), Fixture.X(f.D("gone.bin")), out string? error));
        Assert.NotNull(error);

        // 정상 드라이브에서는 직접 읽기로 끝까지 비교한다(섹터 크기에 맞지 않는 길이 포함).
        Fixture.Write(f.D("a.bin"), Fixture.Bytes(5000));
        Assert.True(FileCompare.ContentEqual(Fixture.X(f.S("a.bin")), Fixture.X(f.D("a.bin")), out error));
        Assert.Null(error);
    }

    [Fact]
    public void Stall_text_names_the_silent_drive_and_the_stuck_item()
    {
        string silent = Engine.StallText(new Stall(StallKind.DriveSilent, TimeSpan.FromSeconds(83), "E:", @"util\big.bin"));
        Assert.Contains("E:", silent);
        Assert.Contains(@"util\big.bin", silent);

        string slow = Engine.StallText(new Stall(StallKind.DrivesAnswer, TimeSpan.FromSeconds(20), null, null));
        Assert.DoesNotContain("E:", slow);
        Assert.NotEqual(silent, slow);
    }

    [Fact]
    public void File_copy_reports_progress_and_stops_cleanly_when_cancelled()
    {
        using var f = new Fixture();
        byte[] data = Fixture.Bytes(8 * 1024 * 1024);
        Fixture.Write(f.S("big.bin"), data);
        string src = Fixture.X(f.S("big.bin"));

        long seen = 0;
        Assert.Equal(0, Native.CopyFile(src, Fixture.X(f.D("big.bin")), failIfExists: false, () => false, n => seen += n));
        Assert.Equal(data.Length, seen);
        Assert.Equal(data, File.ReadAllBytes(f.D("big.bin")));

        // 중지 요청이 오면 복사를 멈추고, 반쯤 쓴 파일을 남기지 않는다.
        Assert.Equal(Native.ERROR_REQUEST_ABORTED, Native.CopyFile(src, Fixture.X(f.D("stopped.bin")), failIfExists: false, () => true, null));
        Assert.False(Fixture.Exists(f.D("stopped.bin")));
    }

    [Fact]
    public void Only_automatic_types_are_fixable()
    {
        Assert.True(U.IsFixable(IssueType.MissingFile) && U.IsFixable(IssueType.LinkPlaceholder) && U.IsFixable(IssueType.LinkRelink));
        Assert.True(U.IsManual(IssueType.DstNewer) && U.IsManual(IssueType.LinkExpanded) && U.IsManual(IssueType.TypeMismatch));
        Assert.False(U.IsFixable(IssueType.Extra) || U.IsManual(IssueType.Extra));
    }
}
