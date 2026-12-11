using System.Collections.Concurrent;

namespace CopyFix;

/// <summary>
/// 검사에서 찾은 차이를 실제로 복구한다.
/// 안전 원칙: 대상에만 있는 것은 지우지 않는다 / 링크를 따라 들어가 쓰지 않는다 /
/// 파일은 임시 이름으로 복사·검증한 뒤 제자리에 놓는다(중간에 끊겨도 반쪽 파일이 남지 않음).
/// </summary>
internal sealed class Fixer(Roots r, Options o, VolumeInfo dstVol, Func<bool> cancelled, Pulse? pulse = null)
{
    public long DirsCreated, FilesCopied, BytesCopied, LinksCreated, TimesFixed, Failed, Done, Total, TotalBytes, Leftovers;

    readonly Pulse _pulse = pulse ?? new Pulse();   // 진행 신호(멈춤 감지용)

    /// <summary>이 크기부터는 복사 중에도 진행률을 올리고, 중지 요청에 바로 반응한다.</summary>
    const long BigFile = 4L << 20;

    readonly ConcurrentDictionary<string, string> _failedDirs = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, string?> _caseDirs = new(StringComparer.Ordinal);

    public void Run(List<Issue> issues)
    {
        var po = new ParallelOptions { MaxDegreeOfParallelism = o.CopyThreads };
        var todo = issues.Where(i => i.Fixable).ToList();
        Total = todo.Count;
        TotalBytes = todo.Where(i => i.Type is IssueType.MissingFile or IssueType.SizeMismatch or IssueType.ContentMismatch).Sum(i => i.Size);

        // 이전 실행이 중간에 끊겨 남은 임시 파일 정리
        foreach (var it in issues)
        {
            if (it.IsLeftover)
            {
                _pulse.Enter(it.Rel);
                try { Native.ForceDeleteFile(r.D(it.Rel)); }
                finally { _pulse.Leave(); }
                it.Cause = L.T("copyfix가 이전 실행에서 남긴 임시 파일 - 삭제함", "Temporary file left by an earlier copyfix run - deleted");
                Leftovers++;
            }
        }

        // 0) 대소문자만 다른 이름이 들어갈 기존 폴더를 '대소문자 구분' 폴더로 바꿔 둔다.
        //    복사 작업과 겹치면 안 되므로 병렬 작업 전에 하나씩 처리한다. (새로 만들 폴더는 만들 때 설정)
        var newDirs = new HashSet<string>(todo.Where(i => i.Type == IssueType.MissingDir).Select(i => i.Rel), StringComparer.Ordinal);
        foreach (string parentRel in todo.Where(i => i.CaseCollision).Select(i => U.ParentRel(i.Rel)).Distinct(StringComparer.Ordinal))
        {
            if (newDirs.Contains(parentRel) || cancelled()) continue;
            _pulse.Enter(parentRel);
            try { _caseDirs[r.D(parentRel)] = MakeCaseSensitive(r.D(parentRel), isRoot: parentRel.Length == 0); }
            finally { _pulse.Leave(); }
        }

        // 1) 폴더: 위에서 아래 순서로
        foreach (var level in todo.Where(i => i.Type == IssueType.MissingDir).GroupBy(i => U.Depth(i.Rel)).OrderBy(g => g.Key))
            Parallel.ForEach(level, po, it => Guarded(it, CreateDir));

        // 2) 파일
        Parallel.ForEach(todo.Where(i => i.Type is IssueType.MissingFile or IssueType.SizeMismatch or IssueType.ContentMismatch), po, it => Guarded(it, CopyOne));
        Parallel.ForEach(todo.Where(i => i.Type == IssueType.TimeOnly), po, it => Guarded(it, FixTime));

        // 3) 링크: 내용이 다 놓인 뒤에 만든다
        Parallel.ForEach(todo.Where(i => i.Type is IssueType.MissingLink or IssueType.LinkMismatch or IssueType.LinkPlaceholder), po, it => Guarded(it, FixLink));

        // 3b) 링크 자리의 사본을 링크로 교체(--relink): 서로의 대상 폴더를 읽고 지우는 작업이라 겹치지 않게 하나씩 처리한다.
        foreach (var it in todo.Where(i => i.Type == IssueType.LinkRelink)) Guarded(it, FixLink);

        // 4) 새로 만든 폴더의 시각·속성 (안에 파일을 넣으면 시각이 바뀌므로 맨 마지막)
        Parallel.ForEach(todo.Where(i => i.Type == IssueType.MissingDir && i.State == FixState.Fixed), po, it =>
        {
            _pulse.Enter(it.Rel);
            try { ApplyDirMeta(it); }
            finally { _pulse.Leave(); }
        });
    }

