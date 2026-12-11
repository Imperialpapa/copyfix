using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CopyFix;

internal sealed class BufferedListView : ListView
{
    public BufferedListView()
    {
        DoubleBuffered = true;
        View = View.Details;
        FullRowSelect = true;
        HideSelection = false;
    }
}

internal sealed class MainForm : Form
{
    static readonly Color Good = Color.FromArgb(0, 120, 60), Warn = Color.FromArgb(170, 90, 0), Bad = Color.FromArgb(190, 30, 30), Dim = Color.FromArgb(105, 105, 105);
    static string AllStatus => L.T("모든 상태", "All statuses");
    static string AllTypes => L.T("모든 종류", "All kinds");
    static string DetailsTitle => L.T("상세 목록", "Details");

    readonly TextBox _src = new(), _dst = new(), _exclude = new(), _search = new();
    readonly CheckBox _content = new(), _overwrite = new(), _verify = new(), _relink = new();
    readonly Button _check = new(), _fix = new(), _stop = new(), _save = new();
    readonly Button _language = new();
    readonly TabControl _tabs = new();
    readonly TabPage _summaryPage = new(L.T("요약", "Summary")), _detailPage = new(DetailsTitle);
    readonly Label _verdict = new(), _stats = new(), _fixStats = new(), _statusText = new(), _excludeNote = new();
    readonly BufferedListView _typeList = new(), _causeList = new(), _rowsView = new();
    readonly ComboBox _statusFilter = new(), _typeFilter = new(), _threads = new();
    readonly ProgressBar _bar = new();
    readonly ToolTip _tips = new();
    readonly System.Windows.Forms.Timer _tick = new() { Interval = 150 }, _debounce = new() { Interval = 300 };
    readonly Stopwatch _clock = new();

    Engine? _engine;
    Analysis? _current;          // 지금 화면에 보이는(= 복구 대상이 되는) 검사 결과
    List<Row> _rows = [], _view = [];
    readonly List<Control> _inputs = [];   // 작업 중에는 잠그는 입력 컨트롤
    bool _busy, _loadingFilters;
    StallWatch? _starting;       // [검사]를 누른 직후, 폴더와 드라이브를 확인하는(엔진을 만드는) 동안의 멈춤 감시. 그 밖에는 null
    bool _stopStart;             // 그 단계에서 [중지]를 눌렀다
    volatile bool _closeWhenDone;
    int _barState = BarNormal;
    int _sortCol = 2;
    bool _sortAsc = true;

    public MainForm(string[] args)
    {
        Text = $"copyfix {typeof(MainForm).Assembly.GetName().Version?.ToString(2)} - {L.T("폴더 복사 검증/복구", "verify and repair a folder copy")}";
        Font = SystemFonts.MessageBoxFont ?? Font;
        try { if (Environment.ProcessPath is { } exe) Icon = Icon.ExtractAssociatedIcon(exe); } catch { /* 아이콘이 없어도 동작에는 지장 없음 */ }
        // 글꼴은 화면 배율을 따라 커지므로, 픽셀로 정한 크기는 S()로 직접 배율을 곱한다(자동 배율과 겹치지 않게 끔).
        AutoScaleMode = AutoScaleMode.None;
        // 화면이 허락하면 넉넉하게, 작은 화면에서는 화면 안에 들어오게 연다.
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
        ClientSize = new Size(Math.Min(S(1160), area.Width - 80), Math.Min(S(800), area.Height - 100));
        MinimumSize = new Size(Math.Min(S(860), area.Width), Math.Min(S(560), area.Height));
        StartPosition = FormStartPosition.CenterScreen;

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(10) };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.Controls.Add(BuildTop(), 0, 0);
        root.Controls.Add(BuildTabs(), 0, 1);
        root.Controls.Add(BuildBottom(), 0, 2);
        Controls.Add(root);

        _tick.Tick += (_, _) => UpdateProgress();
        _debounce.Tick += (_, _) => { _debounce.Stop(); ApplyFilter(); };
        FormClosing += OnClosing;

