namespace CopyFix;

/// <summary>
/// 창 프로그램(copyfix-gui.exe).
/// 실행 인자: [--lang ko|en] [원본 폴더] [대상 폴더] - 폴더를 주면 미리 채워 준다.
/// 언어는 --lang 인자, 창에서 고른 뒤 기억해 둔 값, Windows 표시 언어 순으로 정한다.
/// </summary>
internal static class GuiProgram
{
    [STAThread]
    static void Main(string[] args)
    {
        var rest = new List<string>();
        string? lang = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--lang", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) lang = args[++i];
            else rest.Add(args[i]);
        }
        if (!L.TrySet(lang)) L.TrySet(LoadLanguage());

        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm([.. rest]));
    }

    static string PreferenceFile =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "copyfix", "language.txt");

    static string? LoadLanguage()
    {
        try { return File.Exists(PreferenceFile) ? File.ReadAllText(PreferenceFile).Trim() : null; }
        catch { return null; }
    }

    /// <summary>창에서 고른 언어를 기억해 둔다(다음 실행 때도 같은 언어로 열리도록).</summary>
    public static void SaveLanguage(string code)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PreferenceFile)!);
            File.WriteAllText(PreferenceFile, code);
        }
        catch { /* 기억하지 못해도 이번 전환은 --lang 인자로 된다 */ }
    }
}