    void Guarded(Issue it, Action<Issue> fix)
    {
        if (cancelled()) return;
        _pulse.Enter(it.Rel);
        try { fix(it); }
        catch (Exception ex) { Fail(it, Diagnose.Describe(ex)); }
        finally { Interlocked.Increment(ref Done); _pulse.Leave(); }
    }

    void Fail(Issue it, string cause, string? detail = null)
    {
        it.State = FixState.Failed;
        it.Cause = cause;
        if (detail != null) it.Detail = detail;
        Interlocked.Increment(ref Failed);
    }

    static void Note(Issue it, string note) => it.Detail = string.IsNullOrEmpty(it.Detail) ? note : it.Detail + "; " + note;

    bool ParentFailed(Issue it)
    {
        if (_failedDirs.IsEmpty) return false;
        for (string p = U.ParentRel(it.Rel); p.Length > 0; p = U.ParentRel(p))
        {
            if (!_failedDirs.TryGetValue(p, out string? why)) continue;
            if (it.Type == IssueType.MissingDir) _failedDirs[it.Rel] = why;
            Fail(it, L.T("상위 폴더를 만들지 못해 복사할 수 없음 - ", "Not copied because its parent folder could not be created - ") + why, L.T("상위 폴더: ", "Parent folder: ") + p);
            return true;
        }
        return false;
    }

    /// <summary>대소문자만 다른 이름은 대상 폴더가 '대소문자 구분' 상태여야 서로 덮어쓰지 않는다.</summary>
    bool GuardCollision(Issue it)
    {
        if (!it.CaseCollision) return true;
        string parent = r.D(U.ParentRel(it.Rel));
        string? err = _caseDirs.GetOrAdd(parent, static p =>
            Native.IsCaseSensitiveDir(p) == true ? null : L.T("대상 폴더가 '대소문자 구분' 상태가 아님", "The destination folder is not case-sensitive"));
        if (err == null) return true;
        Fail(it, L.T("같은 폴더에 대소문자만 다른 이름이 있어 복사할 수 없음(대상 폴더를 '대소문자 구분'으로 바꾸지 못함)",
                     "Not copied: the folder has names that differ only by case, and the destination folder could not be made case-sensitive"), err);
        return false;
    }

