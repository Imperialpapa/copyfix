using System.Diagnostics;
using System.Text;

namespace CopyFix;

/// <summary>명령줄 프로그램(copyfix.exe).</summary>
internal static class Program
{
    static int Main(string[] args)
    {
        // 언어는 맨 먼저 정한다. 옵션 오류 메시지도 고른 언어로 나와야 하기 때문.
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i].Equals("--lang", StringComparison.OrdinalIgnoreCase)) L.TrySet(args[i + 1]);

        try { return Run(args); }
        catch (UsageException ex)
        {
            Console.Error.WriteLine(L.T("오류: ", "Error: ") + ex.Message);
            Console.Error.WriteLine(L.T("사용법: copyfix --help", "Usage: copyfix --help"));
            return 2;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(L.T("예상하지 못한 오류: ", "Unexpected error: ") + ex);
            return 2;
        }
    }

    static void PrintUsage()
    {
        Console.WriteLine(L.T("""
            copyfix 1.0 - 폴더 복사 검증/복구 도구

            사용법:
              copyfix <원본 폴더> <대상 폴더> [옵션]

            기본 동작은 "검사만"입니다. 아무것도 바꾸지 않고 차이와 그 원인을 보고합니다.
            창으로 쓰려면 copyfix-gui.exe 를 실행하세요.

            옵션:
              --fix               차이를 복구합니다. 누락된 폴더/파일 복사, 링크(정션/심볼릭 링크) 재생성,
                                  잘못 복사된 파일 다시 복사. 링크 자리에 빈 폴더만 있으면 링크로 바꿉니다
                                  (내용이 든 폴더는 건드리지 않고 보고). 대상에만 있는 항목은 삭제하지 않습니다
                                  (copyfix가 중단되며 남긴 임시 파일 *.~copyfix 만 예외로 정리).
              --content           크기와 수정 시각이 같은 파일도 내용 전체를 비교합니다(느리지만 가장 확실).
              --exclude <패턴>    비교에서 뺄 이름이나 경로. 여러 번 쓸 수 있고 * 와 ? 를 쓸 수 있습니다.
                                  예: --exclude node_modules --exclude *.tmp --exclude build\cache
                                  제외한 항목은 양쪽 모두에서 없는 것으로 취급합니다(복사도 보고도 안 함).
              --relink            링크 자리에 내용이 든 사본이 있을 때, 그 내용이 링크가 가리킬 곳에 전부 똑같이
                                  있으면 사본을 지우고 링크로 바꿉니다(--fix 와 함께 사용). 하나라도 다르면 그대로 둡니다.
              --overwrite-newer   대상이 원본보다 최신인 파일도 원본으로 덮어씁니다(기본: 건드리지 않고 보고).
              --no-verify         복사한 파일의 복사 후 내용 검증을 생략합니다.
              --threads <N>       동시 작업 수(기본: CPU 코어 수에 맞춤. 탐색 최대 16, 복사 최대 8).
                                  외장 디스크나 네트워크 드라이브가 멈추거나 느려지면 1~2로 낮추세요.
              --report <파일>     상세 보고서(CSV) 경로. 기본: 현재 폴더의 copyfix-report-날짜-시각.csv
              --no-report         보고서 파일을 만들지 않습니다.
              --lang <ko|en>      메시지 언어(기본: Windows 표시 언어를 따름).

            종료 코드: 0 = 원본의 모든 항목이 대상에 정확히 있음, 1 = 차이가 남아 있음, 2 = 실행 오류

            예:
              copyfix D:\dev E:\backup\dev            (검사만)
              copyfix D:\dev E:\backup\dev --fix      (복구 후 다시 검사)
            """, """
            copyfix 1.0 - verify and repair a folder copy

            Usage:
              copyfix <source folder> <destination folder> [options]

            By default it only checks: nothing is changed, and the differences and their causes are reported.
            For a window, run copyfix-gui.exe.

            Options:
              --fix               Repair the differences: copy missing folders and files, recreate links
                                  (junctions and symbolic links), re-copy files that were copied wrong, and
                                  replace an empty folder that stands where a link should be with the link
                                  (a folder with content is reported, not touched). Items that exist only in
                                  the destination are never deleted (except *.~copyfix temporary files left
                                  by an interrupted copyfix run).
              --content           Also compare the full content of files whose size and modified time match
                                  (slow, but the most certain).
              --exclude <pattern> A name or path to leave out. Can be repeated; * and ? are allowed.
                                  e.g. --exclude node_modules --exclude *.tmp --exclude build\cache
                                  Excluded items are treated as absent on both sides (not copied, not reported).
              --relink            When a real copy sits where a link should be, remove the copy and create the
                                  link, but only if everything in the copy also exists, identical, where the
                                  link will point. Use with --fix. If anything differs, nothing is removed.
              --overwrite-newer   Also overwrite files that are newer in the destination (default: report only).
              --no-verify         Skip the content check after each copied file.
              --threads <N>       Number of parallel tasks (default: follows the CPU cores; up to 16 for
                                  scanning, 8 for copying). Lower it to 1 or 2 if an external disk or a
                                  network drive stalls or slows down.
              --report <file>     Path of the detailed report (CSV).
                                  Default: copyfix-report-<date>-<time>.csv in the current folder.
              --no-report         Do not write a report file.
              --lang <ko|en>      Language of the messages (default: follows the Windows display language).

            Exit code: 0 = everything in the source is in the destination, exactly; 1 = differences remain; 2 = error

            Examples:
              copyfix D:\dev E:\backup\dev            (check only)
              copyfix D:\dev E:\backup\dev --fix      (repair, then check again)
            """));
    }

    static int Run(string[] args)
    {
        var o = Options.Parse(args);
        if (o == null) { PrintUsage(); return 0; }

        // 폴더 확인과 대상 디스크 정보 읽기도 드라이브가 응답하지 않으면 돌아오지 않는다: 그동안에도 멈춤을 알린다.
        Engine eng;
        var start = Engine.WatchStart(o);
        using (new Progress(static () => Engine.StartingText, () => start.Check(working: true))) eng = new Engine(o);
        var r = eng.R;
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; eng.Cancel(); };

        string free = eng.Vol.FreeBytes >= 0 ? L.T($", 여유 {U.Bytes(eng.Vol.FreeBytes)}", $", {U.Bytes(eng.Vol.FreeBytes)} free") : "";
        string mode = (o.Fix ? L.T("복구(--fix)", "repair (--fix)") : L.T("검사만 - 아무것도 바꾸지 않음", "check only - nothing is changed"))
            + (o.Content ? L.T(", 내용 전체 비교", ", full content comparison") : "")
            + (o.Relink ? L.T(", 링크 자리 사본 교체", ", replace copies standing in for links") : "");
        Console.WriteLine(L.T("copyfix 1.0 - 폴더 복사 검증/복구", "copyfix 1.0 - verify and repair a folder copy"));
        Console.WriteLine(L.T("  원본: ", "  Source:      ") + r.ShowS(""));
        Console.WriteLine(L.T("  대상: ", "  Destination: ") + r.ShowD("") + $"   ({eng.Vol.Fs}{free})");
        Console.WriteLine(L.T("  모드: ", "  Mode:        ") + mode);
        if (o.Excludes.Count > 0) Console.WriteLine(L.T("  제외: ", "  Excluded:    ") + string.Join(", ", o.Excludes));
        foreach (var note in eng.ExcludeNotes)
            Console.WriteLine((note.Applied ? L.T("        ", "               ") : L.T("  [주의] ", "  [!] ")) + note.Text);
        Console.WriteLine();

        Analysis first;
        using (new Progress(() => eng.Status, eng.CheckStall)) first = eng.Analyze(o.Content, finalCheck: false, 0);
        if (eng.Cancelled) { Console.WriteLine(L.T("중단되었습니다.", "Stopped.")); return 2; }
        Engine.WriteAnalysis(Console.Out, first);

        string? reportPath = o.NoReport ? null : ResolveReportPath(o, r);
        string reportLine = L.T("상세 보고서: ", "Detailed report: ") + reportPath;

        if (!o.Fix)
        {
            Report(reportPath, Engine.RowsForCheck(first), r);
            int open = first.Issues.Count(i => i.Type != IssueType.Extra);
            Console.WriteLine();
            if (open == 0)
            {
                Console.WriteLine(L.T("[완료] ", "[OK] ") + Engine.AllGoodText);
            }
            else
            {
                if (reportPath != null) Console.WriteLine(reportLine);
                if (first.Issues.Any(i => i.Fixable))
                    Console.WriteLine(L.T("복구하려면 같은 명령 끝에 --fix 를 붙여 실행하세요.", "To repair, run the same command with --fix at the end."));
                else if (!o.Relink && first.Issues.Any(i => i.Type == IssueType.LinkExpanded))
                    Console.WriteLine(L.T("링크 자리의 사본을 링크로 바꾸려면 --fix --relink 로 실행하세요(내용이 같을 때만 바꿉니다).",
                                          "To replace the copies that stand in for links, run with --fix --relink (only identical copies are replaced)."));
            }
            return open == 0 ? 0 : 1;
        }

        // ── 복구 ──
        Analysis final = first;
        List<Row> rows;
        if (Engine.NeedsFix(first))
        {
            bool enough;
            long need, freeNow;
            using (new Progress(() => eng.Status, eng.CheckStall)) enough = eng.HasSpace(first, out need, out freeNow);
            if (!enough)
            {
                Console.WriteLine();
                Console.WriteLine(L.T(
                    $"[중단] 대상 디스크 공간이 부족합니다. 필요 {U.Bytes(need)}, 여유 {U.Bytes(freeNow)}. 공간을 확보한 뒤 다시 실행하세요.",
                    $"[Stopped] Not enough space on the destination disk: {U.Bytes(need)} needed, {U.Bytes(freeNow)} free. Free up space and run again."));
                return 1;
            }

            Console.WriteLine();
            Fixer fixer;
            TimeSpan took;
            using (new Progress(() => eng.Status, eng.CheckStall)) fixer = eng.Fix(first, out took);
            Engine.WriteFixResult(Console.Out, fixer, took, eng.Cancelled);
            Console.WriteLine();

            // 복구가 실제로 반영됐는지 처음부터 다시 비교한다.
            eng.ClearCancel();
            using (new Progress(() => eng.Status, eng.CheckStall)) final = eng.Analyze(false, finalCheck: true, first.CopyEnd);
            rows = Engine.RowsAfterFix(first, final);
        }
        else
        {
            rows = Engine.RowsForCheck(first);
        }

        Report(reportPath, rows, r);
        Engine.WriteFinal(Console.Out, final);
        if (reportPath != null)
        {
            Console.WriteLine();
            Console.WriteLine(reportLine);
        }
        return final.Issues.Any(i => i.Type != IssueType.Extra) ? 1 : 0;
    }

    static void Report(string? path, List<Row> rows, Roots r)
    {
        if (path != null && Engine.WriteReport(path, rows, r) is { } error)
            Console.Error.WriteLine(L.T($"보고서를 쓰지 못했습니다({path}): {error}", $"Could not write the report ({path}): {error}"));
    }

    static string ResolveReportPath(Options o, Roots r)
    {
        if (o.ReportPath != null) return Path.GetFullPath(o.ReportPath);
        string dir = Environment.CurrentDirectory;
        // 보고서가 원본/대상 안에 생기면 그 자체가 "차이"가 되므로 임시 폴더로 돌린다.
        bool inside(string root) => (dir + "\\").StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);
        if (inside(r.ShowS("").TrimEnd('\\')) || inside(r.ShowD("").TrimEnd('\\'))) dir = Path.GetTempPath();
        return Path.Combine(dir, $"copyfix-report-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
    }
}

