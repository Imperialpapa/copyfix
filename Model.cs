using System.Globalization;

namespace CopyFix;

internal enum Kind : byte { File, Dir, Link }

internal enum IssueType : byte
{
    // --fix 로 자동 복구하는 항목
    MissingDir, MissingFile, MissingLink, SizeMismatch, ContentMismatch, TimeOnly, LinkMismatch,
    LinkPlaceholder,   // 원본은 링크인데 대상에는 그 자리에 "빈 폴더"만 있음 → 빈 폴더를 링크로 바꾼다
    LinkRelink,        // (--relink) 링크 자리에 사본이 있음 → 링크가 가리킬 곳과 내용이 같을 때만 사본을 지우고 링크로 바꾼다
    // 자동으로 건드리지 않고 보고만 하는 항목
    DstNewer, LinkExpanded, TypeMismatch, Unsupported, CompareError, ScanError,
    // 참고용
    Extra,
}

internal enum FixState : byte { None, Fixed, Failed }

/// <summary>폴더 열거에서 얻은 항목 하나. 시각은 UTC tick.</summary>
internal readonly record struct Entry(string Name, FileAttributes Attr, long Size, long Mtime, long Ctime);

internal sealed class Issue(IssueType type, string rel, Kind kind)
{
    public IssueType Type = type;
    public readonly string Rel = rel;
    public readonly Kind Kind = kind;
    public long Size;
    public long DstSize = -1;
    public long SrcMtime, DstMtime, SrcCtime;
    public FileAttributes SrcAttr;
    public bool CaseCollision;
    public bool TimeDiffers;
    public LinkInfo? Link;
    public string? Cause, Detail;
    public FixState State;

    /// <summary>copyfix가 중단되며 대상에 남긴 임시 파일(복구 때 정리한다).</summary>
    public bool IsLeftover => Type == IssueType.Extra && Kind == Kind.File && Rel.EndsWith(U.TmpSuffix, StringComparison.OrdinalIgnoreCase);

    public bool Fixable => U.IsFixable(Type);
    public bool Manual => U.IsManual(Type);
}

internal sealed class UsageException(string message) : Exception(message);

internal sealed class Options
{
    public string Src = "", Dst = "";
    public bool Fix, Content, OverwriteNewer, Relink, NoReport, Verify = true;
    public int Threads = Math.Clamp(Environment.ProcessorCount, 2, 16);
    public int CopyThreads = Math.Clamp(Environment.ProcessorCount, 2, 8);
    public string? ReportPath;
    public readonly List<string> Excludes = [];
    Excluder? _excluder;

    /// <summary>Engine 이 원본/대상 폴더를 알게 된 뒤 다시 만들어 넣는다(전체 경로로 적은 패턴을 해석하기 위해).</summary>
    public Excluder Excluder { get => _excluder ??= new Excluder(Excludes); set => _excluder = value; }

    /// <summary>
    /// 동시 작업 수를 정한다. 0 이하면 자동(CPU 코어 수에 맞춤). 복사는 많아도 8개까지만 동시에 한다.
    /// 외장 디스크나 네트워크 드라이브가 동시 쓰기를 버거워하면 1~2로 낮춘다.
    /// </summary>
    public void SetThreads(int n)
    {
        Threads = n > 0 ? n : Math.Clamp(Environment.ProcessorCount, 2, 16);
        CopyThreads = n > 0 ? Math.Min(n, 8) : Math.Clamp(Environment.ProcessorCount, 2, 8);
    }

