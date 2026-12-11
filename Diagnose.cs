using System.ComponentModel;

namespace CopyFix;

/// <summary>왜 복사되지 않았는지(추정)와 왜 복사에 실패했는지(오류 코드)를 사람이 읽을 수 있는 말로 바꾼다.</summary>
internal static class Diagnose
{
    public static string Win32(int code)
    {
        string? s = code switch
        {
            1 or 50 => L.T("대상 파일시스템이 지원하지 않는 기능", "Not supported by the destination file system"),
            2 => L.T("파일을 찾을 수 없음(검사 이후 삭제·이동됨)", "File not found (deleted or moved after the check)"),
            3 => L.T("경로를 찾을 수 없음(상위 폴더가 없거나 검사 이후 변경됨)", "Path not found (the parent folder is missing or changed after the check)"),
            5 => L.T("액세스 거부(권한 없음 또는 보호된 파일)", "Access denied (no permission, or a protected file)"),
            19 => L.T("쓰기 금지된 저장 장치", "The storage device is write-protected"),
            21 or 1167 => L.T("저장 장치가 연결되어 있지 않음", "The storage device is not connected"),
            23 => L.T("데이터 오류(CRC) - 디스크 불량 섹터 의심", "Data error (CRC) - the disk may have bad sectors"),
            32 => L.T("다른 프로그램이 사용 중", "In use by another program"),
            33 => L.T("다른 프로그램이 파일 일부를 잠금", "Part of the file is locked by another program"),
            39 or 112 => L.T("대상 디스크 공간 부족", "Not enough space on the destination disk"),
            53 or 59 or 64 or 67 or 121 => L.T("네트워크 경로 오류", "Network path error"),
            80 or 183 => L.T("같은 이름이 이미 있음(검사 이후 변경됨)", "The name already exists (changed after the check)"),
            87 => L.T("대상 파일시스템이 처리할 수 없는 요청(예: FAT32의 4GB 이상 파일)", "The destination file system cannot handle this (for example a file of 4 GB or more on FAT32)"),
            123 => L.T("대상에서 쓸 수 없는 이름", "The name is not allowed on the destination"),
            145 => L.T("폴더가 비어 있지 않음", "The folder is not empty"),
            206 => L.T("이름 또는 경로가 한도를 넘음(이름 255자, 전체 32,767자)", "The name or path is too long (255 characters per name, 32,767 in total)"),
            225 or 226 => L.T("백신 프로그램이 차단", "Blocked by antivirus software"),
            1117 => L.T("입출력 장치 오류 - 디스크/케이블 이상 의심", "I/O device error - the disk or cable may be faulty"),
            1224 => L.T("다른 프로그램이 메모리에 매핑해 사용 중", "In use by another program (memory-mapped)"),
            1314 => L.T("심볼릭 링크를 만들 권한 없음(관리자 권한으로 실행하거나 Windows 개발자 모드를 켜야 함)",
                        "No permission to create symbolic links (run as administrator or turn on Windows Developer Mode)"),
            1392 or 1393 => L.T("파일 또는 폴더 구조 손상 - chkdsk 필요", "The file or folder structure is corrupted - run chkdsk"),
            1920 => L.T("Windows가 열 수 없는 특수 링크(WSL 링크/앱 실행 별칭)", "A special link that Windows cannot open (WSL link or app execution alias)"),
            4390 => L.T("링크가 아님(검사 이후 변경됨)", "Not a link (changed after the check)"),
            4392 or 4394 => L.T("링크 데이터가 잘못됨", "The link data is invalid"),
            362 or 389 or 390 or 391 or 395 or 396 or 397 or 404 => L.T("클라우드 파일(OneDrive 등)을 내려받지 못함", "Could not download a cloud file (OneDrive or similar)"),
            >= 6000 and <= 6022 => L.T("암호화(EFS)된 파일을 처리할 수 없음", "Cannot handle an encrypted (EFS) file"),
            _ => null,
        };
        if (s == null)
        {
            // 표에 없는 코드는 Windows가 주는 설명을 쓴다(Windows 표시 언어로 나온다).
            try { s = new Win32Exception(code).Message.Trim(); } catch { s = L.T("알 수 없는 오류", "Unknown error"); }
        }
        return L.T($"{s} [오류 {code}]", $"{s} [error {code}]");
    }

