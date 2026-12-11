namespace CopyFix.Tests;

/// <summary>
/// copyfix.exe 를 실제로 실행해 "검사 → 복구 → 다시 검사" 결과를 확인하는 테스트.
/// 보고서(CSV)의 고정 코드 열과 종료 코드, 그리고 디스크의 실제 상태만 본다(화면 문구에는 의존하지 않음).
/// </summary>
public class CompareAndFixTests
{
    [Fact]
    public void Identical_trees_report_nothing()
    {
        using var f = new Fixture();
        f.Both(@"a\one.txt");
        f.Both(@"a\b\two.txt", "x");

        var r = f.Run();

        Assert.True(r.ExitCode == 0, r.Dump());
        Assert.Empty(r.Rows);
    }

    [Fact]
    public void Missing_files_and_folders_are_reported_then_copied()
    {
        using var f = new Fixture();
        f.Both(@"keep\k.txt");
        f.OnlySrc(@"a\file.txt", "hello");
        byte[] data = Fixture.Bytes(100_000);
        Fixture.Write(f.S(@"a\sub\deep\bin.dat"), data);
        Fixture.Mkdir(f.S("empty"));

        var check = f.Run();
        Assert.Equal(1, check.ExitCode);
        Assert.Equal(("MissingFile", "Todo"), (check.Row(@"a\file.txt").Type, check.Row(@"a\file.txt").Status));
        Assert.Equal("MissingDir", check.Row(@"a\sub\deep").Type);
        Assert.Equal("MissingDir", check.Row("empty").Type);
        Assert.False(Fixture.Exists(f.D("a")), "검사 모드는 아무것도 바꾸면 안 된다");

        var fix = f.Run("--fix");
        Assert.True(fix.ExitCode == 0, fix.Dump());
        Assert.All(fix.Rows, row => Assert.Equal("Fixed", row.Status));
        Assert.Equal("hello", Fixture.Read(f.D(@"a\file.txt")));
        Assert.Equal(data, File.ReadAllBytes(f.D(@"a\sub\deep\bin.dat")));
        Assert.True(Directory.Exists(f.D("empty")));
        Assert.Equal(Fixture.Old, File.GetLastWriteTimeUtc(f.D(@"a\file.txt")));

        var again = f.Run();
        Assert.True(again.ExitCode == 0 && again.Rows.Count == 0, again.Dump());
    }

    [Fact]
    public void Truncated_file_is_recopied()
    {
        using var f = new Fixture();
        byte[] data = Fixture.Bytes(200_000);
        Fixture.Write(f.S("big.bin"), data);
        Fixture.Write(f.D("big.bin"), data[..50_000]);

        Assert.Equal("SizeMismatch", f.Run().Row("big.bin").Type);

        var fix = f.Run("--fix");
        Assert.True(fix.ExitCode == 0, fix.Dump());
        Assert.Equal(data, File.ReadAllBytes(f.D("big.bin")));
    }

    [Fact]
    public void Large_file_is_copied_and_verified()
    {
        using var f = new Fixture();
        byte[] data = Fixture.Bytes(6 * 1024 * 1024);   // 진행률 보고 경로를 타는 크기
        Fixture.Write(f.S("video.bin"), data);

        var fix = f.Run("--fix");

        Assert.True(fix.ExitCode == 0, fix.Dump());
        Assert.Equal(data, File.ReadAllBytes(f.D("video.bin")));
        Assert.Equal(Fixture.Old, File.GetLastWriteTimeUtc(f.D("video.bin")));
    }

    [Fact]
    public void Silent_corruption_is_found_only_with_content_option()
    {
        using var f = new Fixture();
        byte[] good = Fixture.Bytes(64_000);
        byte[] bad = (byte[])good.Clone();
        bad[12_345] ^= 0xFF;
        Fixture.Write(f.S("c.bin"), good);
        Fixture.Write(f.D("c.bin"), bad);   // 크기·수정 시각은 같고 내용만 다름

        var quick = f.Run();
        Assert.True(quick.ExitCode == 0 && quick.Rows.Count == 0, quick.Dump());

        var deep = f.Run("--content");
        Assert.Equal(1, deep.ExitCode);
        Assert.Equal("ContentMismatch", deep.Row("c.bin").Type);

        var fix = f.Run("--fix", "--content");
        Assert.True(fix.ExitCode == 0, fix.Dump());
        Assert.Equal(good, File.ReadAllBytes(f.D("c.bin")));
    }

