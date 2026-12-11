using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace CopyFix;

/// <summary>
/// 작업 스레드가 "방금 진행했다"는 신호와 "지금 붙잡고 있는 항목"을 남기는 곳.
/// 한동안 신호가 없으면 저장 장치가 응답하지 않는 것일 수 있으므로, 화면 쪽에서 이것을 보고 알려 준다(StallWatch).
/// </summary>
internal sealed class Pulse
{
    long _last = Environment.TickCount64;
    readonly ConcurrentDictionary<int, (string Rel, long Since)> _held = new();   // 스레드별로 지금 처리 중인 항목

    public void Beat() => Volatile.Write(ref _last, Environment.TickCount64);

    /// <summary>이 스레드가 이제부터 rel 항목을 처리한다.</summary>
    public void Enter(string rel)
    {
        long now = Environment.TickCount64;
        _held[Environment.CurrentManagedThreadId] = (rel, now);
        Volatile.Write(ref _last, now);
    }

    public void Leave()
    {
        _held.TryRemove(Environment.CurrentManagedThreadId, out _);
        Beat();
    }

    /// <summary>마지막 진행 신호 뒤로 흐른 시간(밀리초).</summary>
    public long QuietMs => Environment.TickCount64 - Volatile.Read(ref _last);

    /// <summary>가장 오래 붙잡혀 있는 항목(없으면 null).</summary>
    public string? Oldest
    {
        get
        {
            string? rel = null;
            long since = long.MaxValue;
            foreach (var (r, s) in _held.Values)
                if (s < since) { since = s; rel = r; }
            return rel;
        }
    }
}

internal enum StallKind
{
    Checking,       // 진행이 멈춤 - 드라이브가 응답하는지 물어보는 중
    DriveSilent,    // 드라이브가 물음에 답하지 않음(장치·케이블·드라이버 문제)
    DrivesAnswer,   // 드라이브는 답함(느린 장치의 밀린 쓰기, 백신 검사, 다른 프로그램의 잠금 등)
    Unknown,        // 물어볼 수 없는 종류(네트워크 경로 등)
}

/// <summary>작업이 한동안 진행되지 않는 상황. Drive: 응답하지 않는 드라이브(DriveSilent 일 때만), Item: 가장 오래 붙잡혀 있는 항목.</summary>
internal readonly record struct Stall(StallKind Kind, TimeSpan Quiet, string? Drive, string? Item);

/// <summary>
/// 진행이 멈췄는지 지켜본다. 멈췄으면 원본/대상 드라이브에 "응답하는가"를 물어 어느 쪽 문제인지 가린다.
/// 여기서는 알리기만 한다. 작업을 끊지 않으므로, 장치가 다시 응답하면 작업은 그대로 이어진다.
/// </summary>
internal sealed class StallWatch(Pulse pulse, string srcShow, string dstShow)
{
    /// <summary>이만큼 아무 진행이 없으면 멈춘 것으로 본다.</summary>
    public int StallAfterMs = 15_000;
    /// <summary>드라이브에 물어본 뒤 이만큼 답이 없으면 "응답 없음"으로 본다.</summary>
    public int ProbeTimeoutMs = 8_000;
    /// <summary>드라이브가 답한 경우, 계속 멈춰 있으면 이 간격으로 다시 물어본다.</summary>
    public int ProbeAgainMs = 30_000;

    readonly object _gate = new();
    List<DriveProbe>? _probes, _next;
    long _probedAt;

