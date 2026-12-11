using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CopyFix;

/// <summary>정션/심볼릭 링크 등 "다른 곳을 가리키는" 재분석 지점 정보.</summary>
internal sealed class LinkInfo
{
    public uint Tag;
    public bool IsDir;
    public bool Relative;        // 심볼릭 링크가 상대 경로인지
    public string Target = "";   // 정션/심볼릭 링크가 가리키는 경로(정규화됨)
    public bool VolumeMount;     // 볼륨 탑재 지점(\??\Volume{...})
    public byte[]? Raw;          // 그 밖의 링크: 재분석 데이터 원본
    public int ReadError;        // 0이 아니면 링크 정보를 읽지 못함

    public bool IsJunction => Tag == Native.TAG_MOUNT_POINT;
    public bool IsSymlink => Tag == Native.TAG_SYMLINK;
    public bool IsNameSurrogate => (Tag & 0x20000000) != 0;

    public string TypeName => IsJunction ? (VolumeMount ? L.T("볼륨 탑재 지점", "volume mount point") : L.T("정션", "junction"))
        : IsSymlink ? (IsDir ? L.T("폴더 심볼릭 링크", "folder symbolic link") : L.T("파일 심볼릭 링크", "file symbolic link"))
        : Tag == 0xA000001D ? L.T("WSL 심볼릭 링크", "WSL symbolic link")
        : L.T($"특수 링크(0x{Tag:X8})", $"special link (0x{Tag:X8})");
}

internal readonly record struct VolumeInfo(string Fs, bool SupportsReparse, long FreeBytes);

internal static class Native
{
    public const uint TAG_MOUNT_POINT = 0xA0000003, TAG_SYMLINK = 0xA000000C;
    public const uint INVALID_ATTR = 0xFFFFFFFF;
    public const uint ATTR_READONLY = 0x1, ATTR_HIDDEN = 0x2, ATTR_SYSTEM = 0x4, ATTR_DIRECTORY = 0x10,
                      ATTR_NORMAL = 0x80, ATTR_REPARSE = 0x400, ATTR_NOT_INDEXED = 0x2000;