        if (args.Length > 0) _src.Text = args[0];
        if (args.Length > 1) _dst.Text = args[1];
        SetVerdict(L.T("원본 폴더와 대상 폴더를 고른 뒤 [검사]를 누르세요. 검사는 아무것도 바꾸지 않습니다.",
                       "Choose the source and destination folders, then press [Check]. Checking changes nothing."), Dim);
        _stats.Visible = _fixStats.Visible = false;
        SetBusy(false);
        ActiveControl = _check;
    }

    // ── 화면 구성 ────────────────────────────────────────────────────────

    Control BuildTop()
    {
        var t = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 3, RowCount = 7, Margin = new Padding(0, 0, 0, 8) };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        AddPathRow(t, 0, L.T("원본 폴더", "Source folder"), _src, L.T("복사해 온 원래 폴더 (예: D:\\dev)", "The original folder you copied from (e.g. D:\\dev)"));
        AddPathRow(t, 1, L.T("대상 폴더", "Destination folder"), _dst, L.T("복사본이 있는 폴더 (예: E:\\backup\\dev)", "The folder that holds the copy (e.g. E:\\backup\\dev)"));

        string exclude = L.T("제외", "Exclude");
        t.Controls.Add(new Label { Text = exclude, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, 8, 0) }, 0, 2);
        _exclude.Dock = DockStyle.Fill;
        _exclude.Margin = new Padding(0, 3, 0, 3);
        _exclude.AccessibleName = exclude;
        _exclude.PlaceholderText = L.T("비교에서 뺄 이름/경로 (선택). 세미콜론으로 구분, * 사용 가능.  예: node_modules; .git; *.tmp",
                                       "Names or paths to leave out (optional). Separate with semicolons; * is allowed.  e.g. node_modules; .git; *.tmp");
        _exclude.TextChanged += (_, _) => { InvalidateAnalysis(); UpdateExcludeNote(); };
        _tips.SetToolTip(_exclude, L.T(
            "여기 적은 이름이나 경로는 양쪽 모두에서 없는 것으로 취급합니다(비교도, 복사도, 보고도 하지 않음).\n\\ 가 들어 있으면 원본 기준 상대 경로로 봅니다. 예: build\\cache\n원본/대상 폴더 안의 전체 경로(예: E:\\backup\\dev\\old)로 적어도 됩니다.",
            "Names or paths listed here are treated as absent on both sides (not compared, not copied, not reported).\nA pattern containing \\ is matched against the path relative to the source, e.g. build\\cache\nA full path inside the source or destination folder (e.g. E:\\backup\\dev\\old) also works."));
        t.Controls.Add(_exclude, 1, 2);
        t.SetColumnSpan(_exclude, 2);

        // 제외 칸에 그대로는 쓸 수 없는 입력이 있을 때만 보이는 안내 줄.
        _excludeNote.AutoSize = true;
        _excludeNote.Dock = DockStyle.Fill;
        _excludeNote.Margin = new Padding(0, 0, 0, 2);
        _excludeNote.Visible = false;
        t.Controls.Add(_excludeNote, 1, 3);
        t.SetColumnSpan(_excludeNote, 2);

        // 옵션은 두 줄로 나눈다. WrapContents = false: 줄바꿈을 가정한 높이를 미리 잡아 빈 공간이 생기는 것을 막는다.
        var opts1 = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = false, Margin = new Padding(0, 2, 0, 0) };
        AddOption(opts1, _content, L.T("내용 전체 비교(느림)", "Compare full content (slow)"),
            L.T("크기와 수정 시각이 같은 파일도 내용을 끝까지 읽어 비교합니다. 가장 확실하지만 오래 걸립니다.",
                "Also reads files whose size and modified time match and compares their content to the end. The most certain, but slow."), false, true);
        AddOption(opts1, _overwrite, L.T("대상이 더 최신인 파일도 원본으로 덮어쓰기", "Also overwrite files that are newer in the destination"),
            L.T("기본은 대상이 원본보다 최신인 파일을 건드리지 않고 '확인 필요'로만 보고합니다.",
                "By default a file that is newer in the destination is left alone and reported as 'Needs review'."), false, true);
        t.Controls.Add(opts1, 1, 4);
        t.SetColumnSpan(opts1, 2);

        var opts2 = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = false, Margin = new Padding(0) };
        AddOption(opts2, _verify, L.T("복사 후 내용 검증", "Verify content after copying"),
            L.T("복사한 파일을 디스크에서 다시 읽어 원본과 대조합니다.", "Reads each copied file back from the disk and compares it with the source."), true, false);
        AddOption(opts2, _relink, L.T("링크 자리의 사본을 링크로 교체(내용이 같을 때만)", "Replace copies that stand in for links (only when identical)"),
            L.T("원본은 링크인데 대상에는 그 내용이 통째로 복사돼 있는 경우,\n그 내용이 링크가 가리킬 곳에 전부 똑같이 있을 때만 사본을 지우고 링크로 바꿉니다.\n하나라도 없거나 다르면 아무것도 지우지 않습니다.",
                "When the source has a link but the destination holds a full copy of what it points to,\nthe copy is removed and replaced by the link only if everything in it also exists, identical, where the link will point.\nIf anything is missing or different, nothing is removed."), false, true);

        // 동시 작업 수(명령줄의 --threads). 검사 결과와는 무관하므로 바꿔도 다시 검사할 필요가 없다.
        string threadsText = L.T("동시 작업 수", "Parallel tasks");
        string threadsTip = L.T(
            "한꺼번에 처리하는 폴더·파일 수입니다(복사는 많아도 8개). '자동'은 CPU 코어 수에 맞춥니다.\nUSB 외장 디스크나 네트워크 드라이브가 멈추거나 느려지면 1~2로 낮춰 보세요.\n다시 검사하지 않아도 다음 [검사]/[복구]부터 적용됩니다.",
            "How many folders and files are handled at once (copying uses at most 8). 'Auto' follows the CPU cores.\nIf a USB disk or a network drive stalls or slows down, try 1 or 2.\nIt applies from the next [Check] or [Repair]; no new check is needed.");
        var threadsLabel = new Label { Text = threadsText, AutoSize = true, Margin = new Padding(0, 5, 6, 0) };
        _threads.DropDownStyle = ComboBoxStyle.DropDownList;
        _threads.Width = S(76);
        _threads.Margin = new Padding(0, 1, 0, 0);
        _threads.AccessibleName = threadsText;
        _threads.Items.Add(L.T("자동", "Auto"));
        foreach (int n in new[] { 1, 2, 4, 8, 16 }) _threads.Items.Add(n.ToString());
        _threads.SelectedIndex = 0;
        _tips.SetToolTip(threadsLabel, threadsTip);
        _tips.SetToolTip(_threads, threadsTip);
        opts2.Controls.Add(threadsLabel);
        opts2.Controls.Add(_threads);

        t.Controls.Add(opts2, 1, 5);
        t.SetColumnSpan(opts2, 2);

        var btns = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = false, Margin = new Padding(0, 6, 0, 0) };
        AddButton(btns, _check, L.T("검사", "Check"), L.T("두 폴더를 비교합니다. 아무것도 바꾸지 않습니다.", "Compares the two folders. Nothing is changed."), OnCheck);
        AddButton(btns, _fix, L.T("복구", "Repair"),
            L.T("검사에서 찾은 누락/불일치를 대상 폴더에 복구합니다. 대상에만 있는 항목은 삭제하지 않습니다.",
                "Repairs what the check found, in the destination folder. Items that exist only in the destination are not deleted."), OnFix);
        AddButton(btns, _stop, L.T("중지", "Stop"), L.T("진행 중인 작업을 멈춥니다.", "Stops the running task."),
            (_, _) => { RequestStop(); UpdateProgress(); });
        AddButton(btns, _save, L.T("보고서 저장...", "Save report..."),
            L.T("현재 목록을 CSV 파일로 저장합니다(엑셀에서 열 수 있음).", "Saves the current list as a CSV file (it opens in Excel)."), OnSave);
        _check.Font = new Font(Font, FontStyle.Bold);

        // 언어 전환: 다른 언어로 다시 시작한다(선택은 기억해 둔다).
        AddButton(btns, _language, L.T("English", "한국어"), L.T("Switch to English (the app restarts)", "한국어로 바꿉니다 (프로그램을 다시 시작합니다)"),
            (_, _) => SwitchLanguage());
        _language.Margin = new Padding(16, 0, 0, 0);

        t.Controls.Add(btns, 1, 6);
        t.SetColumnSpan(btns, 2);
        return t;
    }

    /// <summary>동시 작업 수 선택. 0 = 자동.</summary>
    int ThreadChoice => _threads.SelectedIndex > 0 && int.TryParse(_threads.SelectedItem as string, out int n) ? n : 0;

    string[] ExcludePatterns() => _exclude.Text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// 제외 칸에 그대로는 쓸 수 없는 입력(폴더 밖의 전체 경로, 이름에 쓸 수 없는 문자 등)이 있으면 바로 아래에 알려 준다.
    /// 폴더 안의 전체 경로는 고쳐서 적용하고, 어떻게 적용되는지를 보여 준다.
    /// </summary>
    void UpdateExcludeNote()
    {
        List<ExcludeNote> notes = [];
        try
        {
            string[] patterns = ExcludePatterns();
            if (patterns.Length > 0 && _src.Text.Trim().Length > 0 && _dst.Text.Trim().Length > 0)
                notes = new Excluder(patterns, new Roots(_src.Text, _dst.Text)).Notes;
        }
        catch { /* 폴더 경로를 아직 다 적지 않았으면 판단하지 않는다 */ }
        _excludeNote.Text = string.Join("\n", notes.Select(n => n.Text));
        _excludeNote.ForeColor = notes.Any(n => !n.Applied) ? Warn : Dim;
        _excludeNote.Visible = notes.Count > 0;
    }

    void AddPathRow(TableLayoutPanel t, int row, string label, TextBox box, string hint)
    {
        t.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, 8, 0) }, 0, row);
        box.Dock = DockStyle.Fill;
        box.PlaceholderText = hint;
        box.AllowDrop = true;
        box.Margin = new Padding(0, 3, 6, 3);
        box.AccessibleName = label;
        box.TextChanged += (_, _) => { InvalidateAnalysis(); UpdateExcludeNote(); };
        box.DragEnter += (_, e) => { if (e.Data?.GetDataPresent(DataFormats.FileDrop) == true) e.Effect = DragDropEffects.Copy; };
        box.DragDrop += (_, e) =>
        {
            if (e.Data?.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths)
                box.Text = Directory.Exists(paths[0]) ? paths[0] : Path.GetDirectoryName(paths[0]) ?? paths[0];
        };
        t.Controls.Add(box, 1, row);

        var browse = new Button { Text = L.T("찾아보기...", "Browse..."), AutoSize = true, Margin = new Padding(0, 2, 0, 2), AccessibleName = label + L.T(" 찾아보기", " - browse") };
        browse.Click += (_, _) =>
        {
            using var dlg = new FolderBrowserDialog { Description = L.T(label + " 선택", "Select: " + label), UseDescriptionForTitle = true, ShowNewFolderButton = false };
            if (Directory.Exists(box.Text)) dlg.SelectedPath = box.Text;
            if (dlg.ShowDialog(this) == DialogResult.OK) box.Text = dlg.SelectedPath;
        };
        t.Controls.Add(browse, 2, row);
        _inputs.Add(box);
        _inputs.Add(browse);
    }

    void AddOption(FlowLayoutPanel p, CheckBox box, string text, string tip, bool isChecked, bool affectsCheck)
    {
        box.Text = text;
        box.AutoSize = true;
        box.Checked = isChecked;
        box.Margin = new Padding(0, 2, 18, 2);
        _tips.SetToolTip(box, tip);
        if (affectsCheck) box.CheckedChanged += (_, _) => InvalidateAnalysis();
        p.Controls.Add(box);
    }

    void AddButton(FlowLayoutPanel p, Button b, string text, string tip, EventHandler onClick)
    {
        b.Text = text;
        b.AutoSize = true;
        b.AutoSizeMode = AutoSizeMode.GrowOnly;
        b.MinimumSize = new Size(S(96), S(30));
        b.Padding = new Padding(8, 2, 8, 2);
        b.Margin = new Padding(0, 0, 8, 0);
        b.Click += onClick;
        _tips.SetToolTip(b, tip);
        p.Controls.Add(b);
    }

    Control BuildTabs()
    {
        _tabs.Dock = DockStyle.Fill;
        _tabs.TabPages.Add(_summaryPage);
        _tabs.TabPages.Add(_detailPage);

        // 요약 탭
        var s = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 7, Padding = new Padding(8) };
        s.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        s.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        s.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        s.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        s.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        s.RowStyles.Add(new RowStyle(SizeType.Percent, 48));
        s.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        s.RowStyles.Add(new RowStyle(SizeType.Percent, 52));

        // AutoSize + Dock.Fill: 창이 좁으면 글이 잘리지 않고 줄바꿈된다.
        foreach (var l in new[] { _verdict, _stats, _fixStats }) { l.AutoSize = true; l.Dock = DockStyle.Fill; }
        _verdict.Font = new Font(Font.FontFamily, Font.Size + 3, FontStyle.Bold);
        _verdict.Margin = new Padding(0, 2, 0, 6);
        _stats.Margin = new Padding(0, 0, 0, 2);
        _fixStats.Margin = new Padding(0, 0, 0, 2);
        s.Controls.Add(_verdict, 0, 0);
        s.Controls.Add(_stats, 0, 1);
        s.Controls.Add(_fixStats, 0, 2);

        string kind = L.T("종류", "Kind"), count = L.T("개수", "Count"), size = L.T("크기", "Size"), cause = L.T("원인", "Cause");

        s.Controls.Add(Caption(L.T("차이 종류   (두 번 누르면 상세 목록에서 그 종류만 봅니다)", "Kinds of difference   (double-click to see only that kind in the details)")), 0, 3);
        _typeList.Dock = DockStyle.Fill;
        AddColumns(_typeList, (kind, 300, false), (count, 100, true), (size, 110, true), (L.T("처리", "Handling"), 320, false));
        _typeList.ItemActivate += (_, _) =>
        {
            if (_typeList.SelectedItems.Count > 0 && _typeList.SelectedItems[0].Tag is string label) ShowDetail(type: label, search: "");
        };
        s.Controls.Add(_typeList, 0, 4);

        s.Controls.Add(Caption(L.T("원인별 (추정 포함)   (두 번 누르면 상세 목록에서 그 원인만 봅니다)", "By cause (some are estimates)   (double-click to see only that cause in the details)")), 0, 5);
        _causeList.Dock = DockStyle.Fill;
        AddColumns(_causeList, (count, 80, true), (kind, 220, false), (cause, 500, false), (L.T("예", "Example"), 280, false));
        _causeList.ItemActivate += (_, _) =>
        {
            if (_causeList.SelectedItems.Count > 0 && _causeList.SelectedItems[0].Tag is string c) ShowDetail(type: null, search: c);
        };
        s.Controls.Add(_causeList, 0, 6);
        _summaryPage.Controls.Add(s);

        // 상세 목록 탭
        var d = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Padding = new Padding(8) };
        d.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        d.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        d.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var bar = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = false, Margin = new Padding(0, 0, 0, 6) };
        foreach (var cb in new[] { _statusFilter, _typeFilter })
        {
            cb.DropDownStyle = ComboBoxStyle.DropDownList;
            cb.Width = S(200);
            cb.Margin = new Padding(0, 0, 8, 0);
            cb.SelectedIndexChanged += (_, _) => { if (!_loadingFilters) ApplyFilter(); };
            bar.Controls.Add(cb);
        }
        _statusFilter.AccessibleName = L.T("상태 필터", "Status filter");
        _typeFilter.AccessibleName = L.T("종류 필터", "Kind filter");
        _search.Width = S(320);
        _search.PlaceholderText = L.T("경로/원인에서 찾기", "Find in path or cause");
        _search.AccessibleName = L.T("찾기", "Find");
        _search.Margin = new Padding(0, 0, 8, 0);
        _search.TextChanged += (_, _) => { if (!_loadingFilters) { _debounce.Stop(); _debounce.Start(); } };
        bar.Controls.Add(_search);
        bar.Controls.Add(new Label
        {
            Text = L.T("두 번 누르면 탐색기에서 위치를 엽니다. 오른쪽 버튼: 메뉴", "Double-click opens the location in Explorer. Right-click for a menu."),
            AutoSize = true, ForeColor = Dim, Margin = new Padding(0, 5, 0, 0),
        });
        d.Controls.Add(bar, 0, 0);

        _rowsView.Dock = DockStyle.Fill;
        _rowsView.VirtualMode = true;
        AddColumns(_rowsView, (L.T("상태", "Status"), 90, false), (kind, 170, false), (L.T("경로(원본 기준 상대 경로)", "Path (relative to the source)"), 320, false),
            (size, 80, true), (cause, 410, false), (L.T("상세", "Detail"), 420, false));
        _rowsView.RetrieveVirtualItem += (_, e) => e.Item = MakeItem(_view[e.ItemIndex]);
        _rowsView.ColumnClick += (_, e) => SortBy(e.Column);
        _rowsView.ItemActivate += (_, _) => OpenLocation(dstSide: false);
        var menu = new ContextMenuStrip();
        menu.Items.Add(L.T("원본 위치 열기", "Open source location"), null, (_, _) => OpenLocation(dstSide: false));
        menu.Items.Add(L.T("대상 위치 열기", "Open destination location"), null, (_, _) => OpenLocation(dstSide: true));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(L.T("원본 경로 복사", "Copy source path"), null, (_, _) => CopyPath(dstSide: false));
        menu.Items.Add(L.T("대상 경로 복사", "Copy destination path"), null, (_, _) => CopyPath(dstSide: true));
        _rowsView.ContextMenuStrip = menu;
        d.Controls.Add(_rowsView, 0, 1);
        _detailPage.Controls.Add(d);

        return _tabs;
    }

    Label Caption(string text) => new() { Text = text, AutoSize = true, ForeColor = Dim, Margin = new Padding(0, 10, 0, 3) };

    Control BuildBottom()
    {
        var b = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, RowCount = 1, Margin = new Padding(0, 8, 0, 0) };
        b.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(240)));
        b.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        // 상태 줄은 경고가 붙으면 여러 줄이 될 수 있다: 글은 줄바꿈되게 하고, 막대는 높이를 유지한 채 가운데에 둔다.
        _bar.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _bar.Maximum = 1000;
        _bar.MarqueeAnimationSpeed = 25;
        _bar.Height = S(18);
        _bar.Margin = new Padding(0, 2, 10, 2);
        _statusText.AutoSize = true;
        _statusText.Dock = DockStyle.Fill;
        _statusText.TextAlign = ContentAlignment.MiddleLeft;
        _statusText.Text = L.T("준비", "Ready");
        b.Controls.Add(_bar, 0, 0);
        b.Controls.Add(_statusText, 1, 0);
        return b;
    }

    /// <summary>96dpi 기준 픽셀 값을 현재 화면 배율에 맞춘다.</summary>
    int S(int px) => (int)Math.Round(px * DeviceDpi / 96.0);

    void AddColumns(ListView lv, params (string Text, int Width, bool Right)[] cols)
    {
        foreach (var (text, width, right) in cols)
            lv.Columns.Add(text, S(width), right ? HorizontalAlignment.Right : HorizontalAlignment.Left);
    }

    /// <summary>다른 언어로 프로그램을 다시 시작한다. 지금 적혀 있는 폴더는 그대로 넘긴다.</summary>
    void SwitchLanguage()
    {
        if (_busy) return;
        string other = L.Ko ? "en" : "ko";
        try
        {
            GuiProgram.SaveLanguage(other);
            var psi = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
            psi.ArgumentList.Add("--lang");
            psi.ArgumentList.Add(other);
            psi.ArgumentList.Add(_src.Text);
            psi.ArgumentList.Add(_dst.Text);
            Process.Start(psi);
            Close();
        }
        catch (Exception ex) { _statusText.Text = ex.Message; }
    }

    // ── 상태 전환 ────────────────────────────────────────────────────────

    void SetBusy(bool busy)
    {
        _busy = busy;
        // 작업 중에 폴더가 바뀌면 화면의 경로와 실제 복구 대상이 어긋나므로 입력을 모두 잠근다.
        foreach (Control c in _inputs) c.Enabled = !busy;
        foreach (Control c in new Control[] { _exclude, _content, _overwrite, _verify, _relink, _threads, _check, _language }) c.Enabled = !busy;
        _fix.Enabled = !busy && _current != null && Engine.NeedsFix(_current);
        _save.Enabled = !busy && _rows.Count > 0;
        _stop.Enabled = busy;
        if (busy)
        {
            _clock.Restart();
            _bar.Style = ProgressBarStyle.Marquee;
            _tick.Start();
        }
        else
        {
            _tick.Stop();
            SetBarState(BarNormal);
            _bar.Style = ProgressBarStyle.Blocks;
            _bar.Value = 0;
            _barState = 0;
            SetBarState(BarNormal);
            _statusText.ForeColor = ForeColor;
        }
    }

    /// <summary>지금 하는 일이 멈춰 있으면 그 상황(아니면 null). 폴더와 드라이브를 확인하는 단계에는 엔진이 아직 없어 그 단계의 감시를 쓴다.</summary>
    Stall? CurrentStall() => _starting is { } start ? start.Check(working: true) : _engine?.CheckStall();

    void RequestStop()
    {
        if (_starting != null) _stopStart = true;
        else _engine?.Cancel();
    }

    void UpdateProgress()
    {
        if (!_busy) return;
        bool starting = _starting != null;
        var eng = starting ? null : _engine;   // 시작 단계의 _engine 은 이전 검사의 것이다
        if (!starting && eng == null) return;
        string s = eng?.Status ?? Engine.StartingText;
        bool stopping = eng?.Cancelled ?? _stopStart;
        string? text = stopping
            ? (_closeWhenDone ? L.T("중지하고 닫는 중...", "Stopping and closing...") : L.T("중지하는 중...", "Stopping..."))
            : s.Length > 0 ? $"{s}   ({U.Elapsed(_clock.Elapsed)})" : null;

        // 한동안 진행이 없으면(저장 장치가 응답하지 않는 경우 등) 상태 줄에 알린다.
        // 알리기만 하고 작업은 끊지 않는다: 장치가 다시 응답하면 경고는 저절로 사라지고 작업이 이어진다.
        var stall = CurrentStall();
        if (stall is { } st)
        {
            string warn = L.T("[주의] ", "[!] ") + Engine.StallText(st, "\n");
            if (stopping) warn += "\n" + L.T("멈춰 있는 작업이 돌아오는 대로 중지합니다.", "It will stop as soon as the blocked operation returns.");
            text = text == null ? warn : text + "\n" + warn;
        }
        if (text != null && _statusText.Text != text) _statusText.Text = text;
        bool silent = stall is { Kind: StallKind.DriveSilent };
        _statusText.ForeColor = stall == null ? ForeColor : silent ? Bad : Warn;

        double? fraction = eng?.Fraction;
        if (fraction != null || stall != null)
        {
            // 전체 양을 모르는 단계에서 멈췄으면, 흐르는 막대 대신 꽉 찬 색 막대로 "멈춤"을 보인다.
            if (_bar.Style != ProgressBarStyle.Blocks) { _bar.Style = ProgressBarStyle.Blocks; _barState = 0; }
            int value = fraction is double f ? Math.Clamp((int)(f * 1000), 0, 1000) : _bar.Maximum;
            if (_bar.Value != value)
            {
                SetBarState(BarNormal);   // 색이 바뀐 상태에서는 막대 길이가 바로 반영되지 않는다
                _bar.Value = value;
            }
        }
        else if (_bar.Style != ProgressBarStyle.Marquee)
        {
            SetBarState(BarNormal);
            _bar.Style = ProgressBarStyle.Marquee;
            _barState = 0;
        }
        SetBarState(stall == null ? BarNormal : silent ? BarError : BarPaused);
    }

    const int BarNormal = 1, BarError = 2, BarPaused = 3;   // 초록 / 빨강 / 노랑

    [DllImport("user32.dll")]
    static extern IntPtr SendMessageW(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    /// <summary>진행 막대의 색으로도 멈춤을 알린다(노랑: 진행 없음, 빨강: 드라이브 응답 없음).</summary>
    void SetBarState(int state)
    {
        if (state == _barState || !_bar.IsHandleCreated) return;
        _barState = state;
        SendMessageW(_bar.Handle, 0x0410 /* PBM_SETSTATE */, state, IntPtr.Zero);
    }

    /// <summary>폴더나 비교 조건이 바뀌면 이전 검사 결과로는 복구하지 못하게 한다.</summary>
    void InvalidateAnalysis()
    {
        if (_busy || _current == null) return;
        _current = null;
        _fix.Enabled = false;
        _statusText.Text = L.T("폴더 또는 옵션이 바뀌었습니다. 다시 [검사]하세요.", "The folders or options changed. Press [Check] again.");
    }

    void SetVerdict(string text, Color color)
    {
        _verdict.Text = text;
        _verdict.ForeColor = color;
    }

    void ShowError(Exception ex) =>
        MessageBox.Show(this, ex is UsageException ? ex.Message : L.T("예상하지 못한 오류가 발생했습니다.\n\n", "An unexpected error occurred.\n\n") + ex, "copyfix", MessageBoxButtons.OK,
            ex is UsageException ? MessageBoxIcon.Warning : MessageBoxIcon.Error);

    // ── 검사 / 복구 ──────────────────────────────────────────────────────

    async void OnCheck(object? sender, EventArgs e)
    {
        var opts = new Options { Src = _src.Text, Dst = _dst.Text, Content = _content.Checked, OverwriteNewer = _overwrite.Checked, Verify = _verify.Checked, Relink = _relink.Checked };
        opts.SetThreads(ThreadChoice);
        opts.Excludes.AddRange(ExcludePatterns());

        // 폴더가 있는지 확인하고 대상 디스크 정보를 읽는 일도, 드라이브가 응답하지 않으면 돌아오지 않는다.
        // 창이 굳지 않도록 뒤에서 하고, 그동안에도 멈춤 경고와 [중지]·닫기가 듣게 한다.
        string before = _statusText.Text;
        _stopStart = false;
        _starting = Engine.WatchStart(opts);
        SetBusy(true);
        Engine? eng = null;
        Exception? error = null;
        try { eng = await Task.Run(() => new Engine(opts)); }
        catch (Exception ex) { error = ex; }
        _starting = null;
        if (eng == null || _stopStart || _closeWhenDone)
        {
            if (Finish()) return;
            if (_stopStart) { _statusText.Text = L.T("검사를 중지했습니다.", "The check was stopped."); return; }
            _statusText.Text = before;
            if (error != null) ShowError(error);
            return;
        }

        _engine = eng;
        _current = null;
        Analysis? a = null;
        try { a = await Task.Run(() => eng.Analyze(eng.O.Content, finalCheck: false, 0)); }
        catch (Exception ex) { error = ex; }
        if (Finish()) return;

        if (error != null) { _statusText.Text = L.T("오류로 중단됨", "Stopped by an error"); ShowError(error); return; }
        if (eng.Cancelled || a == null)
        {
            _statusText.Text = L.T("검사를 중지했습니다.", "The check was stopped.");
            SetVerdict(L.T("검사를 중지했습니다. 결과는 표시하지 않습니다.", "The check was stopped. No results are shown."), Dim);
            return;
        }

        _current = a;
        _rows = Engine.RowsForCheck(a);
        ShowResults(a, fixer: null, fixTime: default, fixCancelled: false);
        _statusText.Text = L.T($"검사 완료 ({U.Elapsed(a.Elapsed)})", $"Check finished ({U.Elapsed(a.Elapsed)})");
        SetBusy(false);
    }

    async void OnFix(object? sender, EventArgs e)
    {
        var eng = _engine;
        var first = _current;
        if (eng == null || first == null) return;

        var todo = first.Issues.Where(i => i.Fixable).ToList();
        if (!Engine.NeedsFix(first)) return;
        int leftovers = first.Issues.Count(i => i.IsLeftover);

        // 남은 공간을 묻는 것도 드라이브가 응답하지 않으면 돌아오지 않는다: 창이 굳지 않게 뒤에서 한다.
        string before = _statusText.Text;
        eng.ClearCancel();
        SetBusy(true);
        bool enough = true;
        long need = 0, free = 0;
        Exception? error = null;
        try { enough = await Task.Run(() => eng.HasSpace(first, out need, out free)); }
        catch (Exception ex) { error = ex; }
        if (Finish()) return;
        _statusText.Text = before;
        if (error != null) { ShowError(error); return; }
        if (eng.Cancelled) return;   // 그 사이에 [중지]를 눌렀다
        if (!enough)
        {
            MessageBox.Show(this, L.T(
                $"대상 디스크 공간이 부족합니다.\n\n필요: {U.Bytes(need)}\n여유: {U.Bytes(free)}\n\n공간을 확보한 뒤 다시 시도하세요.",
                $"Not enough space on the destination disk.\n\nNeeded: {U.Bytes(need)}\nFree: {U.Bytes(free)}\n\nFree up space and try again."),
                "copyfix", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        int dirs = todo.Count(i => i.Type == IssueType.MissingDir);
        int files = todo.Count(i => i.Kind == Kind.File && i.Type != IssueType.TimeOnly);
        int links = todo.Count(i => i.Kind == Kind.Link);
        int times = todo.Count(i => i.Type == IssueType.TimeOnly);
        int placeholders = todo.Count(i => i.Type == IssueType.LinkPlaceholder);
        int relinks = todo.Count(i => i.Type == IssueType.LinkRelink);
        string plan = L.T(
            $"대상 폴더를 다음과 같이 고칩니다.\n\n    {eng.R.ShowD("")}\n\n"
            + $"  - 폴더 만들기: {U.N(dirs)}개\n  - 파일 복사: {U.N(files)}개 ({U.Bytes(need)})\n  - 링크 만들기/고치기: {U.N(links)}개\n"
            + (placeholders > 0 ? $"      (그중 {U.N(placeholders)}개는 링크 자리에 있는 빈 폴더를 링크로 교체)\n" : "")
            + (relinks > 0 ? $"      (그중 {U.N(relinks)}개는 링크 자리의 사본을 지우고 링크로 교체 - 내용이 같을 때만)\n" : "")
            + (times > 0 ? $"  - 수정 시각 맞추기: {U.N(times)}개\n" : "")
            + (leftovers > 0 ? $"  - 이전 실행이 남긴 임시 파일(*{U.TmpSuffix}) 정리: {U.N(leftovers)}개\n" : "")
            + "\n대상에만 있는 항목은 삭제하지 않습니다.\n계속할까요?",
            $"The destination folder will be repaired as follows.\n\n    {eng.R.ShowD("")}\n\n"
            + $"  - Create folders: {U.N(dirs)}\n  - Copy files: {U.N(files)} ({U.Bytes(need)})\n  - Create or fix links: {U.N(links)}\n"
            + (placeholders > 0 ? $"      (including empty folders replaced by links: {U.N(placeholders)})\n" : "")
            + (relinks > 0 ? $"      (including copies replaced by links, only when identical: {U.N(relinks)})\n" : "")
            + (times > 0 ? $"  - Correct modified times: {U.N(times)}\n" : "")
            + (leftovers > 0 ? $"  - Clean up temporary files (*{U.TmpSuffix}) left by an earlier run: {U.N(leftovers)}\n" : "")
            + "\nItems that exist only in the destination are not deleted.\nContinue?");
        if (MessageBox.Show(this, plan, L.T("복구 확인", "Confirm repair"), MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;

        eng.O.Verify = _verify.Checked;
        eng.O.SetThreads(ThreadChoice);   // 검사 뒤에 동시 작업 수를 바꿨으면 복구부터 그 값으로 한다
        eng.ClearCancel();
        SetBusy(true);
        Fixer? fixer = null;
        Analysis? final = null;
        TimeSpan fixTime = default;
        bool fixCancelled = false;
        try
        {
            await Task.Run(() =>
            {
                fixer = eng.Fix(first, out fixTime);
                fixCancelled = eng.Cancelled;
                if (_closeWhenDone) return;   // 창을 닫는 중이면 재검증 없이 끝낸다
                // 복구가 실제로 반영됐는지 처음부터 다시 비교한다(중지했더라도 현재 상태는 확인).
                eng.ClearCancel();
                final = eng.Analyze(false, finalCheck: true, first.CopyEnd);
            });
        }
        catch (Exception ex) { error = ex; }
        if (Finish()) return;

        if (error != null) { _current = null; _statusText.Text = L.T("오류로 중단됨", "Stopped by an error"); SetBusy(false); ShowError(error); return; }
        if (final == null || eng.Cancelled)
        {
            // 최종 검증까지 중지한 경우: 현재 상태를 모르므로 다시 검사하게 한다.
            _current = null;
            SetVerdict(L.T("최종 검증을 중지했습니다. 현재 상태를 보려면 다시 [검사]하세요.", "The final verification was stopped. Press [Check] to see the current state."), Warn);
            _fixStats.Text = fixer != null ? L.T("복구 결과: ", "Repair: ") + Engine.FixSummary(fixer) + " / " + Engine.FailedText(fixer) : "";
            _fixStats.Visible = fixer != null;
            _statusText.Text = L.T("중지됨", "Stopped");
            SetBusy(false);
            return;
        }

        _rows = Engine.RowsAfterFix(first, final);
        _current = final;
        ShowResults(final, fixer, fixTime, fixCancelled);
        _statusText.Text = L.T($"복구 및 최종 검증 완료 ({U.Elapsed(_clock.Elapsed)})", $"Repair and final verification finished ({U.Elapsed(_clock.Elapsed)})");
        SetBusy(false);
    }

    /// <summary>작업이 끝난 뒤 공통 처리. 창을 닫는 중이면 true.</summary>
    bool Finish()
    {
        SetBusy(false);
        if (!_closeWhenDone && !IsDisposed) return false;
        Close();
        return true;
    }

    void ShowResults(Analysis a, Fixer? fixer, TimeSpan fixTime, bool fixCancelled)
    {
        int extra = a.Issues.Count(i => i.Type == IssueType.Extra);
        int fixable = a.Issues.Count(i => i.Fixable);
        int manual = a.Issues.Count(i => i.Manual);
        int open = fixable + manual;

        string hint = "";
        if (fixable > 0)
            hint = fixer != null
                ? L.T("[복구]를 다시 누르면 남은 항목을 한 번 더 시도합니다.  ", "Press [Repair] again to retry the remaining items.  ")
                : L.T("[복구]를 누르면 자동 복구 가능한 항목을 고칩니다.  ", "Press [Repair] to fix the items that can be fixed automatically.  ");
        if (extra > 0) hint += L.T($"대상에만 있는 항목 {U.N(extra)}개는 그대로 둡니다.", $"Items only in the destination are left alone: {U.N(extra)}.");
        _stats.Text = (hint.Length > 0 ? hint.TrimEnd() + "\n" : "") + Engine.StatsLine(a) + "      " + Engine.MatchLine(a);
        _fixStats.Text = fixer == null ? ""
            : L.T($"복구 결과 ({U.Elapsed(fixTime)}): ", $"Repair ({U.Elapsed(fixTime)}): ") + Engine.FixSummary(fixer) + " / " + Engine.FailedText(fixer)
              + (fixCancelled ? L.T("  (중간에 중지함)", "  (stopped midway)") : "");
        _stats.Visible = true;
        _fixStats.Visible = fixer != null;

        if (open == 0)
        {
            SetVerdict((fixer != null ? L.T("복구 완료 - ", "Repair complete - ") : "") + Engine.AllGoodText, Good);
        }
        else if (fixer != null)
        {
            string review = L.T($"확인 필요 {U.N(manual)}개", $"needs review: {U.N(manual)}");
            string detail = fixable > 0
                ? L.T($"복구 실패 {U.N(fixable)}개", $"repair failed: {U.N(fixable)}") + (manual > 0 ? ", " + review : "")
                : review;
            SetVerdict(L.T($"해결되지 않은 항목 {U.N(open)}개", $"Unresolved items: {U.N(open)}") + $" ({detail})", fixable > 0 ? Bad : Warn);
        }
        else
        {
            SetVerdict(L.T($"차이 {U.N(open)}개 발견 - 자동 복구 가능 {U.N(fixable)}개", $"Differences found: {U.N(open)} - can be fixed automatically: {U.N(fixable)}")
                + (manual > 0 ? L.T($", 확인 필요 {U.N(manual)}개", $", needs review: {U.N(manual)}") : ""), Warn);
        }

        _typeList.BeginUpdate();
        _typeList.Items.Clear();
        foreach (var t in Engine.ByType(a.Issues))
        {
            string label = U.Label(t.Type);
            _typeList.Items.Add(new ListViewItem([label, U.N(t.Count), t.Bytes > 0 ? U.Bytes(t.Bytes) : "", Engine.HowHandled(t.Type)])
            { Tag = label, ForeColor = t.Type == IssueType.Extra ? Dim : U.IsManual(t.Type) ? Warn : ForeColor });
        }
        _typeList.EndUpdate();

        _causeList.BeginUpdate();
        _causeList.Items.Clear();
        foreach (var c in Engine.ByCause(a.Issues, 1).Take(200))
            _causeList.Items.Add(new ListViewItem([U.N(c.Count), U.Label(c.Type), c.Cause, c.Examples.Count > 0 ? c.Examples[0].Rel : ""]) { Tag = c.Cause });
        _causeList.EndUpdate();

        _loadingFilters = true;
        _statusFilter.Items.Clear();
        _statusFilter.Items.Add(AllStatus);
        foreach (var s in _rows.Select(r => r.Status).Distinct().OrderBy(s => s)) _statusFilter.Items.Add(Row.Text(s));
        _statusFilter.SelectedIndex = 0;
        _typeFilter.Items.Clear();
        _typeFilter.Items.Add(AllTypes);
        foreach (var t in _rows.Select(r => r.It.Type).Distinct().OrderBy(t => t)) _typeFilter.Items.Add(U.Label(t));
        _typeFilter.SelectedIndex = 0;
        _search.Text = "";
        _loadingFilters = false;
        ApplyFilter();
        _tabs.SelectedTab = _summaryPage;
    }

    // ── 상세 목록 ────────────────────────────────────────────────────────

    void ShowDetail(string? type, string search)
    {
        _loadingFilters = true;
        _statusFilter.SelectedIndex = 0;
        int ti = type == null ? 0 : _typeFilter.Items.IndexOf(type);
        _typeFilter.SelectedIndex = Math.Max(0, ti);
        _search.Text = search;
        _loadingFilters = false;
        ApplyFilter();
        _tabs.SelectedTab = _detailPage;
    }

    void ApplyFilter()
    {
        string? status = _statusFilter.SelectedIndex > 0 ? _statusFilter.SelectedItem as string : null;
        string? type = _typeFilter.SelectedIndex > 0 ? _typeFilter.SelectedItem as string : null;
        string q = _search.Text.Trim();
        const StringComparison c = StringComparison.OrdinalIgnoreCase;

        _view = _rows.Where(r =>
            (status == null || r.StatusText == status)
            && (type == null || U.Label(r.It.Type) == type)
            && (q.Length == 0 || r.It.Rel.Contains(q, c) || (r.It.Cause?.Contains(q, c) ?? false) || (r.It.Detail?.Contains(q, c) ?? false))).ToList();
        SortView();

        _rowsView.SelectedIndices.Clear();
        _rowsView.VirtualListSize = _view.Count;
        _rowsView.Invalidate();
        _detailPage.Text = _rows.Count == 0 ? DetailsTitle
            : _view.Count == _rows.Count ? $"{DetailsTitle} ({U.N(_rows.Count)})"
            : $"{DetailsTitle} ({U.N(_view.Count)} / {U.N(_rows.Count)})";
    }

    void SortBy(int column)
    {
        _sortAsc = _sortCol != column || !_sortAsc;
        _sortCol = column;
        SortView();
        _rowsView.SelectedIndices.Clear();
        _rowsView.Invalidate();
    }

    void SortView()
    {
        Comparison<Row> cmp = _sortCol switch
        {
            0 => static (a, b) => a.Status.CompareTo(b.Status),
            1 => static (a, b) => a.It.Type.CompareTo(b.It.Type),
            3 => static (a, b) => a.It.Size.CompareTo(b.It.Size),
            4 => static (a, b) => string.CompareOrdinal(a.It.Cause, b.It.Cause),
            5 => static (a, b) => string.CompareOrdinal(a.It.Detail, b.It.Detail),
            _ => static (a, b) => string.Compare(a.It.Rel, b.It.Rel, StringComparison.OrdinalIgnoreCase),
        };
        // 같은 값끼리는 경로 순서를 유지한다.
        Comparison<Row> full = (a, b) =>
        {
            int r = cmp(a, b);
            if (r == 0) r = string.Compare(a.It.Rel, b.It.Rel, StringComparison.OrdinalIgnoreCase);
            return _sortAsc ? r : -r;
        };
        _view.Sort(full);
    }

    ListViewItem MakeItem(Row r)
    {
        var it = r.It;
        Color color = r.Status switch
        {
            RowStatus.Fixed or RowStatus.Cleaned => Good,
            RowStatus.Manual => Warn,
            RowStatus.Info => Dim,
            RowStatus.Unresolved or RowStatus.UnresolvedNew => Bad,
            _ => ForeColor,
        };
        return new ListViewItem([r.StatusText, U.Label(it.Type), it.Rel, it.Kind == Kind.File ? U.Bytes(it.Size) : "", it.Cause ?? "", it.Detail ?? ""]) { ForeColor = color };
    }

    Row? SelectedRow => _rowsView.SelectedIndices.Count > 0 && _rowsView.SelectedIndices[0] < _view.Count ? _view[_rowsView.SelectedIndices[0]] : null;

    string? PathOf(bool dstSide)
    {
        if (_engine == null || SelectedRow is not { } row) return null;
        // 대상에만 있는 항목은 원본 쪽에 없다.
        bool dst = dstSide || row.It.Type == IssueType.Extra;
        return dst ? _engine.R.ShowD(row.It.Rel) : _engine.R.ShowS(row.It.Rel);
    }

    void OpenLocation(bool dstSide)
    {
        if (PathOf(dstSide) is not { } path) return;
        try
        {
            if (File.Exists(path) || Directory.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
                return;
            }
            // 항목이 없으면(예: 대상에서 누락) 존재하는 가장 가까운 상위 폴더를 연다.
            string? dir = Path.GetDirectoryName(path);
            while (dir != null && !Directory.Exists(dir)) dir = Path.GetDirectoryName(dir);
            if (dir != null) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { _statusText.Text = L.T("위치를 열 수 없습니다: ", "Cannot open the location: ") + ex.Message; }
    }

    void CopyPath(bool dstSide)
    {
        if (PathOf(dstSide) is not { } path) return;
        try { Clipboard.SetText(path); _statusText.Text = L.T("경로를 복사했습니다: ", "Path copied: ") + path; }
        catch (Exception ex) { _statusText.Text = L.T("복사하지 못했습니다: ", "Could not copy: ") + ex.Message; }
    }

    void OnSave(object? sender, EventArgs e)
    {
        if (_engine == null || _rows.Count == 0) return;
        using var dlg = new SaveFileDialog
        {
            Title = L.T("보고서 저장", "Save report"),
            Filter = L.T("CSV 파일 (*.csv)|*.csv", "CSV files (*.csv)|*.csv"),
            FileName = $"copyfix-report-{DateTime.Now:yyyyMMdd-HHmmss}.csv",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        string? error = Engine.WriteReport(dlg.FileName, _rows, _engine.R);
        if (error != null)
            MessageBox.Show(this, L.T("보고서를 저장하지 못했습니다.\n\n", "Could not save the report.\n\n") + error, "copyfix", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        else _statusText.Text = L.T("보고서를 저장했습니다: ", "Report saved: ") + dlg.FileName;
    }

    void OnClosing(object? sender, FormClosingEventArgs e)
    {
        if (!_busy) return;
        e.Cancel = true;

        // 저장 장치가 응답하지 않으면 작업이 돌아오지 않아 "중지하고 닫기"가 끝없이 기다리게 된다.
        // 그때는 기다리지 않고 바로 끝낼지를 묻는다.
        if (CurrentStall() is { } stall)
        {
            string ask = Engine.StallText(stall) + "\n\n" + L.T(
                "작업이 멈춰 있어, 정상적으로 중지하려면 장치가 다시 응답할 때까지 기다려야 합니다.\n\n"
                + "[예]  기다리지 않고 지금 프로그램을 끝냅니다.\n"
                + $"        복사 중이던 파일이 임시 이름(*{U.TmpSuffix})으로 남을 수 있지만, 다음 [복구] 때 자동으로 정리됩니다.\n"
                + "[아니요]  작업이 돌아오면 중지하고 닫습니다.\n"
                + "[취소]  닫지 않고 계속 기다립니다.",
                "The task is stuck, so stopping it cleanly means waiting until the device responds again.\n\n"
                + "[Yes]  End the program now without waiting.\n"
                + $"        A file that was being copied may be left under a temporary name (*{U.TmpSuffix}); the next [Repair] cleans it up.\n"
                + "[No]  Stop and close when the blocked operation returns.\n"
                + "[Cancel]  Keep the window open and keep waiting.");
            var answer = MessageBox.Show(this, ask, "copyfix", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button3);
            if (answer == DialogResult.Cancel) return;
            if (!_busy) { BeginInvoke(Close); return; }   // 묻는 사이에 작업이 끝났다
            RequestStop();
            if (answer == DialogResult.Yes) Environment.Exit(1);
            _closeWhenDone = true;
            UpdateProgress();
            return;
        }

        if (_closeWhenDone) return;
        string question = L.T("작업이 진행 중입니다. 중지하고 닫을까요?\n(복사 중이던 파일은 반쪽으로 남지 않습니다)",
                              "A task is running. Stop it and close?\n(A file that was being copied is not left half-written.)");
        if (MessageBox.Show(this, question, "copyfix", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        if (!_busy) { BeginInvoke(Close); return; }   // 묻는 사이에 작업이 끝났다
        _closeWhenDone = true;
        RequestStop();
        UpdateProgress();
    }
}