    /// <summary>화면 갱신 때마다 부른다. 멈추지 않았으면 null.</summary>
    public Stall? Check(bool working)
    {
        lock (_gate)
        {
            long quiet = pulse.QuietMs;
            if (!working || quiet < StallAfterMs) { _probes = _next = null; return null; }

            long now = Environment.TickCount64;
            if (_probes == null) { _probes = Ask(); _probedAt = now; }
            else if (_next == null && now - _probedAt >= ProbeAgainMs && _probes.All(p => p.Answered)) { _next = Ask(); _probedAt = now; }
            // 다시 물어본 결과는 답이 다 왔거나 시간 안에 답이 없는 것이 드러난 뒤에 반영한다(그 사이 문구가 깜박이지 않게).
            if (_next != null && (_next.All(p => p.Answered) || _next.Any(p => p.Alive(ProbeTimeoutMs) == false))) { _probes = _next; _next = null; }

            var silent = _probes.Where(p => p.Alive(ProbeTimeoutMs) == false).Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            StallKind kind = silent.Count > 0 ? StallKind.DriveSilent
                : _probes.All(p => p.Alive(ProbeTimeoutMs) == true) ? StallKind.DrivesAnswer
                : _probes.Any(p => !p.Answered) ? StallKind.Checking
                : StallKind.Unknown;
            return new Stall(kind, TimeSpan.FromMilliseconds(quiet), silent.Count > 0 ? string.Join(", ", silent) : null, pulse.Oldest);
        }
    }

    List<DriveProbe> Ask() => [new DriveProbe(srcShow), new DriveProbe(dstShow)];
}

internal sealed class Analysis
{
    public required List<Issue> Issues;
    public required Scanner Scan;
    public long CopyEnd;
    public TimeSpan Elapsed;
}

internal enum RowStatus { Todo, Manual, Info, Fixed, Cleaned, Unresolved, UnresolvedNew }

/// <summary>보고서/목록의 한 줄: 최종 상태 + 항목.</summary>
internal readonly record struct Row(RowStatus Status, Issue It)
{
    public string StatusText => Text(Status);

    public static string Text(RowStatus status) => status switch
    {
        RowStatus.Todo => L.T("복구 필요", "To fix"),
        RowStatus.Manual => L.T("확인 필요", "Needs review"),
        RowStatus.Info => L.T("참고", "Info"),
        RowStatus.Fixed => L.T("복구됨", "Fixed"),
        RowStatus.Cleaned => L.T("정리됨", "Cleaned"),
        RowStatus.Unresolved => L.T("미해결", "Unresolved"),
        _ => L.T("미해결(새로 발견)", "Unresolved (new)"),
    };
}

internal readonly record struct TypeCount(IssueType Type, int Count, long Bytes);
internal readonly record struct CauseCount(string Cause, IssueType Type, int Count, List<Issue> Examples);

/// <summary>검사 → 복구 → 재검증 흐름. 명령줄 프로그램과 창(GUI) 프로그램이 함께 쓴다.</summary>
internal sealed class Engine
{
    public readonly Options O;
    public readonly Roots R;
    public readonly VolumeInfo Vol;

    volatile bool _cancel, _working;
    volatile Func<string> _status = static () => "";
    volatile Func<double?> _fraction = static () => null;
    readonly Pulse _pulse = new();
    readonly StallWatch _watch;

    /// <summary>제외 패턴 중 고쳐서 적용했거나 적용하지 못한 것에 대한 안내.</summary>
    public IReadOnlyList<ExcludeNote> ExcludeNotes => O.Excluder.Notes;

    public Engine(Options o)
    {
        O = o;
        try { R = new Roots(o.Src, o.Dst); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new UsageException(L.T("폴더 경로 형식이 올바르지 않습니다: ", "The folder path is not valid: ") + ex.Message);
        }
        if (!Directory.Exists(R.S(""))) throw new UsageException(L.T("원본 폴더가 없습니다: ", "The source folder does not exist: ") + R.ShowS(""));
        if (!Directory.Exists(R.D("")))
            throw new UsageException(L.T("대상 폴더가 없습니다: ", "The destination folder does not exist: ") + R.ShowD("") + "\n"
                + L.T("(경로 오타로 엉뚱한 곳에 복사되지 않도록, 대상 폴더는 미리 있어야 합니다)", "(It must already exist, so that a typo cannot send the copy to the wrong place.)"));
        if (R.Overlaps) throw new UsageException(L.T("원본과 대상이 같거나 한쪽이 다른 쪽 안에 있습니다.", "The source and the destination are the same folder, or one is inside the other."));
        Vol = Native.GetVolume(R.ShowD(""));
        o.Excluder = new Excluder(o.Excludes, R);   // 폴더를 알았으니 전체 경로로 적은 제외 패턴도 해석할 수 있다
        _watch = new StallWatch(_pulse, R.ShowS(""), R.ShowD(""));
    }

