using System.Collections.Concurrent;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CopyFix;

/// <summary>여러 스레드가 폴더 트리를 나눠 내려가게 하는 작업 큐.</summary>
internal sealed class TreeWalker<T>
{
    readonly ConcurrentStack<T> _stack = new();
    readonly SemaphoreSlim _signal = new(0);
    int _pending;

    public void Run(T root, int threads, Action<T, Action<T>> body, Func<bool> cancelled)
    {
        Push(root);
        var workers = new Thread[threads];
        for (int i = 0; i < threads; i++)
        {
            workers[i] = new Thread(() =>
            {
                while (true)
                {
                    _signal.Wait();
                    if (!_stack.TryPop(out var item)) break;   // 모든 작업이 끝났다는 신호
                    try { if (!cancelled()) body(item, Push); }
                    finally { if (Interlocked.Decrement(ref _pending) == 0) _signal.Release(threads); }
                }
            }) { IsBackground = true };
            workers[i].Start();
        }
        foreach (var w in workers) w.Join();
    }

    void Push(T item)
    {
        Interlocked.Increment(ref _pending);
        _stack.Push(item);
        _signal.Release();
    }
}

/// <summary>
/// 원본과 대상을 같은 위치끼리 짝지어 내려가며 비교한다.
/// 링크(정션/심볼릭 링크)는 따라 들어가지 않고 "링크 자체"를 하나의 항목으로 비교한다.
/// </summary>
internal sealed class Scanner(Roots r, Options o, bool content, Func<bool> cancelled, Pulse? pulse = null)
{
    readonly record struct Work(string Rel, bool SrcOnly);

    readonly Pulse _pulse = pulse ?? new Pulse();   // 진행 신호(멈춤 감지용)