    [Fact]
    public void Time_only_difference_is_fixed_without_touching_content()
    {
        using var f = new Fixture();
        Fixture.Write(f.S("t.txt"), "same");
        Fixture.Write(f.D("t.txt"), "same", Fixture.Old.AddDays(-30));

        Assert.Equal("TimeOnly", f.Run().Row("t.txt").Type);

        var fix = f.Run("--fix");
        Assert.True(fix.ExitCode == 0, fix.Dump());
        Assert.Equal(Fixture.Old, File.GetLastWriteTimeUtc(f.D("t.txt")));
        Assert.Equal("same", Fixture.Read(f.D("t.txt")));
    }

    [Fact]
    public void Newer_destination_file_is_kept_unless_asked_to_overwrite()
    {
        using var f = new Fixture();
        Fixture.Write(f.S("n.txt"), "old version");
        Fixture.Write(f.D("n.txt"), "edited later in destination", Fixture.Old.AddDays(100));

        var fix = f.Run("--fix");
        Assert.Equal(1, fix.ExitCode);
        Assert.Equal(("DstNewer", "Manual"), (fix.Row("n.txt").Type, fix.Row("n.txt").Status));
        Assert.Equal("edited later in destination", Fixture.Read(f.D("n.txt")));

        var forced = f.Run("--fix", "--overwrite-newer");
        Assert.True(forced.ExitCode == 0, forced.Dump());
        Assert.Equal("old version", Fixture.Read(f.D("n.txt")));
    }

    [Fact]
    public void Items_only_in_destination_are_kept()
    {
        using var f = new Fixture();
        f.Both("a.txt");
        f.OnlyDst("extra.txt");
        f.OnlyDst(@"extra_dir\x.txt");

        var fix = f.Run("--fix");

        Assert.True(fix.ExitCode == 0, fix.Dump());
        Assert.Equal(("Extra", "Info"), (fix.Row("extra.txt").Type, fix.Row("extra.txt").Status));
        Assert.Equal("Extra", fix.Row("extra_dir").Type);
        Assert.True(Fixture.Exists(f.D("extra.txt")) && Fixture.Exists(f.D(@"extra_dir\x.txt")));
    }

    [Fact]
    public void Names_and_paths_that_ordinary_tools_cannot_copy_are_copied()
    {
        using var f = new Fixture();
        string longRel = string.Join("\\", Enumerable.Repeat(new string('L', 60), 5)) + @"\deep.txt";
        Fixture.Write(f.S("nul"), "reserved name");
        Fixture.Write(f.S(@"w\trail."), "ends with dot");
        Fixture.Write(f.S(@"w\space "), "ends with space");
        Fixture.Write(f.S(longRel), "long path");
        Fixture.Write(f.S("🤖 한글 파일.txt"), "unicode");

        var fix = f.Run("--fix");

        Assert.True(fix.ExitCode == 0, fix.Dump());
        Assert.Equal("reserved name", Fixture.Read(f.D("nul")));
        Assert.Equal("ends with dot", Fixture.Read(f.D(@"w\trail.")));
        Assert.Equal("ends with space", Fixture.Read(f.D(@"w\space ")));
        Assert.Equal("long path", Fixture.Read(f.D(longRel)));
        Assert.Equal("unicode", Fixture.Read(f.D("🤖 한글 파일.txt")));
    }

    [Fact]
    public void Hidden_and_read_only_attributes_are_preserved()
    {
        using var f = new Fixture();
        Fixture.Write(f.S("h.txt"), "x");
        File.SetAttributes(f.S("h.txt"), FileAttributes.Hidden | FileAttributes.ReadOnly);

        var fix = f.Run("--fix");

        Assert.True(fix.ExitCode == 0, fix.Dump());
        var attr = File.GetAttributes(f.D("h.txt"));
        Assert.True(attr.HasFlag(FileAttributes.Hidden) && attr.HasFlag(FileAttributes.ReadOnly), attr.ToString());
    }