    /// <summary>
    /// 엔진을 만드는 일(폴더가 있는지 확인, 대상 디스크 정보 읽기)도 드라이브가 응답하지 않으면 돌아오지 않는다.
    /// 그동안의 멈춤을 알리려고, 엔진이 생기기 전에 쓰는 감시. 만들자마자 시간을 재기 시작한다.
    /// </summary>
    public static StallWatch WatchStart(Options o)
    {
        static string Full(string path)
        {
            try { return Path.GetFullPath(path.Trim().Trim('"')); }
            catch { return path; }
        }
        return new StallWatch(new Pulse(), Full(o.Src), Full(o.Dst));
    }

    /// <summary>엔진을 만드는 동안 보일 진행 문구.</summary>
    public static string StartingText => L.T("폴더와 드라이브 확인 중", "Checking the folders and drives");

    public bool Cancelled => _cancel;
    public void Cancel() => _cancel = true;
    public void ClearCancel() => _cancel = false;

    /// <summary>
    /// 작업 중인데 한동안 진행이 없으면 그 상황을 돌려준다(아니면 null). 화면을 갱신할 때마다 부른다.
    /// 알리기만 할 뿐 작업을 끊지 않는다: 장치가 다시 응답하면 작업은 이어지고 이 값도 null 로 돌아간다.
    /// </summary>
    public Stall? CheckStall() => _watch.Check(_working);

    /// <summary>StallWatch 의 기준 시간(테스트에서 줄여 쓴다).</summary>
    public StallWatch Watch => _watch;

    /// <summary>"23초", "1분 5초" / "23 s", "1 min 5 s".</summary>
    public static string Span(TimeSpan t)
    {
        int h = (int)t.TotalHours, m = t.Minutes, s = t.Seconds;
        if (h > 0) return L.T($"{h}시간 {m}분", $"{h} h {m} min");
        if (m > 0) return L.T($"{m}분 {s}초", $"{m} min {s} s");
        return L.T($"{s}초", $"{s} s");
    }

    /// <summary>멈춤 상황을 사람이 읽을 말로(창과 명령줄이 함께 쓴다). itemSeparator: 멈춘 항목 앞에 넣을 구분(창에서는 줄바꿈).</summary>
    public static string StallText(Stall s, string itemSeparator = "  ")
    {
        string quiet = Span(s.Quiet);
        string text = s.Kind switch
        {
            StallKind.DriveSilent => L.T(
                $"{s.Drive} 드라이브가 응답하지 않습니다({quiet}째 진행 없음). 저장 장치와 케이블·전원을 확인하세요. 장치가 다시 응답하면 이어서 진행합니다.",
                $"Drive {s.Drive} is not responding (no progress for {quiet}). Check the device, its cable and its power. Work continues when it responds again."),
            StallKind.DrivesAnswer => L.T(
                $"{quiet}째 진행이 없습니다. 드라이브는 응답하고 있으니, 느린 장치가 밀린 쓰기를 처리 중이거나 백신 등 다른 프로그램이 파일을 붙잡고 있을 수 있습니다.",
                $"No progress for {quiet}. The drives do respond, so a slow device may be working through queued writes, or another program (such as antivirus) may be holding a file."),
            StallKind.Checking => L.T(
                $"{quiet}째 진행이 없습니다. 드라이브가 응답하는지 확인하는 중...",
                $"No progress for {quiet}. Checking whether the drives respond..."),
            _ => L.T(
                $"{quiet}째 진행이 없습니다. 저장 장치나 네트워크가 응답하지 않는 것일 수 있습니다.",
                $"No progress for {quiet}. The storage device or the network may not be responding."),
        };
        return s.Item is { Length: > 0 } ? text + itemSeparator + L.T("멈춘 항목: ", "Stuck on: ") + Shorten(s.Item, 90) : text;
    }