    static readonly EnumerationOptions EnumOpts = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
        BufferSize = 16384,
    };

    public readonly ConcurrentQueue<Issue> Issues = new();
    public readonly ConcurrentQueue<Issue> ContentChecks = new();
    readonly Excluder _exclude = o.Excluder;
    public long SrcDirs, SrcFiles, SrcLinks, SrcBytes, SameFiles, SameLinks, IssueCount, Excluded;
    public long CheckDone, CheckBytes, CheckTotalBytes;
    long _dstMaxCtime;
    public long DstMaxCtime => Interlocked.Read(ref _dstMaxCtime);

    public void Run() => new TreeWalker<Work>().Run(new Work("", false), o.Threads, Process, cancelled);

    void Add(Issue it) { Issues.Enqueue(it); Interlocked.Increment(ref IssueCount); }

    public static List<Entry> Enumerate(string dir)
    {
        var list = new List<Entry>();
        var items = new FileSystemEnumerable<Entry>(dir,
            static (ref FileSystemEntry e) => new Entry(e.FileName.ToString(), e.Attributes, e.Length, e.LastWriteTimeUtc.UtcTicks, e.CreationTimeUtc.UtcTicks),
            EnumOpts);
        foreach (var e in items) list.Add(e);
        return list;
    }

    static bool IsEmptyDir(string dir)
    {
        try { return Enumerate(dir).Count == 0; }
        catch { return false; }   // 읽을 수 없으면 비었다고 단정하지 않는다
    }

    static string Child(string rel, string name) => rel.Length == 0 ? name : rel + "\\" + name;

    static bool IsSystemRootDir(string name) =>
        name.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase) || name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase);

    /// <summary>링크처럼 "다른 곳을 가리키는" 재분석 지점만 Link로 본다. 클라우드 파일 등은 일반 파일/폴더로 취급.</summary>
    static Kind KindOf(in Entry e, string fullPath, out LinkInfo? link)
    {
        link = null;
        bool isDir = (e.Attr & FileAttributes.Directory) != 0;
        if ((e.Attr & FileAttributes.ReparsePoint) == 0) return isDir ? Kind.Dir : Kind.File;
        var li = Native.ReadLink(fullPath, isDir);
        if (li.ReadError == 0 && !li.IsNameSurrogate) return isDir ? Kind.Dir : Kind.File;
        link = li;
        return Kind.Link;
    }

    static string KindName(Kind k, LinkInfo? li) => k switch
    {
        Kind.Dir => L.T("폴더", "folder"),
        Kind.File => L.T("파일", "file"),
        _ => li?.TypeName ?? L.T("링크", "link"),
    };

    static Issue Make(IssueType t, string rel, Kind k, in Entry s) =>
        new(t, rel, k) { Size = k == Kind.File ? s.Size : 0, SrcMtime = s.Mtime, SrcCtime = s.Ctime, SrcAttr = s.Attr };

    void Process(Work w, Action<Work> push)
    {
        _pulse.Enter(w.Rel);
        try { ProcessCore(w, push); }
        catch (Exception ex)
        {
            Add(new Issue(IssueType.ScanError, w.Rel, Kind.Dir) { Cause = L.T("폴더를 비교하는 중 오류 - ", "Error while comparing the folder - ") + Diagnose.Describe(ex) });
        }
        finally { _pulse.Leave(); }
    }

    void ProcessCore(Work w, Action<Work> push)
    {
        List<Entry> src;
        try { src = Enumerate(r.S(w.Rel)); }
        catch (Exception ex)
        {
            Add(new Issue(IssueType.ScanError, w.Rel, Kind.Dir) { Cause = L.T("원본 폴더를 읽을 수 없음 - ", "Cannot read the source folder - ") + Diagnose.Describe(ex) });
            return;
        }

        // 제외 규칙에 걸린 항목은 양쪽 모두에서 없는 것으로 취급한다.
        if (!_exclude.IsEmpty) Interlocked.Add(ref Excluded, src.RemoveAll(e => _exclude.Match(e.Name, w.Rel)));

        long dirs = 0, files = 0, links = 0, bytes = 0, same = 0, sameLinks = 0;
        bool atRoot = w.Rel.Length == 0;

        if (w.SrcOnly)
        {
            // 대상에 폴더 자체가 없으므로 아래 내용은 전부 누락이다.
            var collide0 = FindCaseCollisions(src);
            foreach (var s in src)
            {
                string rel = Child(w.Rel, s.Name);
                bool cc = collide0 != null && collide0.Contains(s.Name);
                switch (KindOf(s, r.S(rel), out var link))
                {
                    case Kind.Dir:
                        dirs++;
                        Add(Make(IssueType.MissingDir, rel, Kind.Dir, s).With(cc));
                        push(new Work(rel, true));
                        break;
                    case Kind.File:
                        files++; bytes += s.Size;
                        Add(Make(IssueType.MissingFile, rel, Kind.File, s).With(cc));
                        break;
                    default:
                        links++;
                        Add(MissingLink(rel, s, link!).With(cc));
                        break;
                }
            }
            Flush(dirs, files, links, bytes, 0, 0, 0);
            return;
        }

        List<Entry> dst;
        try { dst = Enumerate(r.D(w.Rel)); }
        catch (Exception ex)
        {
            Add(new Issue(IssueType.ScanError, w.Rel, Kind.Dir) { Cause = L.T("대상 폴더를 읽을 수 없음 - ", "Cannot read the destination folder - ") + Diagnose.Describe(ex) });
            return;
        }
        if (!_exclude.IsEmpty) dst.RemoveAll(e => _exclude.Match(e.Name, w.Rel));

        // 원본 폴더에 대소문자만 다른 이름이 있으면(WSL 폴더) 이름을 정확히 일치시켜 비교한다.
        var collide = FindCaseCollisions(src);
        var dmap = new Dictionary<string, Entry>(dst.Count, collide != null ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        List<Entry>? extras = null;
        long maxCtime = 0;
        foreach (var d in dst)
        {
            if (atRoot && IsSystemRootDir(d.Name)) continue;
            if (d.Ctime > maxCtime) maxCtime = d.Ctime;   // 대상에서 가장 늦게 만들어진 항목 = 복사가 끝난 시점(추정)
            if (!dmap.TryAdd(d.Name, d)) (extras ??= []).Add(d);
        }

        foreach (var s in src)
        {
            if (atRoot && IsSystemRootDir(s.Name)) continue;
            bool cc = collide != null && collide.Contains(s.Name);

            if (!dmap.Remove(s.Name, out var d))
            {
                string rel = Child(w.Rel, s.Name);
                switch (KindOf(s, r.S(rel), out var link))
                {
                    case Kind.Dir:
                        dirs++;
                        Add(Make(IssueType.MissingDir, rel, Kind.Dir, s).With(cc));
                        push(new Work(rel, true));
                        break;
                    case Kind.File:
                        files++; bytes += s.Size;
                        Add(Make(IssueType.MissingFile, rel, Kind.File, s).With(cc));
                        break;
                    default:
                        links++;
                        Add(MissingLink(rel, s, link!).With(cc));
                        break;
                }
                continue;
            }

            // 양쪽 모두 평범한 파일인 경우가 대부분이므로 경로 문자열을 만들지 않고 먼저 처리한다.
            const FileAttributes special = FileAttributes.Directory | FileAttributes.ReparsePoint;
            if ((s.Attr & special) == 0 && (d.Attr & special) == 0)
            {
                files++; bytes += s.Size;
                if (CompareFile(w.Rel, s, d)) same++;
                continue;
            }

            {
                string rel = Child(w.Rel, s.Name);
                var sk = KindOf(s, r.S(rel), out var sl);
                var dk = KindOf(d, r.D(rel), out var dl);
                switch (sk)
                {
                    case Kind.Dir:
                        dirs++;
                        if (dk == Kind.Dir) push(new Work(rel, false));
                        else
                        {
                            // 대상의 링크 안으로는 들어가지 않는다(링크 너머 엉뚱한 곳에 쓰게 되므로).
                            var tm = Make(IssueType.TypeMismatch, rel, sk, s).Because(L.T(
                                $"원본은 폴더, 대상은 {KindName(dk, dl)} - 자동으로 바꾸지 않음",
                                $"Source is a folder, destination is a {KindName(dk, dl)} - not changed automatically"));
                            if (dl is { Target.Length: > 0 }) tm.Detail = L.T("대상 링크 -> ", "Destination link -> ") + dl.Target;
                            Add(tm);
                        }
                        break;

                    case Kind.File:
                        files++; bytes += s.Size;
                        if (dk == Kind.File) { if (CompareFile(w.Rel, s, d)) same++; }
                        else Add(Make(IssueType.TypeMismatch, rel, sk, s).Because(L.T(
                            $"원본은 파일, 대상은 {KindName(dk, dl)} - 자동으로 바꾸지 않음",
                            $"Source is a file, destination is a {KindName(dk, dl)} - not changed automatically")));
                        break;

                    default:
                        links++;
                        if (sl!.VolumeMount)
                        {
                            Add(new Issue(IssueType.Unsupported, rel, Kind.Link) { Link = sl, Cause = MountPointCause });
                        }
                        else if (dk == Kind.Link)
                        {
                            if (LinkMatches(sl, dl!, out string? why)) sameLinks++;
                            else Add(new Issue(IssueType.LinkMismatch, rel, Kind.Link)
                            {
                                Link = sl, SrcAttr = s.Attr, Cause = why,
                                Detail = L.T($"원본 -> {sl.Target} / 대상 -> {dl!.Target}", $"Source -> {sl.Target} / Destination -> {dl!.Target}"),
                            });
                        }
                        else
                        {
                            // 복사 도구가 링크를 폴더로만 만들고 내용은 옮기지 못한 경우: 빈 폴더라면 링크로 바꿔도 잃는 것이 없다.
                            // 내용이 들어 있으면(링크를 따라가 복사한 사본) 지우지 않고 보고만 한다.
                            // --relink 를 주면 그 사본도 "링크가 가리킬 곳과 내용이 같을 때에 한해" 링크로 바꾼다(확인은 복구 단계에서).
                            bool sameKind = sl.ReadError == 0 && sl.IsDir == (dk == Kind.Dir);
                            bool placeholder = sameKind && sl.IsDir && IsEmptyDir(r.D(rel));
                            var type = placeholder ? IssueType.LinkPlaceholder
                                : o.Relink && sameKind && sl.Raw == null ? IssueType.LinkRelink
                                : IssueType.LinkExpanded;
                            Add(new Issue(type, rel, Kind.Link) { Link = sl, SrcAttr = s.Attr });
                        }
                        break;
                }
            }
        }

        foreach (var d in dmap.Values) AddExtra(Child(w.Rel, d.Name), d);
        if (extras != null) foreach (var d in extras) AddExtra(Child(w.Rel, d.Name), d);

        Flush(dirs, files, links, bytes, same, sameLinks, maxCtime);
    }

    static string MountPointCause => L.T("볼륨 탑재 지점(다른 디스크가 연결된 폴더) - 복사 대상 아님", "Volume mount point (a folder where another disk is attached) - not copied");

    Issue MissingLink(string rel, in Entry s, LinkInfo link)
    {
        if (link.VolumeMount)
            return new Issue(IssueType.Unsupported, rel, Kind.Link) { Link = link, Cause = MountPointCause };
        return new Issue(IssueType.MissingLink, rel, Kind.Link) { Link = link, SrcMtime = s.Mtime, SrcCtime = s.Ctime, SrcAttr = s.Attr };
    }

    void AddExtra(string rel, in Entry d)
    {
        bool isDir = (d.Attr & FileAttributes.Directory) != 0;
        Kind k = (d.Attr & FileAttributes.ReparsePoint) != 0 ? Kind.Link : isDir ? Kind.Dir : Kind.File;
        Add(new Issue(IssueType.Extra, rel, k) { Size = k == Kind.File ? d.Size : 0, DstSize = d.Size, DstMtime = d.Mtime });
    }

    void Flush(long dirs, long files, long links, long bytes, long same, long sameLinks, long maxCtime)
    {
        Interlocked.Add(ref SrcDirs, dirs);
        Interlocked.Add(ref SrcFiles, files);
        Interlocked.Add(ref SrcLinks, links);
        Interlocked.Add(ref SrcBytes, bytes);
        Interlocked.Add(ref SameFiles, same);
        Interlocked.Add(ref SameLinks, sameLinks);
        long cur;
        while (maxCtime > (cur = Interlocked.Read(ref _dstMaxCtime)))
            if (Interlocked.CompareExchange(ref _dstMaxCtime, maxCtime, cur) == cur) break;
    }

    static HashSet<string>? FindCaseCollisions(List<Entry> list)
    {
        if (list.Count < 2) return null;
        var seen = new HashSet<string>(list.Count, StringComparer.OrdinalIgnoreCase);
        HashSet<string>? hit = null;
        foreach (var e in list)
            if (!seen.Add(e.Name)) (hit ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(e.Name);
        return hit;
    }

    /// <summary>같으면 true. 다르면 Issue를 추가하거나 내용 비교 대기열에 넣고 false.</summary>
    bool CompareFile(string parentRel, in Entry s, in Entry d)
    {
        if (s.Size != d.Size)
        {
            bool dstNewer = d.Mtime > s.Mtime + U.TimeTol && !o.OverwriteNewer;
            Add(new Issue(dstNewer ? IssueType.DstNewer : IssueType.SizeMismatch, Child(parentRel, s.Name), Kind.File)
            { Size = s.Size, DstSize = d.Size, SrcMtime = s.Mtime, DstMtime = d.Mtime, SrcCtime = s.Ctime, SrcAttr = s.Attr });
            return false;
        }
        bool timeDiffers = Math.Abs(s.Mtime - d.Mtime) > U.TimeTol;
        if (!timeDiffers && !content) return true;

        // 크기는 같은데 시각이 다르거나, --content 가 지정된 경우: 내용을 직접 비교해서 판정한다.
        ContentChecks.Enqueue(new Issue(IssueType.ContentMismatch, Child(parentRel, s.Name), Kind.File)
        { Size = s.Size, DstSize = d.Size, SrcMtime = s.Mtime, DstMtime = d.Mtime, SrcCtime = s.Ctime, SrcAttr = s.Attr, TimeDiffers = timeDiffers });
        Interlocked.Add(ref CheckTotalBytes, s.Size);
        return false;
    }

    bool LinkMatches(LinkInfo s, LinkInfo d, out string? why)
    {
        why = null;
        string elsewhere = L.T("링크가 가리키는 곳이 다름", "The link points somewhere else");
        if (s.ReadError != 0 || d.ReadError != 0) { why = L.T("링크 정보를 읽을 수 없어 비교하지 못함", "Could not read the link, so it was not compared"); return false; }
        if (s.Tag != d.Tag || s.IsDir != d.IsDir)
        {
            why = L.T($"링크 종류가 다름(원본 {s.TypeName}, 대상 {d.TypeName})", $"Different link type (source: {s.TypeName}, destination: {d.TypeName})");
            return false;
        }
        if (s.Raw != null) { if (d.Raw != null && s.Raw.AsSpan().SequenceEqual(d.Raw)) return true; why = L.T("링크 데이터가 다름", "The link data differs"); return false; }
        if (s.Relative != d.Relative) { why = L.T("링크 형식이 다름(상대/절대 경로)", "Different link form (relative vs absolute path)"); return false; }

        const StringComparison c = StringComparison.OrdinalIgnoreCase;
        if (s.Relative) { if (s.Target.Equals(d.Target, c)) return true; why = elsewhere; return false; }

        string expected = r.MapTarget(s.Target, out bool external);
        if (expected.Equals(d.Target, c)) return true;
        why = !external && d.Target.Equals(s.Target, c)
            ? L.T("대상의 링크가 원본 폴더 쪽을 가리킴(원본이 없어지면 깨지는 링크)", "The destination link points back into the source folder (it breaks if the source goes away)")
            : elsewhere;
        return false;
    }

    /// <summary>대기열에 쌓인 파일들의 내용을 실제로 읽어 비교한다.</summary>
    public void RunContentChecks()
    {
        Parallel.ForEach(ContentChecks, new ParallelOptions { MaxDegreeOfParallelism = o.CopyThreads }, it =>
        {
            if (cancelled()) return;
            _pulse.Enter(it.Rel);
            bool equal;
            string? error;
            try { equal = FileCompare.ContentEqual(r.S(it.Rel), r.D(it.Rel), out error, _pulse); }
            finally { _pulse.Leave(); }
            if (error != null)
            {
                it.Type = IssueType.CompareError;
                it.Cause = L.T("내용을 비교할 수 없음 - ", "Could not compare the content - ") + error;
                Add(it);
            }
            else if (equal)
            {
                if (it.TimeDiffers) { it.Type = IssueType.TimeOnly; Add(it); }
                else Interlocked.Increment(ref SameFiles);
            }
            else
            {
                bool dstNewer = it.DstMtime > it.SrcMtime + U.TimeTol && !o.OverwriteNewer;
                it.Type = dstNewer ? IssueType.DstNewer : IssueType.ContentMismatch;
                Add(it);
            }
            Interlocked.Increment(ref CheckDone);
            Interlocked.Add(ref CheckBytes, it.Size);
        });
    }
}

internal static class IssueExtensions
{
    public static Issue With(this Issue it, bool caseCollision) { it.CaseCollision = caseCollision; return it; }
    public static Issue Because(this Issue it, string cause) { it.Cause = cause; return it; }
}

/// <summary>두 파일을 처음부터 끝까지 읽어 바이트 단위로 비교한다(해시보다 빠르고 정확).</summary>
internal static unsafe class FileCompare
{
    const int Chunk = 1 << 20;
    const FileOptions NoBuffering = (FileOptions)0x20000000;
    const FileShare ShareAll = FileShare.ReadWrite | FileShare.Delete;

    /// <summary>
    /// b(대상)는 가능하면 OS 캐시를 거치지 않고 디스크에서 직접 읽는다.
    /// 방금 쓴 파일이 메모리 캐시가 아니라 실제 저장 장치에 제대로 기록됐는지 확인하기 위함.
    /// </summary>
    /// <param name="pulse">주면 1MB 를 읽을 때마다 진행 신호를 남긴다(큰 파일을 비교하는 동안 "멈춤"으로 오해하지 않도록).</param>
    public static bool ContentEqual(string a, string b, out string? error, Pulse? pulse = null)
    {
        try { return Compare(a, b, direct: true, out error, pulse); }
        catch (Exception first) when (DirectReadUnsupported(first))
        {
            // 일부 파일시스템은 직접 읽기를 지원하지 않는다. 그때만 일반 읽기로 다시 시도한다.
            try { return Compare(a, b, direct: false, out error, pulse); }
            catch (Exception ex) { error = Diagnose.Describe(ex); return false; }
        }
        catch (Exception ex)
        {
            // 그 밖의 실패(장치 오류, 장치가 사라짐 등)에서 일반 읽기로 넘어가면 메모리 캐시에 남은 내용과 비교하게 되어,
            // 디스크에 기록되지 않은 파일이 "같음"으로 통과할 수 있다. 확인하지 못한 것으로 돌려준다.
            error = Diagnose.Describe(ex);
            return false;
        }
    }

    /// <summary>캐시를 거치지 않는 직접 읽기를 이 파일시스템이 지원하지 않아서 난 오류인가(그때만 일반 읽기로 대신한다).</summary>
    internal static bool DirectReadUnsupported(Exception ex)
    {
        if (ex is NotSupportedException or ArgumentException) return true;
        if (ex is not IOException || (ex.HResult & unchecked((int)0xFFFF0000)) != unchecked((int)0x80070000)) return false;
        return (ex.HResult & 0xFFFF) is 1 /* ERROR_INVALID_FUNCTION */ or 50 /* ERROR_NOT_SUPPORTED */ or 87 /* ERROR_INVALID_PARAMETER */;
    }

    static bool Compare(string a, string b, bool direct, out string? error, Pulse? pulse)
    {
        error = null;
        byte* pa = null, pb = null;
        try
        {
            pulse?.Beat();
            using SafeFileHandle ha = File.OpenHandle(a, FileMode.Open, FileAccess.Read, ShareAll, FileOptions.SequentialScan);
            using SafeFileHandle hb = File.OpenHandle(b, FileMode.Open, FileAccess.Read, ShareAll, direct ? NoBuffering : FileOptions.SequentialScan);
            long len = RandomAccess.GetLength(ha);
            if (len != RandomAccess.GetLength(hb)) return false;
            if (len == 0) return true;

            int size = (int)Math.Min(Chunk, (len + 4095) & ~4095L);   // 직접 읽기는 섹터 크기의 배수여야 한다
            pa = (byte*)NativeMemory.AlignedAlloc((nuint)size, 4096);
            pb = (byte*)NativeMemory.AlignedAlloc((nuint)size, 4096);
            var sa = new Span<byte>(pa, size);
            var sb = new Span<byte>(pb, size);

            for (long off = 0; off < len;)
            {
                int want = (int)Math.Min(size, len - off);
                if (ReadFull(ha, sa[..want], off) != want) return false;
                int got = direct ? Math.Min(RandomAccess.Read(hb, sb, off), want) : ReadFull(hb, sb[..want], off);
                if (got != want) return false;
                if (!sa[..want].SequenceEqual(sb[..want])) return false;
                off += want;
                pulse?.Beat();
            }
            return true;
        }
        finally
        {
            if (pa != null) NativeMemory.AlignedFree(pa);
            if (pb != null) NativeMemory.AlignedFree(pb);
        }
    }

    static int ReadFull(SafeFileHandle h, Span<byte> buf, long offset)
    {
        int total = 0;
        while (total < buf.Length)
        {
            int n = RandomAccess.Read(h, buf[total..], offset + total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }
}
