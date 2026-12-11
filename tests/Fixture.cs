using System.Diagnostics;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CopyFix.Tests;

/// <summary>보고서(CSV)의 한 줄. Status/Type 은 언어와 무관한 고정 코드(예: Fixed, MissingFile).</summary>
public sealed record ReportRow(string Rel, string Size, string Cause, string Detail, string Status, string Type);

public sealed record RunResult(int ExitCode, string Output, List<ReportRow> Rows, string Header = "")
{
    public ReportRow? Find(string rel) => Rows.FirstOrDefault(r => r.Rel.Equals(rel, StringComparison.Ordinal));
    public ReportRow Row(string rel) => Find(rel) ?? throw new Xunit.Sdk.XunitException($"보고서에 '{rel}' 줄이 없습니다.\n{Dump()}");
    public string Dump() => string.Join("\n", Rows.Select(r => $"  {r.Status,-13} {r.Type,-16} {r.Rel}  | {r.Cause} | {r.Detail}")) + "\n--- 출력 ---\n" + Output;
}

/// <summary>
/// 테스트마다 임시 폴더에 원본(src)·대상(dst)·바깥(outside) 폴더를 만들고, 끝나면 지운다.
/// 모든 파일 작업은 \\?\ 경로로 해서 긴 경로·예약 이름(nul)·끝이 마침표인 이름도 다룬다.
/// </summary>
public sealed class Fixture : IDisposable
{
    public static readonly DateTime Old = new(2024, 3, 1, 10, 0, 0, DateTimeKind.Utc);

    public readonly string Root, Src, Dst, Outside;

    public Fixture()
    {
        Root = Path.Combine(Path.GetTempPath().TrimEnd('\\'), "copyfix-tests", Guid.NewGuid().ToString("N")[..10]);
        Src = Root + @"\src";
        Dst = Root + @"\dst";
        Outside = Root + @"\outside";
        foreach (string d in new[] { Src, Dst, Outside }) Directory.CreateDirectory(d);
    }

    public void Dispose()
    {
        try { DeleteTree(Root); } catch { /* 정리 실패가 테스트 결과를 바꾸지는 않게 한다 */ }
    }

    public static string X(string path) => path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path : @"\\?\" + path;

    public string S(string rel) => Src + "\\" + rel;
    public string D(string rel) => Dst + "\\" + rel;

    // ── 만들기 ───────────────────────────────────────────────────────────

    public static void Write(string path, string content, DateTime? mtime = null) => Write(path, Encoding.UTF8.GetBytes(content), mtime);

    public static void Write(string path, byte[] content, DateTime? mtime = null)
    {
        Directory.CreateDirectory(X(Path.GetDirectoryName(path)!));
        File.WriteAllBytes(X(path), content);
        File.SetLastWriteTimeUtc(X(path), mtime ?? Old);
    }

    /// <summary>양쪽에 같은 내용·같은 시각으로 둔다(= 정상적으로 복사된 파일).</summary>
    public void Both(string rel, string content = "same") { Write(S(rel), content); Write(D(rel), content); }

    public void OnlySrc(string rel, string content = "only in source") => Write(S(rel), content);

    public void OnlyDst(string rel, string content = "only in destination") => Write(D(rel), content);

    public static void Mkdir(string path) => Directory.CreateDirectory(X(path));

    public static byte[] Bytes(int n, int seed = 1)
    {
        var b = new byte[n];
        new Random(seed).NextBytes(b);
        return b;
    }

