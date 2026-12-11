namespace CopyFix.Tests;

/// <summary>정션·심볼릭 링크 처리. 핵심 원칙: 링크를 따라가지 않고 링크 자체를 옮기며, 링크 너머로는 쓰지 않는다.</summary>
public class LinkTests
{
    static void AssertPointsTo(string expectedTarget, string link)
    {
        Assert.True(Fixture.IsLink(link), link + " 는 링크여야 한다");
        Assert.Equal(expectedTarget, Fixture.LinkTarget(link), ignoreCase: true);
    }

    [Fact]
    public void Junction_into_the_source_tree_is_recreated_pointing_into_the_destination_tree()
    {
        using var f = new Fixture();
        f.Both(@"pkg\real\index.js", "module");
        Fixture.Junction(f.S(@"app\node_modules\real"), f.S(@"pkg\real"));

        var check = f.Run();
        Assert.Equal("MissingLink", check.Row(@"app\node_modules\real").Type);

        var fix = f.Run("--fix");
        Assert.True(fix.ExitCode == 0, fix.Dump());
        AssertPointsTo(f.D(@"pkg\real"), f.D(@"app\node_modules\real"));
        Assert.Equal("module", Fixture.Read(f.D(@"app\node_modules\real\index.js")));
    }

    [Fact]
    public void Junction_to_outside_and_broken_junction_are_recreated_as_they_are()
    {
        using var f = new Fixture();
        Fixture.Write(f.Outside + @"\shared\o.txt", "outside");
        Fixture.Junction(f.S("ext"), f.Outside + @"\shared");
        Fixture.Junction(f.S("broken"), f.S("gone"));

        var fix = f.Run("--fix");

        Assert.True(fix.ExitCode == 0, fix.Dump());
        AssertPointsTo(f.Outside + @"\shared", f.D("ext"));     // 원본 밖을 가리키면 같은 곳을 그대로 가리킨다
        AssertPointsTo(f.D("gone"), f.D("broken"));              // 깨진 링크도 구조 그대로 옮긴다
    }

    [Fact]
    public void Symbolic_links_are_recreated()
    {
        using var f = new Fixture();
        f.Both(@"a\file1.txt", "hello");
        if (!Fixture.TrySymlink(f.S("rel_dir"), "a", isDir: true)) return;   // 심볼릭 링크를 만들 권한이 없는 환경
        Fixture.TrySymlink(f.S("rel_file.txt"), @"a\file1.txt", isDir: false);
        Fixture.TrySymlink(f.S("abs_file.txt"), f.S(@"a\file1.txt"), isDir: false);

        var fix = f.Run("--fix");

        Assert.True(fix.ExitCode == 0, fix.Dump());
        AssertPointsTo("a", f.D("rel_dir"));                              // 상대 경로는 그대로
        AssertPointsTo(@"a\file1.txt", f.D("rel_file.txt"));
        AssertPointsTo(f.D(@"a\file1.txt"), f.D("abs_file.txt"));         // 절대 경로는 대상 쪽으로
        Assert.Equal("hello", Fixture.Read(f.D("abs_file.txt")));
    }

    [Fact]
    public void Destination_link_that_points_back_at_the_source_is_retargeted()
    {
        using var f = new Fixture();
        f.Both(@"a\x.txt");
        Fixture.Junction(f.S("link"), f.S("a"));
        Fixture.Junction(f.D("link"), f.S("a"));   // 복사본의 링크가 원본 쪽을 가리킴

        Assert.Equal("LinkMismatch", f.Run().Row("link").Type);

        var fix = f.Run("--fix");
        Assert.True(fix.ExitCode == 0, fix.Dump());
        AssertPointsTo(f.D("a"), f.D("link"));
    }

    [Fact]
    public void Empty_folder_standing_in_for_a_link_is_replaced_by_the_link()
    {
        using var f = new Fixture();
        f.Both(@"a\x.txt");
        Fixture.Junction(f.S("link"), f.S("a"));
        Fixture.Mkdir(f.D("link"));
        Fixture.Junction(f.S("ro"), f.S("a"));
        Fixture.Mkdir(f.D("ro"));
        File.SetAttributes(f.D("ro"), FileAttributes.Directory | FileAttributes.ReadOnly);

        Assert.Equal(("LinkPlaceholder", "Todo"), (f.Run().Row("link").Type, f.Run().Row("link").Status));

        var fix = f.Run("--fix");
        Assert.True(fix.ExitCode == 0, fix.Dump());
        AssertPointsTo(f.D("a"), f.D("link"));
        AssertPointsTo(f.D("a"), f.D("ro"));
    }