/// <summary>진행 상황을 한 줄로 갱신해 보여 준다(화면이 아니면 가끔씩만 한 줄 출력).</summary>
internal sealed class Progress : IDisposable
{
    readonly Func<string> _text;
    readonly Func<Stall?>? _stall;
    readonly Thread _thread;
    readonly bool _tty = !Console.IsErrorRedirected;
    volatile bool _stop;
    int _lastWidth;
    string? _warned;   // 마지막으로 알린 멈춤 상황(같은 내용을 되풀이해 찍지 않는다)

    /// <param name="stall">주면 진행이 멈췄을 때(저장 장치가 응답하지 않는 경우 등) 한 줄로 알린다.</param>
    public Progress(Func<string> text, Func<Stall?>? stall = null)
    {
        _text = text;
        _stall = stall;
        _thread = new Thread(Loop) { IsBackground = true };
        _thread.Start();
    }

    /// <summary>진행이 멈췄거나 다시 시작됐을 때, 상황이 바뀐 순간에만 한 줄을 남긴다.</summary>
    void WarnIfStalled()
    {
        var stall = _stall?.Invoke();
        if (stall is { Kind: StallKind.Checking }) return;   // 곧 다른 상태로 바뀐다
        string? key = stall is { } s ? $"{s.Kind}|{s.Drive}" : null;
        if (key == _warned) return;
        _warned = key;
        ClearLine();
        Console.Error.WriteLine(stall is { } st
            ? L.T("  [주의] ", "  [!] ") + Engine.StallText(st)
            : L.T("  진행이 다시 시작됐습니다.", "  Progress has resumed."));
    }