    /// <summary>진행 상황 한 줄(다른 스레드에서 주기적으로 읽어 표시).</summary>
    public string Status => _status();

    /// <summary>진행률 0~1. 전체 양을 모르는 단계(폴더 탐색)는 null.</summary>
    public double? Fraction => _fraction();

    /// <param name="finalCheck">복구 뒤의 재검증이면 true(진행 문구만 달라진다).</param>
    public Analysis Analyze(bool content, bool finalCheck, long knownCopyEnd)
    {
        var sw = Stopwatch.StartNew();
        var sc = new Scanner(R, O, content, () => _cancel, _pulse);
        string activity = finalCheck ? L.T("최종 검증 중", "Verifying") : L.T("비교 중", "Comparing");
        _fraction = static () => null;
        _status = () => L.T(
            $"{activity}  폴더 {U.N(sc.SrcDirs)}  파일 {U.N(sc.SrcFiles)}  차이 {U.N(sc.IssueCount)}",
            $"{activity}  folders {U.N(sc.SrcDirs)}  files {U.N(sc.SrcFiles)}  differences {U.N(sc.IssueCount)}");
        _pulse.Beat();
        _working = true;
        try
        {
            sc.Run();

            if (!sc.ContentChecks.IsEmpty && !_cancel)
            {
                int n = sc.ContentChecks.Count;
                _status = () => L.T("내용 비교 중", "Comparing content") + $"  {U.N(sc.CheckDone)}/{U.N(n)}  {U.Bytes(sc.CheckBytes)}/{U.Bytes(sc.CheckTotalBytes)}";
                _fraction = () => sc.CheckTotalBytes > 0 ? (double)sc.CheckBytes / sc.CheckTotalBytes : (double)sc.CheckDone / n;
                sc.RunContentChecks();
            }

            _fraction = static () => null;
            _status = static () => L.T("원인 분석 중", "Working out the causes");
            _working = false;   // 목록 정렬은 디스크를 쓰지 않는 계산이다: 오래 걸려도 "멈춤"으로 보지 않는다
            var list = sc.Issues.ToList();
            list.Sort((a, b) =>
            {
                int c = string.Compare(a.Rel, b.Rel, StringComparison.OrdinalIgnoreCase);
                return c != 0 ? c : string.CompareOrdinal(a.Rel, b.Rel);
            });
            _pulse.Beat();
            _working = true;
            long copyEnd = knownCopyEnd != 0 ? knownCopyEnd : sc.DstMaxCtime;
            if (!_cancel) Diagnose.GuessCauses(list, R, copyEnd, O.CopyThreads, _pulse);
            return new Analysis { Issues = list, Scan = sc, CopyEnd = copyEnd, Elapsed = sw.Elapsed };
        }
        finally
        {
            _working = false;
            _status = static () => "";
        }
    }

    /// <summary>복구 단계에서 할 일이 있는지(자동 복구 대상이 있거나, 이전 실행이 남긴 임시 파일이 있음).</summary>
    public static bool NeedsFix(Analysis a) => a.Issues.Any(i => i.Fixable || i.IsLeftover);