    public static void Junction(string link, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        var (code, output) = Exec("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"");
        if (code != 0) throw new InvalidOperationException("정션을 만들지 못했습니다: " + output);
    }

    /// <summary>심볼릭 링크를 만든다. 권한이 없으면(개발자 모드도 관리자도 아니면) false.</summary>
    public static bool TrySymlink(string link, string target, bool isDir)
    {
        try
        {
            if (isDir) Directory.CreateSymbolicLink(link, target); else File.CreateSymbolicLink(link, target);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>WSL이 만드는 형식의 심볼릭 링크(Windows가 따라가지 못하는 특수 링크)를 만든다.</summary>
    public static void WslSymlink(string path, string linuxTarget)
    {
        File.WriteAllBytes(path, []);
        byte[] t = Encoding.UTF8.GetBytes(linuxTarget);
        byte[] buf = new byte[8 + 4 + t.Length];
        BitConverter.GetBytes(0xA000001Du).CopyTo(buf, 0);
        BitConverter.GetBytes((ushort)(4 + t.Length)).CopyTo(buf, 4);
        BitConverter.GetBytes(2u).CopyTo(buf, 8);
        t.CopyTo(buf, 12);
        using var h = CreateFileW(path, 0x40000000, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (h.IsInvalid || !DeviceIoControl(h, 0x000900A4, buf, buf.Length, IntPtr.Zero, 0, out _, IntPtr.Zero))
            throw new InvalidOperationException("WSL 형식 링크를 만들지 못했습니다: 오류 " + Marshal.GetLastWin32Error());
    }

    /// <summary>폴더를 '대소문자 구분'으로 만든다(WSL 기능이 꺼진 PC에서는 false).</summary>
    public static bool TryCaseSensitive(string dir)
    {
        Directory.CreateDirectory(dir);
        return Exec("fsutil.exe", $"file setCaseSensitiveInfo \"{dir}\" enable").Code == 0;
    }

    // ── 확인 ─────────────────────────────────────────────────────────────

    public static bool Exists(string path) => File.Exists(X(path)) || Directory.Exists(X(path));

    public static string Read(string path) => File.ReadAllText(X(path));

    public static string? LinkTarget(string path)
    {
        FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
        return info.LinkTarget;
    }

    public static bool IsLink(string path) => (File.GetAttributes(X(path)) & FileAttributes.ReparsePoint) != 0;

    public static uint ReparseTag(string path)
    {
        using var h = CreateFileW(path, 0x80, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        byte[] buf = new byte[16384];
        if (h.IsInvalid || !DeviceIoControlOut(h, 0x000900A8, IntPtr.Zero, 0, buf, buf.Length, out _, IntPtr.Zero)) return 0;
        return BitConverter.ToUInt32(buf, 0);
    }

    // ── copyfix 실행 ─────────────────────────────────────────────────────

    public RunResult Run(params string[] args) => RunOn(Src, Dst, args);

    public RunResult RunOn(string src, string dst, params string[] args)
    {
        string report = Root + @"\report-" + Guid.NewGuid().ToString("N")[..6] + ".csv";
        var all = new List<string> { src, dst };
        all.AddRange(args);
        all.Add("--report");
        all.Add(report);
        var (code, output) = ExecCli(all);
        if (!File.Exists(report)) return new RunResult(code, output, []);
        var (rows, header) = ParseReport(report);
        return new RunResult(code, output, rows, header);
    }

    public static (int Code, string Output) ExecCli(IEnumerable<string> args, string? workDir = null)
    {
        // COPYFIX_EXE 환경 변수로 다른 실행 파일(예: 런타임 포함 단일 파일 빌드)을 같은 테스트로 검증할 수 있다.
        string dir = AppContext.BaseDirectory;
        string exe = Environment.GetEnvironmentVariable("COPYFIX_EXE") is { Length: > 0 } custom ? custom : Path.Combine(dir, "copyfix.exe");
        var psi = File.Exists(exe) ? new ProcessStartInfo(exe) : new ProcessStartInfo("dotnet") { ArgumentList = { Path.Combine(dir, "copyfix.dll") } };
        foreach (string a in args) psi.ArgumentList.Add(a);
        if (workDir != null) psi.WorkingDirectory = workDir;
        // 테스트는 PC의 표시 언어와 무관하게 영어로 실행한다(--lang 을 주면 그쪽이 우선).
        psi.Environment["COPYFIX_LANG"] = "en";
        return Exec(psi);
    }

    public static (int Code, string Output) Shell(string file, string arguments) => Exec(file, arguments);

    static (int Code, string Output) Exec(string file, string arguments) => Exec(new ProcessStartInfo(file, arguments));

    static (int Code, string Output) Exec(ProcessStartInfo psi)
    {
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEndAsync();
        string output = p.StandardOutput.ReadToEnd();
        if (!p.WaitForExit(120_000)) { p.Kill(true); throw new TimeoutException("실행이 2분 안에 끝나지 않았습니다: " + psi.FileName); }
        return (p.ExitCode, output + err.Result);
    }

    static (List<ReportRow> Rows, string Header) ParseReport(string path)
    {
        var rows = new List<ReportRow>();
        var lines = File.ReadAllLines(path, Encoding.UTF8);
        int header = Array.FindIndex(lines, l => l.EndsWith(",status,type", StringComparison.Ordinal));
        for (int i = header + 1; i < lines.Length; i++)
        {
            var f = SplitCsv(lines[i]);
            if (f.Count >= 8) rows.Add(new ReportRow(f[2], f[3], f[4], f[5], f[6], f[7]));
        }
        return (rows, header >= 0 ? lines[header] : "");
    }

    static List<string> SplitCsv(string line)
    {
        var fields = new List<string>();
        var sb = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else sb.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { fields.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(c);
        }
        fields.Add(sb.ToString());
        return fields;
    }

    // ── 정리 ─────────────────────────────────────────────────────────────

    /// <summary>링크는 따라가지 않고 링크만 지우며, 읽기 전용·긴 경로·특수 이름도 지운다.</summary>
    public static void DeleteTree(string dir)
    {
        string root = X(dir);
        if (!Directory.Exists(root)) return;
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false };
        var entries = new FileSystemEnumerable<(string Name, FileAttributes Attr)>(root, (ref FileSystemEntry e) => (e.FileName.ToString(), e.Attributes), options).ToList();
        foreach (var (name, attr) in entries)
        {
            string path = root + "\\" + name;
            bool isDir = (attr & FileAttributes.Directory) != 0;
            if ((attr & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, isDir ? FileAttributes.Directory : FileAttributes.Normal);
            if (isDir && (attr & FileAttributes.ReparsePoint) == 0) DeleteTree(path);
            else if (isDir) Directory.Delete(path);
            else File.Delete(path);
        }
        Directory.Delete(root);
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] inBuf, int inSize, IntPtr outBuf, int outSize, out int returned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "DeviceIoControl")]
    static extern bool DeviceIoControlOut(SafeFileHandle h, uint code, IntPtr inBuf, int inSize, [Out] byte[] outBuf, int outSize, out int returned, IntPtr overlapped);
}