    /// <summary>
    /// 폴더를 '대소문자 구분'으로 바꾼다. Windows는 비어 있는 폴더만 바꿔 주므로, 내용이 있으면
    /// 대소문자 구분 폴더를 옆에 새로 만들어 내용을 옮긴(같은 디스크 안 이동) 뒤 이름을 바꾼다.
    /// 중간에 실패하면 옮긴 것을 되돌린다. 성공하면 null, 실패하면 이유.
    /// </summary>
    static string? MakeCaseSensitive(string dir, bool isRoot)
    {
        if (Native.IsCaseSensitiveDir(dir) == true) return null;
        int e = Native.SetCaseSensitiveDir(dir);
        if (e == 0) return null;
        if (e != 145) return Diagnose.Win32(e);
        if (isRoot) return L.T("대상 최상위 폴더는 내용이 있어 자동으로 바꿀 수 없음(fsutil file setCaseSensitiveInfo <폴더> enable 은 빈 폴더에서만 가능)",
                               "The destination root folder is not empty, so it cannot be made case-sensitive automatically (fsutil file setCaseSensitiveInfo <folder> enable works only on an empty folder)");

        string tmp = dir + ".~copyfix-cs";
        e = Native.CreateDir(tmp);
        if (e != 0) return L.T("임시 폴더를 만들 수 없음 - ", "Could not create a temporary folder - ") + Diagnose.Win32(e);
        e = Native.SetCaseSensitiveDir(tmp);
        if (e != 0) { Native.RemoveEmptyDir(tmp); return Diagnose.Win32(e); }

        var moved = new List<string>();
        try
        {
            foreach (var entry in Scanner.Enumerate(dir))
            {
                e = Native.Move(dir + "\\" + entry.Name, tmp + "\\" + entry.Name, replace: false);
                if (e != 0) break;
                moved.Add(entry.Name);
            }
            if (e == 0)
            {
                uint attrs = Native.GetAttributes(dir);
                e = Native.RemoveEmptyDir(dir);
                if (e == 0)
                {
                    e = Native.Move(tmp, dir, replace: false);
                    if (e == 0)
                    {
                        uint keep = attrs == Native.INVALID_ATTR ? 0 : attrs & (Native.ATTR_READONLY | Native.ATTR_HIDDEN | Native.ATTR_SYSTEM | Native.ATTR_NOT_INDEXED);
                        if (keep != 0) Native.SetAttributes(dir, Native.GetAttributes(dir) | keep);
                        return null;
                    }
                    Native.CreateDir(dir);   // 이름 변경 실패: 원래 폴더를 다시 만들고 아래에서 되돌린다
                }
            }
        }
        catch (Exception ex) { e = Diagnose.CodeOf(ex); }

        foreach (string name in moved) Native.Move(tmp + "\\" + name, dir + "\\" + name, replace: false);
        Native.RemoveEmptyDir(tmp);
        return L.T("내용이 있는 폴더를 대소문자 구분 폴더로 바꾸지 못함 - ", "Could not turn the non-empty folder into a case-sensitive folder - ") + Diagnose.Win32(e);
    }

    void CreateDir(Issue it)
    {
        if (ParentFailed(it) || !GuardCollision(it)) return;
        string dst = r.D(it.Rel);
        int err = Native.CreateDir(dst);
        if (err == 183)
        {
            uint a = Native.GetAttributes(dst);
            bool plainDir = a != Native.INVALID_ATTR && (a & Native.ATTR_DIRECTORY) != 0 && (a & Native.ATTR_REPARSE) == 0;
            err = plainDir ? 0 : 183;
        }
        if (err != 0)
        {
            string why = Diagnose.Win32(err);
            _failedDirs[it.Rel] = why;
            Fail(it, why);
            return;
        }
        // WSL에서 만든 '대소문자 구분' 폴더는 그 성질까지 옮긴다(폴더가 비어 있는 지금만 가능).
        if (Native.IsCaseSensitiveDir(r.S(it.Rel)) == true) Native.SetCaseSensitiveDir(dst);
        it.State = FixState.Fixed;
        Interlocked.Increment(ref DirsCreated);
    }

    void ApplyDirMeta(Issue it)
    {
        try
        {
            string dst = r.D(it.Rel);
            Directory.SetCreationTimeUtc(dst, new DateTime(it.SrcCtime, DateTimeKind.Utc));
            Directory.SetLastWriteTimeUtc(dst, new DateTime(it.SrcMtime, DateTimeKind.Utc));
            uint keep = (uint)it.SrcAttr & (Native.ATTR_READONLY | Native.ATTR_HIDDEN | Native.ATTR_SYSTEM | Native.ATTR_NOT_INDEXED);
            if (keep != 0)
            {
                uint a = Native.GetAttributes(dst);
                if (a != Native.INVALID_ATTR) Native.SetAttributes(dst, a | keep);
            }
        }
        catch { /* 폴더 시각·속성은 내용에 영향이 없으므로 실패해도 넘어간다 */ }
    }