    /// <summary>도움말 요청이면 null.</summary>
    public static Options? Parse(string[] args)
    {
        var o = new Options();
        var pos = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            switch (a.ToLowerInvariant())
            {
                case "-h" or "--help" or "/?": return null;
                case "--fix": o.Fix = true; break;
                case "--content": o.Content = true; break;
                case "--overwrite-newer": o.OverwriteNewer = true; break;
                case "--no-verify": o.Verify = false; break;
                case "--relink": o.Relink = true; break;
                case "--lang":
                    // 실제 전환은 Program.Main 이 맨 먼저 한다(오류 메시지도 고른 언어로 나오도록). 여기서는 값만 확인한다.
                    if (++i >= args.Length || !L.TrySet(args[i])) throw new UsageException(L.T("--lang 뒤에는 ko 또는 en 이 필요합니다.", "--lang must be followed by ko or en."));
                    break;
                case "--no-report": o.NoReport = true; break;
                case "--exclude":
                    if (++i >= args.Length || args[i].Trim().Length == 0)
                        throw new UsageException(L.T("--exclude 뒤에는 제외할 이름이나 패턴이 필요합니다. 예: --exclude node_modules", "--exclude needs a name or pattern to exclude, e.g. --exclude node_modules"));
                    o.Excludes.Add(args[i]);
                    break;
                case "--threads":
                    if (++i >= args.Length || !int.TryParse(args[i], out int n) || n < 1 || n > 64)
                        throw new UsageException(L.T("--threads 뒤에는 1~64 사이의 숫자가 필요합니다.", "--threads needs a number from 1 to 64."));
                    o.SetThreads(n);
                    break;
                case "--report":
                    if (++i >= args.Length) throw new UsageException(L.T("--report 뒤에는 파일 경로가 필요합니다.", "--report needs a file path."));
                    o.ReportPath = args[i];
                    break;
                default:
                    if (a.StartsWith("--", StringComparison.Ordinal)) throw new UsageException(L.T("알 수 없는 옵션: ", "Unknown option: ") + a);
                    pos.Add(a);
                    break;
            }
        }
        if (pos.Count == 0) return null;
        if (pos.Count != 2) throw new UsageException(L.T("원본 폴더와 대상 폴더, 두 개의 경로가 필요합니다.", "Two paths are required: the source folder and the destination folder."));
        o.Src = pos[0];
        o.Dst = pos[1];
        return o;
    }
}

/// <summary>
/// 비교에서 뺄 항목. 패턴에 \ 가 없으면 "이름"에, 있으면 "원본 기준 상대 경로"에 맞춰 본다. * 와 ? 를 쓸 수 있다.
/// 예: node_modules, *.tmp, build\cache
/// 제외된 항목은 원본·대상 양쪽에서 없는 것으로 취급한다(비교도, 복사도, 보고도 하지 않음).
/// 전체 경로(E:\dev\x)로 적은 패턴은 원본/대상 폴더 안이면 그 안의 경로로 바꿔 적용하고, 밖이면 적용하지 않고 알려 준다.
/// </summary>
internal sealed class Excluder
{
    static readonly char[] BadChars = ['<', '>', ':', '"', '|'];

    readonly string[] _names, _paths;

    /// <summary>적은 그대로는 쓸 수 없어서 고쳐 적용했거나, 적용하지 못한 패턴에 대한 안내.</summary>
    public readonly List<ExcludeNote> Notes = [];

    /// <param name="roots">원본/대상 폴더. 주면 전체 경로로 적은 패턴을 해석하고, 쓸 수 없는 패턴을 Notes 에 남긴다.</param>
    public Excluder(IEnumerable<string> patterns, Roots? roots = null)
    {
        var names = new List<string>();
        var paths = new List<string>();
        foreach (string raw in patterns)
        {
            string p = raw.Trim().Trim('"').Replace('/', '\\');
            bool fromRoot = false;
            if (roots != null && IsFullPath(p))
            {
                string? rel = roots.RelOf(p);
                if (rel == null)
                {
                    string name = U.NameOf(p.TrimEnd('\\'));
                    string example = name.Length > 0 && name.IndexOfAny(BadChars) < 0 ? L.T($"(예: {name}) ", $"(e.g. {name}) ") : "";
                    Notes.Add(new(false, L.T(
                        $"'{p}': 원본·대상 폴더 밖의 경로라 아무것도 제외하지 않습니다. 이름만 {example}적거나 폴더 안의 경로로 적으세요.",
                        $"'{p}': this path is outside both folders, so it excludes nothing. Use just a name {example}or a path inside the folders.")));
                    continue;
                }
                if (rel.Length == 0)
                {
                    Notes.Add(new(false, L.T($"'{p}': 원본/대상 폴더 자체는 제외할 수 없습니다.", $"'{p}': the source or destination folder itself cannot be excluded.")));
                    continue;
                }
                Notes.Add(new(true, L.T($"'{p}': 원본·대상 양쪽에서 '{rel}' 을(를) 제외합니다.", $"'{p}': excludes '{rel}' on both sides.")));
                p = rel;
                fromRoot = true;   // 이름 하나뿐이어도 "폴더 맨 위의 그 항목"만 가리킨다
            }
            p = p.Trim('\\');
            if (p.Length == 0) continue;
            if (roots != null && p.IndexOfAny(BadChars) >= 0)
            {
                Notes.Add(new(false, L.T(
                    $"'{p}': 파일 이름에 쓸 수 없는 문자(< > : \" |)가 있어 아무것도 제외하지 않습니다.",
                    $"'{p}': it contains characters that file names cannot have (< > : \" |), so it excludes nothing.")));
                continue;
            }
            // 패턴 문법에서 \ 는 이스케이프 문자이므로, 경로 구분자로 쓰려면 겹쳐 써야 한다.
            if (fromRoot || p.Contains('\\')) paths.Add(p.Replace("\\", "\\\\")); else names.Add(p);
        }
        _names = [.. names];
        _paths = [.. paths];
    }