    [Fact]
    public void Copy_standing_in_for_a_link_is_left_alone_by_default()
    {
        using var f = new Fixture();
        f.Both(@"a\x.txt", "x");
        Fixture.Junction(f.S("link"), f.S("a"));
        Fixture.Write(f.D(@"link\x.txt"), "x");

        var fix = f.Run("--fix");

        Assert.Equal(1, fix.ExitCode);
        Assert.Equal(("LinkExpanded", "Manual"), (fix.Row("link").Type, fix.Row("link").Status));
        Assert.False(Fixture.IsLink(f.D("link")));
        Assert.Equal("x", Fixture.Read(f.D(@"link\x.txt")));
    }

    [Fact]
    public void Relink_replaces_a_copy_only_when_everything_in_it_exists_at_the_link_target()
    {
        using var f = new Fixture();
        f.Both(@"a\x.txt", "x");
        f.Both(@"a\sub\y.txt", "y");
        f.OnlySrc(@"b\z.txt", "z");                       // 대상에는 b 가 아직 없다(복구 중에 채워짐)

        Fixture.Junction(f.S("same"), f.S("a"));          // 사본이 링크 대상과 완전히 같음 → 교체
        Fixture.Write(f.D(@"same\x.txt"), "x");
        Fixture.Write(f.D(@"same\sub\y.txt"), "y");

        Fixture.Junction(f.S("viaB"), f.S("b"));          // 링크 대상이 복구 중에 채워지는 경우 → 교체
        Fixture.Write(f.D(@"viaB\z.txt"), "z");

        Fixture.Junction(f.S("extra"), f.S("a"));         // 사본에만 있는 파일이 있음 → 그대로
        Fixture.Write(f.D(@"extra\x.txt"), "x");
        Fixture.Write(f.D(@"extra\only-here.txt"), "unique");

        Fixture.Junction(f.S("diff"), f.S("a"));          // 내용이 다름 → 그대로
        Fixture.Write(f.D(@"diff\x.txt"), "DIFFERENT");

        var fix = f.Run("--fix", "--relink");

        Assert.Equal(1, fix.ExitCode);
        Assert.Equal("Fixed", fix.Row("same").Status);
        AssertPointsTo(f.D("a"), f.D("same"));
        Assert.Equal("y", Fixture.Read(f.D(@"same\sub\y.txt")));
        Assert.Equal("y", Fixture.Read(f.D(@"a\sub\y.txt")));           // 링크 대상의 내용은 그대로 있어야 한다

        Assert.Equal("Fixed", fix.Row("viaB").Status);
        AssertPointsTo(f.D("b"), f.D("viaB"));
        Assert.Equal("z", Fixture.Read(f.D(@"viaB\z.txt")));

        Assert.Equal(("LinkRelink", "Unresolved"), (fix.Row("extra").Type, fix.Row("extra").Status));
        Assert.False(Fixture.IsLink(f.D("extra")));
        Assert.Equal("unique", Fixture.Read(f.D(@"extra\only-here.txt")));
        Assert.Equal("x", Fixture.Read(f.D(@"extra\x.txt")));           // 조건이 안 맞으면 아무것도 지우지 않는다

        Assert.Equal("Unresolved", fix.Row("diff").Status);
        Assert.Equal("DIFFERENT", Fixture.Read(f.D(@"diff\x.txt")));
    }