    const uint FSCTL_GET_REPARSE_POINT = 0x000900A8, FSCTL_SET_REPARSE_POINT = 0x000900A4;
    const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000, FILE_READ_ATTRIBUTES = 0x80, FILE_WRITE_ATTRIBUTES = 0x100;
    const uint SHARE_READ = 1, SHARE_ALL = 7;
    const uint CREATE_NEW = 1, OPEN_EXISTING = 3;
    const uint FLAG_BACKUP = 0x02000000, FLAG_OPEN_REPARSE = 0x00200000;
    const int MaxReparse = 16384;
    const int FileCaseSensitiveInfo = 23;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[]? inBuf, int inSize, [Out] byte[]? outBuf, int outSize, out int returned, IntPtr overlapped);

    delegate uint CopyProgress(long totalSize, long totalDone, long streamSize, long streamDone, uint stream, uint reason, IntPtr srcHandle, IntPtr dstHandle, IntPtr data);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CopyFileExW(string src, string dst, CopyProgress? progress, IntPtr data, ref int cancel, uint flags);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool MoveFileExW(string src, string dst, uint flags);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CreateDirectoryW(string path, IntPtr security);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool RemoveDirectoryW(string path);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool DeleteFileW(string path);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern uint GetFileAttributesW(string path);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool SetFileAttributesW(string path, uint attributes);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.I1)]
    static extern bool CreateSymbolicLinkW(string link, string target, uint flags);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool GetDiskFreeSpaceExW(string dir, out ulong freeAvailable, out ulong total, out ulong totalFree);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool GetVolumePathNameW(string file, StringBuilder volumePath, int length);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool GetVolumeInformationW(string root, StringBuilder? volumeName, int volumeNameSize, out uint serial, out uint maxComponent, out uint fsFlags, StringBuilder fsName, int fsNameSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle h, int infoClass, out uint info, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetFileInformationByHandle(SafeFileHandle h, int infoClass, ref uint info, int size);

    static int LastError() { int e = Marshal.GetLastWin32Error(); return e == 0 ? -1 : e; }

    // ── 기본 파일 작업 (성공 0, 실패 시 Win32 오류 코드) ──────────────────

    public const int ERROR_REQUEST_ABORTED = 1235;

    /// <summary>
    /// 파일 하나를 복사한다(시각·속성·대체 데이터 스트림 포함).
    /// onBytes: 진행된 바이트 수를 조금씩 알려 준다(큰 파일의 진행률 표시용).
    /// cancelled: true 를 돌려주면 복사를 멈추고 반쯤 쓴 대상 파일을 지운 뒤 ERROR_REQUEST_ABORTED 를 돌려준다.
    /// </summary>
    public static int CopyFile(string src, string dst, bool failIfExists, Func<bool>? cancelled = null, Action<long>? onBytes = null)
    {
        int cancel = 0;
        CopyProgress? callback = null;
        if (cancelled != null || onBytes != null)
        {
            long last = 0;
            callback = (_, done, _, _, _, _, _, _, _) =>
            {
                if (onBytes != null && done > last) { onBytes(done - last); last = done; }
                return cancelled != null && cancelled() ? 1u : 0u;   // 1 = PROGRESS_CANCEL
            };
        }
        int err = CopyFileExW(src, dst, callback, IntPtr.Zero, ref cancel, failIfExists ? 1u : 0u) ? 0 : LastError();
        GC.KeepAlive(callback);
        return err;
    }

    public static int Move(string src, string dst, bool replace) => MoveFileExW(src, dst, replace ? 1u : 0u) ? 0 : LastError();

    public static int CreateDir(string path) => CreateDirectoryW(path, IntPtr.Zero) ? 0 : LastError();

    /// <summary>빈 폴더만 지운다(내용이 있으면 실패).</summary>
    public static int RemoveEmptyDir(string path) => RemoveDirectoryW(path) ? 0 : LastError();

    /// <summary>링크가 아닌 "진짜 빈 폴더"만 지운다. 내용이 있으면 145, 폴더가 아니거나 링크면 지우지 않는다.</summary>
    public static int RemovePlainEmptyDir(string path)
    {
        uint a = GetFileAttributesW(path);
        if (a == INVALID_ATTR) return 0;
        if ((a & ATTR_DIRECTORY) == 0 || (a & ATTR_REPARSE) != 0) return 183;
        if ((a & ATTR_READONLY) != 0) SetFileAttributesW(path, a & ~ATTR_READONLY);
        return RemoveDirectoryW(path) ? 0 : LastError();
    }

    public static uint GetAttributes(string path) => GetFileAttributesW(path);

    public static bool Exists(string path) => GetFileAttributesW(path) != INVALID_ATTR;

    public static void SetAttributes(string path, uint attributes) => SetFileAttributesW(path, attributes == 0 ? ATTR_NORMAL : attributes);

    /// <summary>읽기 전용/숨김 속성 때문에 덮어쓰기가 막히지 않도록 속성을 지운다.</summary>
    public static void ClearAttributes(string path)
    {
        uint a = GetFileAttributesW(path);
        if (a != INVALID_ATTR && (a & (ATTR_READONLY | ATTR_HIDDEN | ATTR_SYSTEM)) != 0) SetFileAttributesW(path, ATTR_NORMAL);
    }

    /// <summary>파일 하나만 지운다(폴더·링크는 건드리지 않음).</summary>
    public static void ForceDeleteFile(string path)
    {
        uint a = GetFileAttributesW(path);
        if (a == INVALID_ATTR || (a & (ATTR_DIRECTORY | ATTR_REPARSE)) != 0) return;
        if ((a & ATTR_READONLY) != 0) SetFileAttributesW(path, ATTR_NORMAL);
        DeleteFileW(path);
    }

    /// <summary>링크 자체만 제거한다. 링크가 아니면 아무것도 하지 않고 오류를 돌려준다.</summary>
    public static int RemoveLink(string path)
    {
        uint a = GetFileAttributesW(path);
        if (a == INVALID_ATTR) return 0;
        if ((a & ATTR_REPARSE) == 0) return 4390;   // ERROR_NOT_A_REPARSE_POINT
        bool ok = (a & ATTR_DIRECTORY) != 0 ? RemoveDirectoryW(path) : DeleteFileW(path);
        return ok ? 0 : LastError();
    }

    /// <summary>일반 복사 도구와 같은 조건(읽기 공유만 허용)으로 열어 본다.</summary>
    public static int ProbeRead(string path)
    {
        using var h = CreateFileW(path, GENERIC_READ, SHARE_READ, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        return h.IsInvalid ? LastError() : 0;
    }

    // ── 링크(재분석 지점) ────────────────────────────────────────────────

    [ThreadStatic] static byte[]? t_buf;

    public static LinkInfo ReadLink(string path, bool isDir)
    {
        var li = new LinkInfo { IsDir = isDir };
        using var h = CreateFileW(path, FILE_READ_ATTRIBUTES, SHARE_ALL, IntPtr.Zero, OPEN_EXISTING, FLAG_BACKUP | FLAG_OPEN_REPARSE, IntPtr.Zero);
        if (h.IsInvalid) { li.ReadError = LastError(); return li; }
        byte[] buf = t_buf ??= new byte[MaxReparse];
        if (!DeviceIoControl(h, FSCTL_GET_REPARSE_POINT, null, 0, buf, buf.Length, out int n, IntPtr.Zero)) { li.ReadError = LastError(); return li; }
        if (n < 8) { li.ReadError = 4392; return li; }

        li.Tag = BinaryPrimitives.ReadUInt32LittleEndian(buf);
        int dataLen = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(4));
        if (li.Tag is TAG_MOUNT_POINT or TAG_SYMLINK)
        {
            int subOff = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(8));
            int subLen = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(10));
            int pathBuf = li.IsSymlink ? 20 : 16;
            if (pathBuf + subOff + subLen > n) { li.ReadError = 4392; return li; }
            string sub = Encoding.Unicode.GetString(buf, pathBuf + subOff, subLen);
            if (li.IsSymlink) li.Relative = (BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(16)) & 1) != 0;
            li.Target = li.Relative ? sub : NormalizeNtPath(sub, out li.VolumeMount);
        }
        else
        {
            li.Raw = buf.AsSpan(0, Math.Min(n, 8 + dataLen)).ToArray();
        }
        return li;
    }

    static string NormalizeNtPath(string s, out bool volume)
    {
        volume = false;
        if (s.StartsWith(@"\??\", StringComparison.Ordinal) || s.StartsWith(@"\\?\", StringComparison.Ordinal)) s = s[4..];
        if (s.StartsWith("Volume{", StringComparison.OrdinalIgnoreCase)) { volume = true; return s; }
        if (s.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase)) s = @"\\" + s[4..];
        if (s.Length > 3 && s.EndsWith('\\')) s = s.TrimEnd('\\');
        return s;
    }

    /// <summary>빈 폴더를 만들고 정션으로 바꾼다. target은 "D:\a\b" 형식의 절대 경로.</summary>
    public static int CreateJunction(string link, string target)
    {
        byte[] sub = Encoding.Unicode.GetBytes(@"\??\" + target);
        byte[] print = Encoding.Unicode.GetBytes(target);
        int pathLen = sub.Length + 2 + print.Length + 2;
        int dataLen = 8 + pathLen;
        if (8 + dataLen > MaxReparse) return 206;

        byte[] buf = new byte[8 + dataLen];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, TAG_MOUNT_POINT);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4), (ushort)dataLen);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(8), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(10), (ushort)sub.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(12), (ushort)(sub.Length + 2));
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(14), (ushort)print.Length);
        sub.CopyTo(buf, 16);
        print.CopyTo(buf, 16 + sub.Length + 2);

        if (!CreateDirectoryW(link, IntPtr.Zero)) return LastError();
        int err = SetReparse(link, buf, buf.Length);
        if (err != 0) RemoveDirectoryW(link);
        return err;
    }

    public static int CreateSymlink(string link, string target, bool isDir)
    {
        uint flags = isDir ? 1u : 0u;
        if (CreateSymbolicLinkW(link, target, flags | 2u)) return 0;   // 2 = 개발자 모드에서 권한 없이 생성 허용
        int err = LastError();
        if (err == 87 && CreateSymbolicLinkW(link, target, flags)) return 0;
        return err == 87 ? LastError() : err;
    }

    /// <summary>정션/심볼릭 링크가 아닌 링크(WSL 링크 등)는 재분석 데이터를 그대로 옮긴다.</summary>
    public static int CreateRawReparse(string link, bool isDir, byte[] raw)
    {
        if (isDir)
        {
            if (!CreateDirectoryW(link, IntPtr.Zero)) return LastError();
        }
        else
        {
            using var f = CreateFileW(link, GENERIC_WRITE, 0, IntPtr.Zero, CREATE_NEW, ATTR_NORMAL, IntPtr.Zero);
            if (f.IsInvalid) return LastError();
        }
        int err = SetReparse(link, raw, raw.Length);
        if (err != 0) { if (isDir) RemoveDirectoryW(link); else DeleteFileW(link); }
        return err;
    }

    static int SetReparse(string path, byte[] buf, int len)
    {
        using var h = CreateFileW(path, GENERIC_WRITE, SHARE_ALL, IntPtr.Zero, OPEN_EXISTING, FLAG_BACKUP | FLAG_OPEN_REPARSE, IntPtr.Zero);
        if (h.IsInvalid) return LastError();
        return DeviceIoControl(h, FSCTL_SET_REPARSE_POINT, buf, len, null, 0, out _, IntPtr.Zero) ? 0 : LastError();
    }

    // ── 대소문자 구분 폴더 (WSL에서 만든 폴더) ────────────────────────────

    public static bool? IsCaseSensitiveDir(string dir)
    {
        using var h = CreateFileW(dir, FILE_READ_ATTRIBUTES, SHARE_ALL, IntPtr.Zero, OPEN_EXISTING, FLAG_BACKUP, IntPtr.Zero);
        if (h.IsInvalid) return null;
        return GetFileInformationByHandleEx(h, FileCaseSensitiveInfo, out uint flags, 4) ? (flags & 1) != 0 : null;
    }

    public static int SetCaseSensitiveDir(string dir)
    {
        using var h = CreateFileW(dir, FILE_WRITE_ATTRIBUTES, SHARE_ALL, IntPtr.Zero, OPEN_EXISTING, FLAG_BACKUP, IntPtr.Zero);
        if (h.IsInvalid) return LastError();
        uint flags = 1;
        return SetFileInformationByHandle(h, FileCaseSensitiveInfo, ref flags, 4) ? 0 : LastError();
    }

    // ── 볼륨 정보 ────────────────────────────────────────────────────────

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool GetVolumeNameForVolumeMountPointW(string mountPoint, StringBuilder volumeName, int length);

    const uint IOCTL_STORAGE_CHECK_VERIFY2 = 0x002D0800;

    /// <summary>
    /// 경로가 놓인 저장 장치에 "준비됐는가"를 물어본다. 파일을 읽거나 쓰지 않고, 관리자 권한도 필요 없다.
    /// true = 장치가 답함, null = 물어볼 수 없는 종류(네트워크 경로 등).
    /// 장치가 먹통이면 이 호출 자체가 돌아오지 않으므로 반드시 따로 떨어진 스레드에서 부른다(DriveProbe).
    /// </summary>
    public static bool? PingVolume(string showPath, out string? mountedAt)
    {
        mountedAt = null;
        var root = new StringBuilder(520);
        if (!GetVolumePathNameW(showPath + "\\", root, root.Capacity)) return null;
        mountedAt = root.ToString().TrimEnd('\\');
        var volume = new StringBuilder(64);
        if (!GetVolumeNameForVolumeMountPointW(root.ToString(), volume, volume.Capacity)) return null;
        // \\?\Volume{...} (끝의 \ 없이) = 볼륨 장치 자체. 접근 권한 0 으로 열면 누구나 열 수 있다.
        using var h = CreateFileW(volume.ToString().TrimEnd('\\'), 0, SHARE_ALL, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        if (h.IsInvalid) return null;
        return DeviceIoControl(h, IOCTL_STORAGE_CHECK_VERIFY2, null, 0, null, 0, out _, IntPtr.Zero) ? true : null;
    }

    public static VolumeInfo GetVolume(string showPath)
    {
        string fs = "?";
        bool reparse = true;
        long free = -1;
        try
        {
            var root = new StringBuilder(520);
            if (GetVolumePathNameW(showPath + "\\", root, root.Capacity))
            {
                var name = new StringBuilder(64);
                if (GetVolumeInformationW(root.ToString(), null, 0, out _, out _, out uint flags, name, name.Capacity))
                {
                    fs = name.ToString();
                    reparse = (flags & 0x80) != 0;   // FILE_SUPPORTS_REPARSE_POINTS
                }
            }
            if (GetDiskFreeSpaceExW(showPath + "\\", out ulong avail, out _, out _)) free = (long)avail;
        }
        catch { /* 정보용이므로 실패해도 진행 */ }
        return new VolumeInfo(fs, reparse, free);
    }
}