    public static int CodeOf(Exception ex) => ex switch
    {
        UnauthorizedAccessException => 5,
        FileNotFoundException => 2,
        DirectoryNotFoundException => 3,
        PathTooLongException => 206,
        _ when (ex.HResult & 0xFFFF0000) == unchecked((int)0x80070000) => ex.HResult & 0xFFFF,
        _ => -1,
    };

    public static string Describe(Exception ex)
    {
        int c = CodeOf(ex);
        return c > 0 ? Win32(c) : ex.GetType().Name + ": " + ex.Message;
    }

    static bool IsReservedName(string name)
    {
        string n = name.TrimEnd(' ', '.');
        int dot = n.IndexOf('.');
        if (dot >= 0) n = n[..dot].TrimEnd(' ');
        if (n.Length is < 3 or > 7) return false;
        n = n.ToUpperInvariant();
        if (n is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") return true;
        return n.Length == 4 && (n.StartsWith("COM", StringComparison.Ordinal) || n.StartsWith("LPT", StringComparison.Ordinal))
            && (char.IsAsciiDigit(n[3]) && n[3] != '0' || n[3] is '¹' or '²' or '³');
    }

    /// <summary>이름·경로 자체가 일반 복사 도구로는 다룰 수 없는 형태인지 확인한다.</summary>
    static string? StructuralCause(Issue it, Roots r, out string? detail)
    {
        detail = null;
        if (it.CaseCollision)
            return L.T("같은 폴더에 대소문자만 다른 이름이 있음(WSL 등에서 만든 폴더)", "The folder has names that differ only by case (a folder made by WSL or similar)");
        foreach (var part in it.Rel.Split('\\'))
        {
            if (IsReservedName(part))
            {
                detail = L.T($"이름: {part}", $"Name: {part}");
                return L.T("Windows 예약 이름(nul, con 등) - 탐색기 등 일반 도구로는 복사할 수 없음", "Reserved Windows name (nul, con, ...) - Explorer and ordinary tools cannot copy it");
            }
            if (part.Length > 0 && part[^1] is ' ' or '.')
            {
                detail = L.T($"이름: \"{part}\"", $"Name: \"{part}\"");
                return L.T("이름이 공백/마침표로 끝남 - 탐색기 등 일반 도구로는 복사할 수 없음", "The name ends with a space or a dot - Explorer and ordinary tools cannot copy it");
            }
        }
        int limit = it.Kind == Kind.Dir ? 248 : 260;
        int len = Math.Max(r.ShowS(it.Rel).Length, r.ShowD(it.Rel).Length);
        if (len >= limit)
        {
            detail = L.T($"경로 길이 {len}자", $"Path length: {len} characters");
            return L.T("경로가 너무 김(260자 제한) - 긴 경로를 지원하지 않는 도구로는 복사할 수 없음", "The path is too long (260-character limit) - tools without long-path support cannot copy it");
        }
        return null;
    }

    static string Append(string? a, string b) => string.IsNullOrEmpty(a) ? b : a + "; " + b;

    /// <summary>각 차이에 "왜 이렇게 됐는지" 추정 원인을 붙인다. copyEnd: 대상에 있는 파일 중 가장 늦게 만들어진 시각(= 복사가 끝난 시점 추정).</summary>
    public static void GuessCauses(List<Issue> issues, Roots r, long copyEnd, int threads, Pulse? pulse = null)
    {
        Parallel.ForEach(issues, new ParallelOptions { MaxDegreeOfParallelism = threads }, it =>
        {
            if (it.Cause != null) return;
            // 원본을 열어 보는 항목이 있으므로(저장 장치가 응답하지 않으면 여기서도 멈춘다) 진행 신호를 남긴다.
            pulse?.Enter(it.Rel);
            try { Guess(it, r, copyEnd); }
            finally { pulse?.Leave(); }
        });
    }

    static void Guess(Issue it, Roots r, long copyEnd)
    {
        {
            switch (it.Type)
            {
                case IssueType.MissingLink:
                    it.Cause = L.T("링크(정션/심볼릭 링크) - 일반 복사는 링크 자체를 옮기지 않음", "Link (junction or symbolic link) - ordinary copying does not carry the link itself over");
                    DescribeLink(it, r);
                    break;

                case IssueType.MissingFile:
                case IssueType.MissingDir:
                {
                    string? cause = StructuralCause(it, r, out string? detail);
                    if (cause != null) { it.Cause = cause; it.Detail = Append(it.Detail, detail!); break; }
                    if (copyEnd > 0 && it.SrcCtime > copyEnd)
                    {
                        it.Cause = L.T("복사 이후 원본에 새로 생긴 항목(추정)", "Created in the source after the copy was made (estimate)");
                        it.Detail = Append(it.Detail, L.T("원본 생성 ", "Created in source: ") + U.Time(it.SrcCtime));
                        break;
                    }
                    if (it.Kind == Kind.File)
                    {
                        int err = Native.ProbeRead(r.S(it.Rel));
                        if (err != 0)
                        {
                            it.Cause = L.T("지금도 원본을 읽을 수 없음 - ", "The source still cannot be read - ") + Win32(err);
                            if (err is 32 or 33 && Locks.Who(r.ShowS(it.Rel)) is { } who) it.Detail = Append(it.Detail, L.T("사용 중인 프로그램: ", "In use by: ") + who);
                            break;
                        }
                        if ((it.SrcAttr & (FileAttributes.Offline | (FileAttributes)0x400000 | (FileAttributes)0x40000)) != 0)
                        {
                            it.Cause = L.T("클라우드 전용 파일(내용이 이 PC에 없음)", "Cloud-only file (its content is not on this PC)");
                            break;
                        }
                    }
                    it.Cause = (it.SrcAttr & (FileAttributes.Hidden | FileAttributes.System)) != 0
                        ? L.T("숨김/시스템 항목 - 복사 도구가 제외했을 수 있음", "Hidden or system item - the copy tool may have skipped it")
                        : L.T("원인 미상 - 복사가 중단됐거나 복사 도구가 건너뜀(지금은 정상적으로 읽힘)", "Cause unknown - the copy was interrupted or the copy tool skipped it (it reads fine now)");
                    break;
                }

                case IssueType.SizeMismatch:
                    it.Detail = Append(it.Detail, L.T($"원본 {U.N(it.Size)} B / 대상 {U.N(it.DstSize)} B", $"Source {U.N(it.Size)} B / destination {U.N(it.DstSize)} B"));
                    it.Cause = copyEnd > 0 && it.SrcMtime > copyEnd ? L.T("복사 이후 원본이 수정됨(추정)", "The source was modified after the copy was made (estimate)")
                        : it.DstSize < it.Size ? L.T("대상 파일이 더 작음 - 복사가 중간에 끊김(추정)", "The destination file is smaller - the copy was cut short (estimate)")
                        : L.T("대상 파일이 더 큼 - 복사 이후 한쪽이 바뀜", "The destination file is larger - one side changed after the copy");
                    break;

                case IssueType.ContentMismatch:
                    it.Cause = it.TimeDiffers
                        ? L.T("크기는 같지만 내용과 수정 시각이 다름 - 복사 이후 원본이 수정됨(추정)", "Same size, but different content and modified time - the source was modified after the copy (estimate)")
                        : L.T("크기·수정 시각은 같지만 내용이 다름 - 복사 중 데이터 손상(추정)", "Same size and modified time, but different content - the data was damaged during the copy (estimate)");
                    break;

                case IssueType.TimeOnly:
                    it.Cause = L.T("내용은 같고 수정 시각만 다름", "Same content, only the modified time differs");
                    it.Detail = Append(it.Detail, L.T($"원본 {U.Time(it.SrcMtime)} / 대상 {U.Time(it.DstMtime)}", $"Source {U.Time(it.SrcMtime)} / destination {U.Time(it.DstMtime)}"));
                    break;

                case IssueType.DstNewer:
                    it.Cause = L.T("대상 파일이 원본보다 최신이라 덮어쓰지 않음(덮어쓰려면 --overwrite-newer 옵션)",
                                   "The destination file is newer than the source, so it was not overwritten (use --overwrite-newer to overwrite)");
                    it.Detail = Append(it.Detail, L.T(
                        $"원본 {U.N(it.Size)} B, {U.Time(it.SrcMtime)} / 대상 {U.N(it.DstSize)} B, {U.Time(it.DstMtime)}",
                        $"Source {U.N(it.Size)} B, {U.Time(it.SrcMtime)} / destination {U.N(it.DstSize)} B, {U.Time(it.DstMtime)}"));
                    break;

                case IssueType.LinkMismatch:
                    it.Cause ??= L.T("링크가 가리키는 곳이 다름", "The link points somewhere else");
                    break;

                case IssueType.LinkPlaceholder:
                    it.Cause = L.T("링크 자리에 빈 폴더만 있음 - 복사 도구가 링크를 폴더로 만들고 내용은 옮기지 못함",
                                   "Only an empty folder where the link should be - the copy tool made a folder for the link but did not copy what it points to");
                    DescribeLink(it, r);
                    break;

                case IssueType.LinkRelink:
                    it.Cause = L.T("링크 자리에 사본이 있음 - 링크가 가리킬 곳과 내용이 같으면 사본을 지우고 링크로 교체",
                                   "A copy sits where the link should be - if it matches the link's target it is removed and replaced by the link");
                    DescribeLink(it, r);
                    break;

                case IssueType.LinkExpanded:
                    it.Cause = L.T("원본은 링크인데 대상에는 실제 내용이 복사돼 있음(링크를 따라가며 복사한 사본) - 자동으로 지우지 않음(--relink 로 교체 가능)",
                                   "The source is a link but the destination holds a real copy (made by following the link) - not removed automatically (use --relink to replace it)");
                    DescribeLink(it, r);
                    break;

                case IssueType.Extra:
                    it.Cause = L.T("대상에만 있음(원본에서 지워졌거나 대상에 따로 추가됨) - 삭제하지 않음", "Only in the destination (deleted from the source, or added to the destination) - not deleted");
                    break;
            }
        }
    }

    static void DescribeLink(Issue it, Roots r)
    {
        var li = it.Link;
        if (li == null) return;
        if (li.ReadError != 0) { it.Detail = Append(it.Detail, L.T("링크 정보를 읽을 수 없음: ", "Cannot read the link: ") + Win32(li.ReadError)); return; }
        if (li.Raw != null) { it.Detail = Append(it.Detail, li.TypeName); return; }

        it.Detail = Append(it.Detail, $"{li.TypeName} -> {li.Target}");
        string abs = li.Target;
        if (li.Relative)
        {
            try { abs = Path.GetFullPath(Path.Combine(r.ShowS(U.ParentRel(it.Rel)), li.Target)); } catch { return; }
        }
        else
        {
            r.MapTarget(li.Target, out bool external);
            if (external) it.Detail = Append(it.Detail, L.T("원본 폴더 밖을 가리킴(같은 경로 그대로 유지)", "points outside the source folder (kept as is)"));
        }
        if (!Native.Exists(Roots.ToExt(abs)))
            it.Detail = Append(it.Detail, L.T("원본에서도 깨진 링크(가리키는 곳이 없음)", "broken in the source too (its target does not exist)"));
    }
}