    void CopyOne(Issue it)
    {
        if (ParentFailed(it) || !GuardCollision(it)) return;
        string src = r.S(it.Rel), dst = r.D(it.Rel);
        bool replace = it.Type != IssueType.MissingFile;

        // 임시 이름으로 복사 → 검증 → 제자리로 이름 변경. 이름이 너무 길어 접미사를 못 붙이면 직접 복사.
        bool useTmp = U.NameOf(it.Rel).Length + U.TmpSuffix.Length <= 255;
        string target = useTmp ? dst + U.TmpSuffix : dst;
        if (useTmp) Native.ForceDeleteFile(target);
        else if (replace) Native.ClearAttributes(dst);

        // 큰 파일은 복사 도중에도 진행률을 올리고 중지 요청을 받는다(작은 파일은 호출 비용만 늘어 생략).
        long progressed = 0;
        Func<bool>? stop = it.Size >= BigFile ? cancelled : null;
        Action<long>? onBytes = it.Size >= BigFile ? n => { progressed += n; Interlocked.Add(ref BytesCopied, n); _pulse.Beat(); } : null;
        void Rollback() { if (progressed != 0) { Interlocked.Add(ref BytesCopied, -progressed); progressed = 0; } }

        int err;
        for (int attempt = 0; ; attempt++)
        {
            err = Native.CopyFile(src, target, failIfExists: !useTmp && !replace, stop, onBytes);
            if (err != 0) Rollback();
            if (err is not (32 or 33) || attempt >= 2) break;
            Thread.Sleep(300 * (attempt + 1));
        }
        if (err == Native.ERROR_REQUEST_ABORTED && cancelled())
        {
            // 사용자가 중지함: 실패가 아니라 "아직 안 한 항목"으로 남긴다(반쯤 쓴 파일은 CopyFileEx가 지운다).
            if (useTmp) Native.ForceDeleteFile(target);
            return;
        }

        bool shared = false;
        if (err is 32 or 33)
        {
            // 다른 프로그램이 쓰기용으로 열어 둔 파일: 공유 읽기로 한 번 더 시도한다.
            if (SharedCopy(src, target, it) == 0) { err = 0; shared = true; }
        }
        if (err != 0)
        {
            if (useTmp) Native.ForceDeleteFile(target);
            FailCopy(it, err, src, dst);
            return;
        }

        if (o.Verify)
        {
            bool same = FileCompare.ContentEqual(src, target, out string? verr, _pulse);
            if (!same)
            {
                Rollback();
                Native.ForceDeleteFile(target);
                if (verr != null) Fail(it, L.T("복사 후 검증을 하지 못함 - ", "Could not verify after copying - ") + verr);
                else if (shared) Fail(it, L.T("복사하는 동안 원본 내용이 계속 바뀜 - 사용 중인 프로그램을 끝낸 뒤 다시 실행 필요",
                                              "The source kept changing while it was being copied - close the program using it and run again"), Lockers(src));
                else Fail(it, L.T("복사 후 검증 불일치 - 복사 중 원본이 바뀌었거나 저장 장치/메모리 이상 의심",
                                  "Verification after copying failed - the source changed during the copy, or the storage or memory may be faulty"));
                return;
            }
        }

        if (useTmp)
        {
            if (replace) Native.ClearAttributes(dst);
            err = Native.Move(target, dst, replace);
            if (err != 0)
            {
                Rollback();
                Native.ForceDeleteFile(target);
                FailCopy(it, err, null, dst);
                return;
            }
        }

        it.State = FixState.Fixed;
        if (shared) Note(it, L.T("사용 중인 파일을 공유 읽기로 복사함(검증 통과)", "Copied while in use by another program, using shared read (verified)"));
        Interlocked.Increment(ref FilesCopied);
        Interlocked.Add(ref BytesCopied, it.Size - progressed);   // 진행 중에 이미 더한 만큼은 빼고 더한다
    }