    /// <summary>"E:\x", "E:x", "\\server\share\x" 처럼 드라이브나 서버부터 적은 경로인지.</summary>
    static bool IsFullPath(string p) =>
        p.StartsWith(@"\\", StringComparison.Ordinal) || (p.Length >= 2 && p[1] == ':' && char.IsAsciiLetter(p[0]));

    public bool IsEmpty => _names.Length == 0 && _paths.Length == 0;

    public bool Match(string name, string parentRel)
    {
        foreach (string p in _names)
            if (System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(p, name, ignoreCase: true)) return true;
        if (_paths.Length == 0) return false;
        string rel = parentRel.Length == 0 ? name : parentRel + "\\" + name;
        foreach (string p in _paths)
            if (System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(p, rel, ignoreCase: true)) return true;
        return false;
    }
}

/// <summary>제외 패턴 안내 한 줄. Applied: 고쳐서 적용했으면 true, 적용하지 못했으면 false.</summary>
internal readonly record struct ExcludeNote(bool Applied, string Text);

/// <summary>원본/대상 루트. 내부 Win32 호출은 전부 \\?\ 형식을 써서 긴 경로·예약 이름(nul 등)·끝 공백/마침표를 그대로 다룬다.</summary>
internal sealed class Roots
{
    readonly string _srcExt, _dstExt;   // \\?\ 형식, 끝 구분자 없음
    public readonly string SrcShow, DstShow;   // 표시용, 끝 구분자 없음 (드라이브 루트는 "D:")

    public Roots(string src, string dst)
    {
        (_srcExt, SrcShow) = Normalize(src);
        (_dstExt, DstShow) = Normalize(dst);
    }