    /// <summary>복구에 필요한 대상 디스크 공간이 있는지. need: 복사할 바이트 수, free: 현재 여유(모르면 -1).</summary>
    public bool HasSpace(Analysis a, out long need, out long free)
    {
        need = a.Issues.Where(i => i.Fixable && i.Kind == Kind.File && i.Type != IssueType.TimeOnly).Sum(i => i.Size);
        // 드라이브가 응답하지 않으면 이 물음도 돌아오지 않는다: 작업 중으로 표시해 두어 멈춤 경고가 뜨게 한다.
        _status = static () => L.T("대상 디스크의 남은 공간 확인 중", "Checking the free space on the destination");
        _pulse.Beat();
        _working = true;
        try { free = Native.GetVolume(R.ShowD("")).FreeBytes; }
        finally
        {
            _working = false;
            _status = static () => "";
        }
        return free < 0 || need + (64L << 20) <= free;
    }

    public Fixer Fix(Analysis a, out TimeSpan elapsed)
    {
        var sw = Stopwatch.StartNew();
        var fixer = new Fixer(R, O, Vol, () => _cancel, _pulse);
        _status = () => L.T(
            $"복구 중  {U.N(fixer.Done)}/{U.N(fixer.Total)}  복사 {U.Bytes(fixer.BytesCopied)}  실패 {U.N(fixer.Failed)}",
            $"Repairing  {U.N(fixer.Done)}/{U.N(fixer.Total)}  copied {U.Bytes(fixer.BytesCopied)}  failed {U.N(fixer.Failed)}");
        // 항목 수와 바이트를 반씩 반영한다(큰 파일 하나를 복사하는 동안에도 막대가 움직이도록).
        _fraction = () =>
        {
            if (fixer.Total <= 0) return null;
            double items = (double)fixer.Done / fixer.Total;
            return fixer.TotalBytes > 0 ? 0.5 * items + 0.5 * Math.Min(1.0, (double)fixer.BytesCopied / fixer.TotalBytes) : items;
        };
        _pulse.Beat();
        _working = true;
        try { fixer.Run(a.Issues); }
        finally
        {
            _working = false;
            _fraction = static () => null;
            _status = static () => "";
        }
        elapsed = sw.Elapsed;
        return fixer;
    }

    // ── 결과 정리 ────────────────────────────────────────────────────────

    public static List<Row> RowsForCheck(Analysis a) =>
        a.Issues.Select(it => new Row(it.Type == IssueType.Extra ? RowStatus.Info : it.Manual ? RowStatus.Manual : RowStatus.Todo, it)).ToList();

    /// <summary>처음 발견한 항목마다 복구·재검증 뒤의 최종 상태를 정한다.</summary>
    public static List<Row> RowsAfterFix(Analysis first, Analysis final)
    {
        var rows = new List<Row>(first.Issues.Count);
        var remain = new Dictionary<string, Issue>(StringComparer.Ordinal);
        foreach (var f in final.Issues) remain.TryAdd(f.Rel, f);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // 최종 검증이 읽지 못한 폴더(예: 도중에 대상 드라이브가 사라짐) 아래의 항목은 확인하지 못한 것이다.
        // 최종 목록에 없다고 해서 "복구됨"으로 치면 안 된다.
        const StringComparison ic = StringComparison.OrdinalIgnoreCase;
        var unread = final.Issues.Where(f => f.Type == IssueType.ScanError).Select(f => f.Rel).ToList();
        bool NotChecked(string rel) => unread.Any(d => d.Length == 0 || rel.StartsWith(d + "\\", ic));

        foreach (var it in first.Issues)
        {
            if (remain.TryGetValue(it.Rel, out var f))
            {
                seen.Add(it.Rel);
                if (f.Type != IssueType.Extra && it.State == FixState.Failed) { f.Cause = it.Cause; f.Detail = it.Detail ?? f.Detail; }
                else if (f.Type != IssueType.Extra && it.State == FixState.Fixed)
                    f.Cause = L.T("복구 직후 다시 달라짐 - 원본이 계속 바뀌는 중(사용 중인 프로그램을 끝낸 뒤 다시 실행)",
                                  "Differs again right after the repair - the source keeps changing (close the program using it and run again)");
                rows.Add(new Row(f.Type == IssueType.Extra ? RowStatus.Info : f.Manual ? RowStatus.Manual : RowStatus.Unresolved, f));
            }
            else if (it.Type != IssueType.Extra && unread.Count > 0 && NotChecked(it.Rel))
            {
                if (it.State != FixState.Failed)   // 복구에 실패한 항목은 그 실패 원인을 그대로 보여 준다
                    it.Cause = L.T("최종 검증에서 확인하지 못함 - 이 항목이 든 폴더를 읽을 수 없었음", "Not confirmed by the final verification - the folder that holds it could not be read");
                rows.Add(new Row(RowStatus.Unresolved, it));
            }
            else
            {
                rows.Add(new Row(it.Type == IssueType.Extra ? RowStatus.Cleaned : RowStatus.Fixed, it));
            }
        }
        foreach (var f in final.Issues)
            if (!seen.Contains(f.Rel)) rows.Add(new Row(f.Type == IssueType.Extra ? RowStatus.Info : f.Manual ? RowStatus.Manual : RowStatus.UnresolvedNew, f));
        return rows;
    }