    void ClearLine()
    {
        if (!_tty || _lastWidth == 0) return;
        Console.Error.Write("\r" + new string(' ', _lastWidth) + "\r");
        _lastWidth = 0;
    }

    void Loop()
    {
        var sw = Stopwatch.StartNew();
        long lastLine = 0;
        while (!_stop)
        {
            Thread.Sleep(200);
            if (_stop) break;
            WarnIfStalled();
            string s = _text();
            if (s.Length == 0) continue;
            if (_tty) Draw(s + $"  ({U.Elapsed(sw.Elapsed)})");
            else if (sw.ElapsedMilliseconds - lastLine >= 15000)
            {
                lastLine = sw.ElapsedMilliseconds;
                Console.Error.WriteLine("  ... " + s);
            }
        }
    }

    void Draw(string s)
    {
        int max;
        try { max = Math.Max(20, Console.WindowWidth - 1); } catch { max = 79; }
        var sb = new StringBuilder();
        int w = 0;
        foreach (char c in s)
        {
            int cw = c >= 0x1100 ? 2 : 1;
            if (w + cw > max) break;
            sb.Append(c);
            w += cw;
        }
        int pad = Math.Max(0, _lastWidth - w);
        _lastWidth = w;
        Console.Error.Write("\r" + sb + new string(' ', pad) + new string('\b', pad));
    }

    public void Dispose()
    {
        _stop = true;
        _thread.Join();
        ClearLine();
    }
}