    static (string ext, string show) Normalize(string arg)
    {
        if (string.IsNullOrWhiteSpace(arg)) throw new UsageException(L.T("원본 폴더와 대상 폴더를 모두 지정해야 합니다.", "Both the source folder and the destination folder are required."));
        string full = Path.GetFullPath(arg.Trim().Trim('"'));
        string show = full;
        if (show.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) show = @"\\" + show[8..];
        else if (show.StartsWith(@"\\?\", StringComparison.Ordinal)) show = show[4..];
        show = show.TrimEnd('\\', '/');
        return (ToExt(show), show);
    }

    public static string ToExt(string show)
    {
        if (show.StartsWith(@"\\?\", StringComparison.Ordinal)) return show;
        return show.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + show[2..] : @"\\?\" + show;
    }

    static string Join(string root, string rel) =>
        rel.Length == 0 ? (root.EndsWith(':') ? root + "\\" : root) : root + "\\" + rel;

    public string S(string rel) => Join(_srcExt, rel);
    public string D(string rel) => Join(_dstExt, rel);
    public string ShowS(string rel) => Join(SrcShow, rel);
    public string ShowD(string rel) => Join(DstShow, rel);

    public bool Overlaps
    {
        get
        {
            const StringComparison c = StringComparison.OrdinalIgnoreCase;
            return SrcShow.Equals(DstShow, c) || (DstShow + "\\").StartsWith(SrcShow + "\\", c) || (SrcShow + "\\").StartsWith(DstShow + "\\", c);
        }
    }

    /// <summary>원본 또는 대상 폴더 안을 가리키는 전체 경로를 그 안의 상대 경로로 바꾼다. 폴더 자체면 "", 둘 다의 밖이면 null.</summary>
    public string? RelOf(string fullPath)
    {
        const StringComparison c = StringComparison.OrdinalIgnoreCase;
        string p = fullPath;
        if (p.StartsWith(@"\\?\UNC\", c)) p = @"\\" + p[8..];
        else if (p.StartsWith(@"\\?\", StringComparison.Ordinal)) p = p[4..];
        p = p.TrimEnd('\\');
        foreach (string root in new[] { SrcShow, DstShow })
        {
            if (p.Equals(root, c)) return "";
            if (p.StartsWith(root + "\\", c)) return p[(root.Length + 1)..];
        }
        return null;
    }

    /// <summary>원본 트리 안을 가리키는 절대 경로를 대상 트리의 같은 위치로 바꾼다.</summary>
    public string MapTarget(string target, out bool external)
    {
        const StringComparison c = StringComparison.OrdinalIgnoreCase;
        external = false;
        string rest;
        if (target.Equals(SrcShow, c)) rest = "";
        else if (target.StartsWith(SrcShow + "\\", c)) rest = target[(SrcShow.Length + 1)..];
        else { external = true; return target; }
        return ShowD(rest);
    }
}

internal static class U
{
    public const long TimeTol = 2 * TimeSpan.TicksPerSecond;   // FAT/exFAT의 2초 단위 시각까지 허용
    public const string TmpSuffix = ".~copyfix";

    public static bool IsFixable(IssueType t) => t <= IssueType.LinkRelink;
    public static bool IsManual(IssueType t) => t is > IssueType.LinkRelink and < IssueType.Extra;

    public static string N(long v) => v.ToString("N0", CultureInfo.InvariantCulture);

    public static string Bytes(long b)
    {
        if (b < 1024) return b + " B";
        double v = b;
        string[] unit = ["KB", "MB", "GB", "TB"];
        int i = -1;
        do { v /= 1024; i++; } while (v >= 1024 && i < unit.Length - 1);
        return v.ToString(v >= 100 ? "N0" : v >= 10 ? "N1" : "N2", CultureInfo.InvariantCulture) + " " + unit[i];
    }

    public static string Time(long utcTicks)
    {
        try { return new DateTime(utcTicks, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture); }
        catch { return "?"; }
    }

    public static string Elapsed(TimeSpan t) => t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");

    public static string ParentRel(string rel) { int i = rel.LastIndexOf('\\'); return i < 0 ? "" : rel[..i]; }
    public static string NameOf(string rel) { int i = rel.LastIndexOf('\\'); return i < 0 ? rel : rel[(i + 1)..]; }
    public static int Depth(string rel) { int n = 0; foreach (char ch in rel) if (ch == '\\') n++; return n; }

    public static string Label(IssueType t) => t switch
    {
        IssueType.MissingDir => L.T("누락된 폴더", "Missing folder"),
        IssueType.MissingFile => L.T("누락된 파일", "Missing file"),
        IssueType.MissingLink => L.T("누락된 링크", "Missing link"),
        IssueType.SizeMismatch => L.T("크기가 다른 파일", "File with a different size"),
        IssueType.ContentMismatch => L.T("내용이 다른 파일", "File with different content"),
        IssueType.TimeOnly => L.T("수정 시각만 다른 파일", "File differing only in modified time"),
        IssueType.LinkMismatch => L.T("가리키는 곳이 다른 링크", "Link pointing somewhere else"),
        IssueType.LinkPlaceholder => L.T("링크 자리에 빈 폴더만 있는 항목", "Empty folder in place of a link"),
        IssueType.LinkRelink => L.T("링크 자리에 사본이 있는 항목(링크로 교체)", "Copy in place of a link (to be relinked)"),
        IssueType.DstNewer => L.T("대상이 더 최신인 파일", "File newer in the destination"),
        IssueType.LinkExpanded => L.T("링크 자리에 내용이 든 폴더/파일이 있는 항목", "Copy in place of a link"),
        IssueType.TypeMismatch => L.T("종류가 다른 항목(파일/폴더/링크)", "Different kind (file/folder/link)"),
        IssueType.Unsupported => L.T("복사 대상이 아닌 특수 항목", "Special item that is not copied"),
        IssueType.CompareError => L.T("비교하지 못한 파일", "File that could not be compared"),
        IssueType.ScanError => L.T("읽지 못한 폴더", "Folder that could not be read"),
        IssueType.Extra => L.T("대상에만 있는 항목", "Only in the destination"),
        _ => t.ToString(),
    };
}