/// <summary>
/// 드라이브(저장 장치)가 지금 응답하는지, 따로 떨어진 스레드에서 물어본다.
/// 장치가 먹통이면 질문 자체가 돌아오지 않으므로 "정해진 시간 안에 답이 왔는가"로 판단한다.
/// (답이 끝내 안 오면 그 스레드는 장치가 돌아올 때까지 멈춰 있지만, 배경 스레드라 프로그램 종료를 막지 않는다.)
/// </summary>
internal sealed class DriveProbe
{
    readonly long _started = Environment.TickCount64;
    volatile string _name;
    volatile int _answer;   // 0 = 아직 답 없음, 1 = 응답함, 2 = 물어볼 수 없음

    public DriveProbe(string showPath)
    {
        string root = (Path.GetPathRoot(showPath) ?? "").TrimEnd('\\', '/');
        _name = root.Length > 0 ? root : showPath;   // "E:" 또는 "\\server\share"
        new Thread(() =>
        {
            bool? ok = null;
            try
            {
                ok = Native.PingVolume(showPath, out string? mountedAt);
                if (mountedAt is { Length: > 0 }) _name = mountedAt;   // 폴더에 연결된 볼륨이면 그 폴더 경로
            }
            catch { /* 알 수 없음으로 둔다 */ }
            _answer = ok == true ? 1 : 2;
        }) { IsBackground = true, Name = "copyfix-drive-probe" }.Start();
    }

