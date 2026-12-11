using System.Runtime.InteropServices;

namespace CopyFix;

/// <summary>
/// 화면에 나오는 문구는 모두 L.T("한국어", "English") 형태로 두 언어를 나란히 적는다.
/// 기본 언어는 Windows 표시 언어를 따른다(한국어면 한국어, 그 밖에는 영어).
/// --lang ko|en 옵션이나 COPYFIX_LANG 환경 변수로 바꿀 수 있다.
/// </summary>
internal static class L
{
    public static bool Ko { get; private set; } = Detect();

    public static string Code => Ko ? "ko" : "en";

    public static string T(string ko, string en) => Ko ? ko : en;

    /// <summary>"ko" 또는 "en"(대소문자 무관)이면 그 언어로 바꾸고 true.</summary>
    public static bool TrySet(string? code)
    {
        switch (code?.Trim().ToLowerInvariant())
        {
            case "ko" or "kr" or "ko-kr" or "korean":
                Ko = true;
                return true;
            case "en" or "en-us" or "english":
                Ko = false;
                return true;
            default:
                return false;
        }
    }

    static bool Detect()
    {
        string? env = Environment.GetEnvironmentVariable("COPYFIX_LANG")?.Trim().ToLowerInvariant();
        if (env is "ko" or "kr") return true;
        if (env is "en") return false;
        try { return (GetUserDefaultUILanguage() & 0x3FF) == 0x12; }   // 0x12 = 한국어
        catch { return false; }
    }

    [DllImport("kernel32.dll")]
    static extern ushort GetUserDefaultUILanguage();
}