    public static List<TypeCount> ByType(IEnumerable<Issue> issues) =>
        issues.GroupBy(i => i.Type).OrderBy(g => g.Key)
              .Select(g => new TypeCount(g.Key, g.Count(), g.Where(i => i.Kind == Kind.File).Sum(i => i.Size))).ToList();

    /// <summary>대상에만 있는 항목(참고)을 뺀 차이를 원인별로 묶는다.</summary>
    public static List<CauseCount> ByCause(IEnumerable<Issue> issues, int examples) =>
        issues.Where(i => i.Type != IssueType.Extra).GroupBy(i => i.Cause ?? "?").OrderByDescending(g => g.Count())
              .Select(g => new CauseCount(g.Key, g.First().Type, g.Count(), g.Take(examples).ToList())).ToList();

    public static string HowHandled(IssueType t) =>
        t == IssueType.Extra ? L.T("참고: 삭제하지 않음", "Info: not deleted")
        : U.IsManual(t) ? L.T("확인 필요: 자동으로 건드리지 않음", "Needs review: not changed automatically")
        : L.T("자동 복구", "Fixed automatically");

    /// <summary>성공하면 null, 실패하면 이유.</summary>
    public static string? WriteReport(string path, List<Row> rows, Roots r)
    {
        // 엑셀은 = + - @ 로 시작하는 칸을 수식으로 실행한다. 파일 이름은 남이 만든 것일 수 있으므로
        // (내려받은 압축 파일 등) 그런 칸은 앞에 ' 를 붙여 글자로만 보이게 한다.
        static string Q(string? s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (s[0] is '=' or '+' or '-' or '@') s = "'" + s;
            return "\"" + s.Replace("\"", "\"\"") + "\"";
        }
        try
        {
            using var w = new StreamWriter(path, false, new UTF8Encoding(true), 1 << 16);
            w.WriteLine($"{L.T("원본", "Source")},{Q(r.ShowS(""))}");
            w.WriteLine($"{L.T("대상", "Destination")},{Q(r.ShowD(""))}");
            w.WriteLine();
            // 마지막 두 열(status, type)은 스크립트·자동 테스트용 고정 코드다(언어와 무관). 앞의 열은 사람이 읽기 위한 것.
            w.WriteLine(L.T("상태,종류,상대 경로,크기(바이트),원인,상세", "Status,Type,Relative path,Size (bytes),Cause,Detail") + ",status,type");
            foreach (var row in rows)
            {
                var it = row.It;
                w.WriteLine($"{row.StatusText},{U.Label(it.Type)},{Q(it.Rel)},{(it.Kind == Kind.File ? it.Size.ToString() : "")},{Q(it.Cause)},{Q(it.Detail)},{row.Status},{it.Type}");
            }
            return null;
        }
        catch (Exception ex) { return ex.Message; }
    }

    // ── 글자로 된 요약(명령줄 출력) ──────────────────────────────────────