    int SharedCopy(string src, string dst, Issue it)
    {
        try
        {
            using (var s = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan))
            using (var d = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None, 1))
            {
                byte[] buf = System.Buffers.ArrayPool<byte>.Shared.Rent(1 << 20);
                try
                {
                    for (int n; (n = s.Read(buf, 0, buf.Length)) > 0;)
                    {
                        d.Write(buf, 0, n);
                        _pulse.Beat();
                    }
                }
                finally { System.Buffers.ArrayPool<byte>.Shared.Return(buf); }
            }
            File.SetLastWriteTimeUtc(dst, new DateTime(it.SrcMtime, DateTimeKind.Utc));
            uint keep = (uint)it.SrcAttr & (Native.ATTR_READONLY | Native.ATTR_HIDDEN | Native.ATTR_SYSTEM);
            if (keep != 0) Native.SetAttributes(dst, keep);
            return 0;
        }
        catch (Exception ex)
        {
            int c = Diagnose.CodeOf(ex);
            return c > 0 ? c : -1;
        }
    }

    string? Lockers(string extPath)
    {
        string show = extPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + extPath[8..]
            : extPath.StartsWith(@"\\?\", StringComparison.Ordinal) ? extPath[4..] : extPath;
        return Locks.Who(show) is { } who ? L.T("사용 중인 프로그램: ", "In use by: ") + who : null;
    }

    void FailCopy(Issue it, int err, string? src, string dst)
    {
        string cause = Diagnose.Win32(err);
        string? detail = null;
        switch (err)
        {
            case 32 or 33 or 1224:
                detail = (src != null ? Lockers(src) : null) ?? Lockers(dst);
                break;
            case 5:
                // 원본을 못 읽는 것인지, 대상에 못 쓰는 것인지 구분한다.
                if (src != null && Native.ProbeRead(src) is var e and not 0)
                    cause = e == 5
                        ? L.T("원본을 읽을 권한이 없음(관리자 권한으로 실행하거나 파일 권한 확인 필요) [오류 5]", "No permission to read the source (run as administrator or check the file's permissions) [error 5]")
                        : L.T("원본을 읽을 수 없음 - ", "Cannot read the source - ") + Diagnose.Win32(e);
                else
                {
                    cause = L.T("대상에 쓸 수 없음 - 권한이 없거나 대상 파일이 사용 중 [오류 5]", "Cannot write to the destination - no permission, or the destination file is in use [error 5]");
                    detail = Lockers(dst);
                }
                break;
            case 87 when it.Size >= 4L * 1024 * 1024 * 1024 && dstVol.Fs.StartsWith("FAT", StringComparison.OrdinalIgnoreCase):
                cause = L.T($"대상 파일시스템({dstVol.Fs})은 4GB 이상 파일을 저장할 수 없음 [오류 87]", $"The destination file system ({dstVol.Fs}) cannot store files of 4 GB or more [error 87]");
                break;
            case 2 or 3:
                if (src != null && !Native.Exists(src)) cause = L.T($"검사 이후 원본에서 삭제·이동됨 [오류 {err}]", $"Deleted or moved in the source after the check [error {err}]");
                break;
        }
        Fail(it, cause, detail);
    }

    void FixTime(Issue it)
    {
        string dst = r.D(it.Rel);
        uint a = Native.GetAttributes(dst);
        bool readOnly = a != Native.INVALID_ATTR && (a & Native.ATTR_READONLY) != 0;
        if (readOnly) Native.SetAttributes(dst, a & ~Native.ATTR_READONLY);
        try { File.SetLastWriteTimeUtc(dst, new DateTime(it.SrcMtime, DateTimeKind.Utc)); }
        finally { if (readOnly) Native.SetAttributes(dst, a); }
        it.State = FixState.Fixed;
        Interlocked.Increment(ref TimesFixed);
    }

    /// <summary>
    /// 링크 자리에 있는 사본(링크를 따라가며 복사된 내용)을 지운다. 단, 사본 안의 모든 파일·폴더가
    /// "새 링크가 가리키게 될 곳"에 똑같이 있을 때만 지운다. 하나라도 없거나 다르면 아무것도 지우지 않는다.
    /// 성공하면 null, 지우지 않았으면 이유.
    /// </summary>
    string? RemoveRedundantCopy(Issue it, LinkInfo li, string copy)
    {
        string targetShow;
        try
        {
            targetShow = li.Relative
                ? Path.GetFullPath(Path.Combine(r.ShowD(U.ParentRel(it.Rel)), li.Target))
                : r.MapTarget(li.Target, out _);
        }
        catch { return L.T("링크가 가리킬 위치를 계산할 수 없음", "could not work out where the link would point"); }

        string copyShow = r.ShowD(it.Rel);
        if ((targetShow + "\\").StartsWith(copyShow + "\\", StringComparison.OrdinalIgnoreCase))
            return L.T("링크가 가리킬 곳이 사본 안에 있음", "the link's target is inside the copy itself");
        string target = Roots.ToExt(targetShow);

        uint attr = Native.GetAttributes(copy);
        if (attr == Native.INVALID_ATTR || (attr & Native.ATTR_REPARSE) != 0) return L.T("검사 이후 상태가 바뀜", "it changed after the check");
        bool isDir = (attr & Native.ATTR_DIRECTORY) != 0;
        if (isDir != li.IsDir) return L.T("사본과 링크의 종류(파일/폴더)가 다름", "the copy and the link are different kinds (file vs folder)");

        var files = new List<string>();
        var dirs = new List<string>();   // 상위 폴더가 항상 하위 폴더보다 앞에 온다
        string Inside(string path) => path.Length > copy.Length ? path[(copy.Length + 1)..] : U.NameOf(it.Rel);

        if (!isDir)
        {
            if (!FileCompare.ContentEqual(copy, target, out _, _pulse)) return L.T("링크가 가리킬 파일이 없거나 내용이 다름", "the file the link would point to is missing or different");
            files.Add(copy);
        }
        else
        {
            var stack = new Stack<(string Copy, string Target)>();
            stack.Push((copy, target));
            while (stack.Count > 0)
            {
                if (cancelled()) return L.T("중지됨", "stopped");
                var (cdir, tdir) = stack.Pop();
                uint ta = Native.GetAttributes(tdir);
                if (ta == Native.INVALID_ATTR || (ta & Native.ATTR_DIRECTORY) == 0)
                    return L.T("링크가 가리킬 곳에 없는 폴더가 사본에 있음: ", "the copy has a folder that is missing at the link's target: ") + Inside(cdir);

                List<Entry> entries;
                try { entries = Scanner.Enumerate(cdir); }
                catch (Exception ex) { return L.T("사본 폴더를 읽을 수 없음 - ", "cannot read the copy - ") + Diagnose.Describe(ex); }

                foreach (var e in entries)
                {
                    string cp = cdir + "\\" + e.Name, tp = tdir + "\\" + e.Name;
                    if ((e.Attr & FileAttributes.ReparsePoint) != 0)
                        return L.T("사본 안에 링크가 있어 판단할 수 없음: ", "the copy contains a link, so it cannot be judged: ") + Inside(cp);
                    if ((e.Attr & FileAttributes.Directory) != 0) { dirs.Add(cp); stack.Push((cp, tp)); }
                    else if (FileCompare.ContentEqual(cp, tp, out _, _pulse)) files.Add(cp);
                    else return L.T("링크가 가리킬 곳에 없거나 내용이 다른 파일이 사본에 있음: ", "the copy has a file that is missing or different at the link's target: ") + Inside(cp);
                }
            }
        }

        // 여기까지 왔으면 사본의 모든 내용이 링크가 가리킬 곳에 똑같이 있다.
        foreach (string f in files) { Native.ForceDeleteFile(f); _pulse.Beat(); }
        for (int i = dirs.Count - 1; i >= 0; i--) { Native.RemovePlainEmptyDir(dirs[i]); _pulse.Beat(); }
        if (isDir)
        {
            int rm = Native.RemovePlainEmptyDir(copy);
            if (rm != 0) return L.T("사본을 다 지우지 못함(사용 중인 파일이 있을 수 있음) - ", "could not remove the whole copy (a file may be in use) - ") + Diagnose.Win32(rm);
        }
        else if (Native.Exists(copy)) return L.T("사본 파일을 지우지 못함(사용 중일 수 있음)", "could not remove the copy (it may be in use)");
        return null;
    }

    void FixLink(Issue it)
    {
        if (ParentFailed(it) || !GuardCollision(it)) return;
        var li = it.Link!;
        if (li.ReadError != 0) { Fail(it, L.T("원본 링크 정보를 읽을 수 없음 - ", "Cannot read the source link - ") + Diagnose.Win32(li.ReadError)); return; }

        string dst = r.D(it.Rel);
        if (it.Type == IssueType.LinkMismatch)
        {
            int rm = Native.RemoveLink(dst);   // 링크 자체만 제거(가리키는 곳의 내용은 건드리지 않음)
            if (rm != 0) { Fail(it, L.T("기존 링크를 바꿀 수 없음 - ", "Cannot replace the existing link - ") + Diagnose.Win32(rm)); return; }
        }

        bool removedEmptyDir = false;
        if (it.Type == IssueType.LinkRelink)
        {
            string? why = RemoveRedundantCopy(it, li, dst);
            if (why != null) { Fail(it, L.T("사본을 링크로 바꾸지 않음 - ", "The copy was not replaced by a link - ") + why); return; }
            removedEmptyDir = li.IsDir;
        }
        else if (it.Type == IssueType.LinkPlaceholder)
        {
            // 링크 자리에 있는 빈 폴더를 치운다. 그 사이 내용이 생겼다면(오류 145) 지우지 않고 그대로 둔다.
            int rm = Native.RemovePlainEmptyDir(dst);
            if (rm != 0)
            {
                Fail(it, rm == 145
                    ? L.T("검사 이후 폴더에 내용이 생겨 링크로 바꾸지 않음", "The folder got content after the check, so it was not replaced by a link")
                    : L.T("빈 폴더를 링크로 바꿀 수 없음 - ", "Cannot replace the empty folder with a link - ") + Diagnose.Win32(rm));
                return;
            }
            removedEmptyDir = true;
        }

        int err;
        bool external = false;
        if (li.IsJunction) err = Native.CreateJunction(dst, r.MapTarget(li.Target, out external));
        else if (li.IsSymlink) err = Native.CreateSymlink(dst, li.Relative ? li.Target : r.MapTarget(li.Target, out external), li.IsDir);
        else err = Native.CreateRawReparse(dst, li.IsDir, li.Raw!);

        if (err != 0)
        {
            if (removedEmptyDir) Native.CreateDir(dst);   // 링크를 못 만들었으면 빈 폴더를 원래대로 되돌린다
            Fail(it, !dstVol.SupportsReparse
                ? L.T($"대상 파일시스템({dstVol.Fs})은 링크를 지원하지 않음 [오류 {err}]", $"The destination file system ({dstVol.Fs}) does not support links [error {err}]")
                : L.T("링크를 만들 수 없음 - ", "Cannot create the link - ") + Diagnose.Win32(err));
            return;
        }
        it.State = FixState.Fixed;
        if (external) Note(it, L.T("원본 폴더 밖을 가리키는 링크라 같은 경로 그대로 만듦", "The link points outside the source folder, so it was created with the same target"));
        Interlocked.Increment(ref LinksCreated);
    }
}