    /// <summary>표시용 이름: "E:" 등.</summary>
    public string Name => _name;

    public bool Answered => _answer != 0;

    /// <summary>true = 응답함, false = timeoutMs 가 지나도록 답이 없음, null = 아직 기다리는 중이거나 알 수 없음.</summary>
    public bool? Alive(long timeoutMs) => _answer switch
    {
        1 => true,
        2 => null,
        _ => Environment.TickCount64 - _started >= timeoutMs ? false : null,
    };
}

/// <summary>Windows Restart Manager로 파일을 잡고 있는 프로그램을 찾는다.</summary>
internal static class Locks
{
    [StructLayout(LayoutKind.Sequential)]
    struct RM_UNIQUE_PROCESS { public int ProcessId; public uint StartLow, StartHigh; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct RM_PROCESS_INFO
    {
        public RM_UNIQUE_PROCESS Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string AppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string ServiceShortName;
        public int ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;
        [MarshalAs(UnmanagedType.Bool)] public bool Restartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    static extern int RmStartSession(out uint session, int flags, StringBuilder sessionKey);

    [DllImport("rstrtmgr.dll")]
    static extern int RmEndSession(uint session);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    static extern int RmRegisterResources(uint session, uint nFiles, string[] files, uint nApps, IntPtr apps, uint nServices, string[]? services);