    /// <summary>"1,234개" / "1,234" - 한국어에서만 단위를 붙인다.</summary>
    static string Count(long n) => L.T(U.N(n) + "개", U.N(n));

    public static string StatsLine(Analysis a)
    {
        var sc = a.Scan;
        return L.T(
            $"원본: 폴더 {U.N(sc.SrcDirs)}개, 파일 {U.N(sc.SrcFiles)}개 ({U.Bytes(sc.SrcBytes)}), 링크 {U.N(sc.SrcLinks)}개",
            $"Source: folders {U.N(sc.SrcDirs)}, files {U.N(sc.SrcFiles)} ({U.Bytes(sc.SrcBytes)}), links {U.N(sc.SrcLinks)}");
    }

    public static string MatchLine(Analysis a) => L.T(
        $"일치: 파일 {U.N(a.Scan.SameFiles)}개, 링크 {U.N(a.Scan.SameLinks)}개",
        $"Matching: files {U.N(a.Scan.SameFiles)}, links {U.N(a.Scan.SameLinks)}");

    public static void WriteStats(TextWriter w, Analysis a)
    {
        w.WriteLine("  " + StatsLine(a));
        w.WriteLine("  " + MatchLine(a));
        if (a.Scan.Excluded > 0)
            w.WriteLine(L.T($"  제외: 원본 쪽 {U.N(a.Scan.Excluded)}개 항목(그 아래 내용 포함)은 비교하지 않음",
                            $"  Excluded (not compared, with everything under them): {U.N(a.Scan.Excluded)} on the source side"));
    }

    public static void WriteAnalysis(TextWriter w, Analysis a)
    {
        w.WriteLine(L.T($"== 비교 결과 ({U.Elapsed(a.Elapsed)}) ==", $"== Comparison ({U.Elapsed(a.Elapsed)}) =="));
        WriteStats(w, a);
        if (a.Issues.Count == 0) return;

        w.WriteLine();
        w.WriteLine(L.T("  차이", "  Differences"));
        int labelWidth = L.Ko ? 34 : 42;
        foreach (var t in ByType(a.Issues))
        {
            string note = U.IsFixable(t.Type) ? "" : "  (" + HowHandled(t.Type) + ")";
            w.WriteLine($"    {Pad(U.Label(t.Type), labelWidth)}{Count(t.Count),11}{(t.Bytes > 0 ? $"  {U.Bytes(t.Bytes),10}" : "")}{note}");
        }

        var causes = ByCause(a.Issues, 2);
        if (causes.Count == 0) return;
        w.WriteLine();
        w.WriteLine(L.T("  원인별 (추정 포함)", "  By cause (some are estimates)"));
        foreach (var c in causes.Take(12))
        {
            w.WriteLine($"    {Count(c.Count),10}  {c.Cause}");
            foreach (var ex in c.Examples) w.WriteLine($"                 {L.T("예)", "e.g.")} {Shorten(ex.Rel, 90)}");
        }