    [Fact]
    public void Relink_also_handles_a_file_copied_in_place_of_a_file_link()
    {
        using var f = new Fixture();
        f.Both(@"a\file1.txt", "hello");
        if (!Fixture.TrySymlink(f.S("same.txt"), @"a\file1.txt", isDir: false)) return;   // 심볼릭 링크를 만들 권한이 없는 환경
        Fixture.TrySymlink(f.S("diff.txt"), @"a\file1.txt", isDir: false);
        Fixture.Write(f.D("same.txt"), "hello");
        Fixture.Write(f.D("diff.txt"), "edited copy");

        var fix = f.Run("--fix", "--relink");

        Assert.Equal(1, fix.ExitCode);
        AssertPointsTo(@"a\file1.txt", f.D("same.txt"));
        Assert.Equal("hello", Fixture.Read(f.D("same.txt")));
        Assert.False(Fixture.IsLink(f.D("diff.txt")));
        Assert.Equal("edited copy", Fixture.Read(f.D("diff.txt")));
    }

    [Fact]
    public void Report_cells_that_excel_would_run_as_formulas_are_neutralised()
    {
        using var f = new Fixture();
        f.OnlySrc("=cmd.txt");

        var check = f.Run();

        Assert.Equal("MissingFile", check.Row("'=cmd.txt").Type);
    }

    [Fact]
    public void Nothing_is_written_through_a_link_in_the_destination()
    {
        using var f = new Fixture();
        Fixture.Write(f.S(@"real\inside.txt"), "must stay out of the linked folder");
        Fixture.Junction(f.D("real"), f.Outside);   // 원본은 실제 폴더인데 복사본에는 바깥을 가리키는 링크가 있음

        var fix = f.Run("--fix");

        Assert.Equal(1, fix.ExitCode);
        Assert.Equal(("TypeMismatch", "Manual"), (fix.Row("real").Type, fix.Row("real").Status));
        Assert.Empty(Directory.GetFileSystemEntries(f.Outside));
    }

    [Fact]
    public void Wsl_style_link_is_copied_without_being_followed()
    {
        using var f = new Fixture();
        Fixture.WslSymlink(f.S("lx"), "../some/linux/target");

        var fix = f.Run("--fix");

        Assert.True(fix.ExitCode == 0, fix.Dump());
        Assert.Equal(0xA000001Du, Fixture.ReparseTag(f.D("lx")));
    }

    [Fact]
    public void Names_that_differ_only_by_case_are_both_copied()
    {
        using var f = new Fixture();
        if (!Fixture.TryCaseSensitive(f.S("case"))) return;   // WSL 기능이 꺼진 PC
        Fixture.Write(f.S(@"case\Makefile"), "upper");
        Fixture.Write(f.S(@"case\makefile"), "lower");
        Fixture.Write(f.D(@"case\Makefile"), "upper");        // 대상 폴더는 대소문자를 구분하지 않고, 하나만 복사된 상태

        var fix = f.Run("--fix");

        Assert.True(fix.ExitCode == 0, fix.Dump());
        Assert.Equal(new[] { "Makefile", "makefile" }, Directory.GetFiles(f.D("case")).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal));
        Assert.Equal("upper", Fixture.Read(f.D(@"case\Makefile")));
        Assert.Equal("lower", Fixture.Read(f.D(@"case\makefile")));
    }

    [Fact]
    public void Pnpm_style_tree_ends_up_identical()
    {
        using var f = new Fixture();
        string pnpm = @"proj\node_modules\.pnpm";
        f.Both(pnpm + @"\ajv@8\node_modules\ajv\index.js", "1");
        f.Both(pnpm + @"\other@1\node_modules\other\index.js", "2");
        Fixture.Junction(f.S(pnpm + @"\other@1\node_modules\ajv"), f.S(pnpm + @"\ajv@8\node_modules\ajv"));
        Fixture.Junction(f.S(@"proj\node_modules\ajv"), f.S(pnpm + @"\ajv@8\node_modules\ajv"));
        Fixture.Mkdir(f.D(pnpm + @"\other@1\node_modules\ajv"));   // 복사 도구가 링크 자리에 남긴 빈 폴더

        var fix = f.Run("--fix");
        Assert.True(fix.ExitCode == 0, fix.Dump());
        AssertPointsTo(f.D(pnpm + @"\ajv@8\node_modules\ajv"), f.D(pnpm + @"\other@1\node_modules\ajv"));
        AssertPointsTo(f.D(pnpm + @"\ajv@8\node_modules\ajv"), f.D(@"proj\node_modules\ajv"));

        var again = f.Run();
        Assert.True(again.ExitCode == 0 && again.Rows.Count == 0, again.Dump());
    }
}