    [DllImport("rstrtmgr.dll")]
    static extern int RmGetList(uint session, out uint needed, ref uint count, [In, Out] RM_PROCESS_INFO[]? apps, ref uint rebootReasons);

    static readonly object Gate = new();

    /// <summary>"node.exe(PID 1234), Code.exe(PID 5678)" 형태. 찾지 못하면 null.</summary>
    public static string? Who(string showPath)
    {
        try
        {
            lock (Gate)
            {
                if (RmStartSession(out uint session, 0, new StringBuilder(64)) != 0) return null;
                try
                {
                    if (RmRegisterResources(session, 1, [showPath], 0, IntPtr.Zero, 0, null) != 0) return null;
                    uint count = 0, reasons = 0;
                    int rc = RmGetList(session, out uint needed, ref count, null, ref reasons);
                    if (rc != 234 || needed == 0) return null;   // ERROR_MORE_DATA
                    var infos = new RM_PROCESS_INFO[needed];
                    count = needed;
                    if (RmGetList(session, out needed, ref count, infos, ref reasons) != 0) return null;

                    var names = new List<string>();
                    for (int i = 0; i < count && i < 5; i++)
                    {
                        int pid = infos[i].Process.ProcessId;
                        string name = infos[i].AppName;
                        try { using var p = Process.GetProcessById(pid); name = p.ProcessName + ".exe"; } catch { }
                        names.Add($"{name}(PID {pid})");
                    }
                    return names.Count == 0 ? null : string.Join(", ", names);
                }
                finally { RmEndSession(session); }
            }
        }
        catch { return null; }
    }
}