        var top = a.Issues.Where(i => i.Type != IssueType.Extra).GroupBy(i => TopFolder(i.Rel), StringComparer.OrdinalIgnoreCase)
                   .OrderByDescending(g => g.Count()).Take(8).ToList();
        if (top.Count > 1)
        {
            w.WriteLine();
            w.WriteLine(L.T("  차이가 많은 위치", "  Where the differences are"));
            foreach (var g in top) w.WriteLine($"    {Count(g.Count()),10}  {g.Key}");
        }
    }

    public static void WriteFixResult(TextWriter w, Fixer f, TimeSpan elapsed, bool cancelled)
    {
        w.WriteLine(L.T($"== 복구 결과 ({U.Elapsed(elapsed)}) ==", $"== Repair ({U.Elapsed(elapsed)}) =="));
        w.WriteLine("  " + FixSummary(f));
        if (f.Leftovers > 0)
            w.WriteLine(L.T($"  이전 실행의 임시 파일 {U.N(f.Leftovers)}개 정리", $"  Temporary files from an earlier run cleaned up: {U.N(f.Leftovers)}"));
        w.WriteLine("  " + FailedText(f));
        if (cancelled) w.WriteLine(L.T("  (사용자가 중단함 - 남은 항목은 처리하지 않았습니다)", "  (stopped by the user - the remaining items were not processed)"));
    }

    public static string FixSummary(Fixer f) => L.T(
        $"폴더 생성 {U.N(f.DirsCreated)}개 / 파일 복사 {U.N(f.FilesCopied)}개 ({U.Bytes(f.BytesCopied)}) / 링크 생성 {U.N(f.LinksCreated)}개 / 시각 보정 {U.N(f.TimesFixed)}개",
        $"Folders created: {U.N(f.DirsCreated)} / files copied: {U.N(f.FilesCopied)} ({U.Bytes(f.BytesCopied)}) / links created: {U.N(f.LinksCreated)} / times corrected: {U.N(f.TimesFixed)}");

    public static string FailedText(Fixer f) => L.T($"실패 {U.N(f.Failed)}개", $"Failed: {U.N(f.Failed)}");

    public static string AllGoodText => L.T("원본의 모든 폴더/파일/링크가 대상에 정확히 있습니다.", "Every folder, file and link in the source is in the destination, exactly.");

    public static void WriteFinal(TextWriter w, Analysis final)
    {
        var open = final.Issues.Where(i => i.Type != IssueType.Extra).ToList();
        int extra = final.Issues.Count - open.Count;

        w.WriteLine(L.T($"== 최종 검증 ({U.Elapsed(final.Elapsed)}) ==", $"== Final verification ({U.Elapsed(final.Elapsed)}) =="));
        WriteStats(w, final);
        w.WriteLine();
        if (open.Count == 0)
        {
            w.WriteLine(L.T("[완료] ", "[OK] ") + AllGoodText);
            if (extra > 0)
                w.WriteLine(L.T($"       (대상에만 있는 항목 {U.N(extra)}개는 그대로 두었습니다)", $"     (items only in the destination, left alone: {U.N(extra)})"));
            return;
        }
        w.WriteLine(L.T($"[주의] 해결되지 않은 항목 {U.N(open.Count)}개", $"[!] Unresolved items: {U.N(open.Count)}"));
        foreach (var c in ByCause(open, 5).Take(15))
        {
            w.WriteLine($"  {Count(c.Count),8}  [{U.Label(c.Type)}] {c.Cause}");
            foreach (var ex in c.Examples)
                w.WriteLine($"             - {Shorten(ex.Rel, 90)}{(string.IsNullOrEmpty(ex.Detail) ? "" : "  (" + ex.Detail + ")")}");
            if (c.Count > c.Examples.Count)
                w.WriteLine(L.T($"             ... 외 {U.N(c.Count - c.Examples.Count)}개", $"             ... and {U.N(c.Count - c.Examples.Count)} more"));
        }
        if (extra > 0)
            w.WriteLine(L.T($"  (그 밖에 대상에만 있는 항목 {U.N(extra)}개 - 삭제하지 않음)", $"  (plus items only in the destination, not deleted: {U.N(extra)})"));
    }

    static string TopFolder(string rel)
    {
        int i = rel.IndexOf('\\');
        if (i < 0) return L.T("(최상위)", "(top level)");
        int j = rel.IndexOf('\\', i + 1);
        return j < 0 ? rel[..i] : rel[..j];
    }

    public static string Shorten(string s, int max) => s.Length <= max ? s : s[..(max / 2 - 2)] + " ... " + s[^(max / 2 - 3)..];

    static int Width(string s) { int n = 0; foreach (char c in s) n += c >= 0x1100 ? 2 : 1; return n; }

    static string Pad(string s, int width) => s + new string(' ', Math.Max(1, width - Width(s)));
}