    [Fact]
    public void File_versus_folder_is_reported_and_left_alone()
    {
        using var f = new Fixture();
        Fixture.Write(f.S("tm"), "file in source");
        Fixture.Write(f.D(@"tm\inner.txt"), "keep me");

        var fix = f.Run("--fix");

        Assert.Equal(1, fix.ExitCode);
        Assert.Equal(("TypeMismatch", "Manual"), (fix.Row("tm").Type, fix.Row("tm").Status));
        Assert.Equal("keep me", Fixture.Read(f.D(@"tm\inner.txt")));
    }

    [Fact]
    public void Leftover_temp_file_from_an_interrupted_run_is_cleaned()
    {
        using var f = new Fixture();
        f.Both("a.txt");
        f.OnlyDst("old.bin" + U.TmpSuffix, "half written");

        Assert.True(Fixture.Exists(f.D("old.bin" + U.TmpSuffix)));
        var fix = f.Run("--fix");

        Assert.True(fix.ExitCode == 0, fix.Dump());
        Assert.Equal("Cleaned", fix.Row("old.bin" + U.TmpSuffix).Status);
        Assert.False(Fixture.Exists(f.D("old.bin" + U.TmpSuffix)));
    }

    [Fact]
    public void Locked_file_fails_with_a_cause_then_succeeds_after_unlock()
    {
        using var f = new Fixture();
        Fixture.Write(f.S("locked.bin"), Fixture.Bytes(4096));

        using (new FileStream(Fixture.X(f.S("locked.bin")), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var fix = f.Run("--fix");
            Assert.Equal(1, fix.ExitCode);
            var row = fix.Row("locked.bin");
            Assert.Equal("Unresolved", row.Status);
            Assert.Contains("[error 32]", row.Cause);     // 공유 위반
            Assert.Contains("PID", row.Detail);           // 파일을 잡고 있는 프로그램까지 알려 준다
            Assert.False(Fixture.Exists(f.D("locked.bin")));
        }

        var retry = f.Run("--fix");
        Assert.True(retry.ExitCode == 0, retry.Dump());
        Assert.True(Fixture.Exists(f.D("locked.bin")));
    }

    [Fact]
    public void File_open_for_writing_by_another_program_is_still_copied()
    {
        using var f = new Fixture();
        Fixture.Write(f.S("app.log"), "line 1\n");

        using (new FileStream(Fixture.X(f.S("app.log")), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            var fix = f.Run("--fix");
            Assert.True(fix.ExitCode == 0, fix.Dump());
            Assert.Equal("Fixed", fix.Row("app.log").Status);
        }
        Assert.Equal("line 1\n", Fixture.Read(f.D("app.log")));
    }

    [Fact]
    public void Unreadable_file_is_reported_as_access_denied()
    {
        using var f = new Fixture();
        Fixture.Write(f.S("secret.txt"), "x");
        Fixture.Shell("icacls.exe", $"\"{f.S("secret.txt")}\" /deny *S-1-1-0:(R)");
        try
        {
            var fix = f.Run("--fix");
            Assert.Equal(1, fix.ExitCode);
            Assert.Equal("Unresolved", fix.Row("secret.txt").Status);
            Assert.Contains("[error 5]", fix.Row("secret.txt").Cause);
        }
        finally { Fixture.Shell("icacls.exe", $"\"{f.S("secret.txt")}\" /remove:d *S-1-1-0"); }
    }

    [Fact]
    public void Excluded_names_and_paths_are_ignored_on_both_sides()
    {
        using var f = new Fixture();
        f.Both("keep.txt");
        f.OnlySrc(@"node_modules\pkg\index.js");
        f.OnlySrc(@"proj\node_modules\x.js");
        f.OnlySrc("a.tmp");
        f.OnlySrc(@"build\cache\c.bin");
        f.OnlySrc(@"build\out\o.bin", "wanted");
        f.OnlyDst(@"node_modules\other\y.js");
        string[] exclude = ["--exclude", "node_modules", "--exclude", "*.tmp", "--exclude", @"build\cache"];

        var check = f.Run(exclude);
        Assert.Equal(1, check.ExitCode);
        Assert.Equal(new[] { "build", @"build\out", @"build\out\o.bin", "proj" }, check.Rows.Select(r => r.Rel).OrderBy(r => r, StringComparer.Ordinal));

        var fix = f.Run([.. exclude, "--fix"]);
        Assert.True(fix.ExitCode == 0, fix.Dump());
        Assert.Equal("wanted", Fixture.Read(f.D(@"build\out\o.bin")));
        Assert.False(Fixture.Exists(f.D(@"node_modules\pkg")));
        Assert.False(Fixture.Exists(f.D("a.tmp")));
        Assert.False(Fixture.Exists(f.D(@"build\cache")));
        Assert.True(Fixture.Exists(f.D(@"node_modules\other\y.js")));
    }

    [Fact]
    public void Exclude_given_as_a_full_path_inside_a_root_applies_to_that_one_item_and_others_are_pointed_out()
    {
        using var f = new Fixture();
        f.Both("keep.txt");
        f.OnlySrc(@"old\a.txt");             // 대상 쪽 전체 경로로 제외한다
        f.OnlySrc(@"sub\old\b.txt", "deep");   // 이름은 같아도 맨 위가 아니므로 제외되지 않는다

        var check = f.Run("--exclude", f.D("old"), "--exclude", f.Outside + @"\thing");

        Assert.Equal(1, check.ExitCode);
        Assert.Equal(new[] { "sub", @"sub\old", @"sub\old\b.txt" }, check.Rows.Select(r => r.Rel).OrderBy(r => r, StringComparer.Ordinal));
        Assert.Contains("excludes 'old' on both sides", check.Output);
        Assert.Contains("[!]", check.Output);          // 폴더 밖의 경로는 적용되지 않는다고 알려 준다
        Assert.Contains("excludes nothing", check.Output);
    }

    [Fact]
    public void Drive_root_can_be_the_source()
    {
        char? letter = "ZYXWVUTSRQPONM".Cast<char?>().FirstOrDefault(c => !Directory.Exists(c + @":\"));
        if (letter == null) return;   // 남는 드라이브 문자가 없으면 건너뜀

        using var f = new Fixture();
        f.Both("a.txt");
        f.OnlySrc(@"sub\b.txt", "b");
        Fixture.Shell("subst.exe", $"{letter}: \"{f.Src}\"");
        try
        {
            var fix = f.RunOn(letter + @":\", f.Dst, "--fix");
            Assert.True(fix.ExitCode == 0, fix.Dump());
            Assert.Equal("b", Fixture.Read(f.D(@"sub\b.txt")));
        }
        finally { Fixture.Shell("subst.exe", $"{letter}: /D"); }
    }

    [Fact]
    public void Messages_follow_the_chosen_language_but_the_code_columns_do_not()
    {
        using var f = new Fixture();
        f.OnlySrc("a.txt");

        var en = f.Run();                    // 테스트는 COPYFIX_LANG=en 으로 실행된다
        Assert.StartsWith("Status,Type,", en.Header);
        Assert.DoesNotMatch("[가-힣]", en.Row("a.txt").Cause);

        var ko = f.Run("--lang", "ko");      // --lang 이 환경 변수보다 우선한다
        Assert.StartsWith("상태,종류,", ko.Header);
        Assert.Matches("[가-힣]", ko.Row("a.txt").Cause);

        Assert.Equal((en.Row("a.txt").Status, en.Row("a.txt").Type), (ko.Row("a.txt").Status, ko.Row("a.txt").Type));
        Assert.Equal(2, Fixture.ExecCli([f.Src, f.Dst, "--lang", "xx"]).Code);
    }

    [Fact]
    public void Wrong_arguments_exit_with_code_2()
    {
        using var f = new Fixture();
        Assert.Equal(2, Fixture.ExecCli([f.Src, f.Root + @"\does-not-exist"]).Code);   // 대상 폴더 없음
        Assert.Equal(2, Fixture.ExecCli([f.Root, f.Dst]).Code);                         // 한쪽이 다른 쪽 안에 있음
        Assert.Equal(2, Fixture.ExecCli([f.Src, f.Dst, "--bogus"]).Code);
        Assert.Equal(0, Fixture.ExecCli(["--help"]).Code);
    }

    [Fact]
    public void Report_goes_to_the_current_folder_unless_no_report()
    {
        using var f = new Fixture();
        f.OnlySrc("a.txt");

        Assert.Equal(1, Fixture.ExecCli([f.Src, f.Dst, "--no-report"], workDir: f.Root).Code);
        Assert.Empty(Directory.GetFiles(f.Root, "*.csv"));

        Assert.Equal(1, Fixture.ExecCli([f.Src, f.Dst], workDir: f.Root).Code);
        Assert.Single(Directory.GetFiles(f.Root, "copyfix-report-*.csv"));
    }
}
